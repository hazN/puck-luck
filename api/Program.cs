using Dapper;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Hockey")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:Hockey");
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/leaders", async (NpgsqlDataSource db, int? season, string? direction,
                              int? limit, string? situation, decimal? k, string? metric,
                              string? position) =>
{
    var (query, error) = LeaderQueryParser.Parse(limit, situation, k, direction, metric, position);
    if (query is null)
        return Results.BadRequest(new { error });

    await using var conn = await db.OpenConnectionAsync();

    // Default to the latest season in the database.
    var targetSeason = season
        ?? await conn.ExecuteScalarAsync<int>("SELECT MAX(season)::int FROM skater_stats");

    var args = new
    {
        season = targetSeason,
        situation = query.Situation,
        k = query.K,
        take = query.Take,
        position = query.Position
    };

    if (query.Metric == "points")
    {
        // k sets the goals shrinkage; the on-ice and assist k values use the tuned defaults.
        var pointsSql = $@"
            SELECT name                                  AS Name,
                   team                                  AS Team,
                   player_position                       AS Position,
                   points::int                           AS Points,
                   ROUND(expected_points, 1)::float8     AS ExpectedPoints,
                   ROUND(points_gap, 1)::float8          AS PointsGap,
                   ROUND(gap_own_shooting, 1)::float8    AS OwnShooting,
                   ROUND(gap_teammates, 1)::float8       AS Teammates,
                   ROUND(gap_assist_share, 1)::float8    AS AssistShare
            FROM player_points_gaps(@season, p_situation => @situation, p_k_goals => @k)
            WHERE prior_xg >= 20
              AND (@position::text IS NULL OR player_position = @position
                   OR (@position = 'F' AND player_position <> 'D'))
            ORDER BY points_gap {query.Order}
            LIMIT @take";

        return Results.Ok(await conn.QueryAsync<PlayerPointsGap>(pointsSql, args));
    }

    var sql = $@"
        SELECT name                                  AS Name,
               team                                  AS Team,
               player_position                       AS Position,
               goals::int                            AS Goals,
               ROUND(personal_expected, 1)::float8   AS ExpectedGoals,   -- his own baseline, so Goals - ExpectedGoals = GapVsHimself
               ROUND(gap_vs_himself, 1)::float8      AS GapVsHimself
        FROM player_gaps(@season, p_situation => @situation, p_k => @k)
        WHERE prior_xg >= 20
          AND (@position::text IS NULL OR player_position = @position
               OR (@position = 'F' AND player_position <> 'D'))
        ORDER BY gap_vs_himself {query.Order}
        LIMIT @take";

    var rows = await conn.QueryAsync<PlayerGap>(sql, args);
    return Results.Ok(rows);
});

// One player's full stat line for a season and situation, plus his gaps from both models.
// Gap fields are null when he doesn't qualify (fewer than 10 games or under 12 minutes a game).
// The name is a case-insensitive partial match, so several players can come back.
app.MapGet("/players", async (NpgsqlDataSource db, string? name, int? season, string? situation) =>
{
    var (query, error) = PlayerQueryParser.Parse(name, situation);
    if (query is null)
        return Results.BadRequest(new { error });

    await using var conn = await db.OpenConnectionAsync();
    var targetSeason = season
        ?? await conn.ExecuteScalarAsync<int>("SELECT MAX(season)::int FROM skater_stats");

    const string sql = $@"
        SELECT {PlayerSql.Columns}
        FROM players p
        JOIN skater_stats s
          ON s.player_id = p.player_id AND s.season = @season AND s.situation = @situation
        LEFT JOIN player_gaps(@season, p_situation => @situation) g ON g.player_id = p.player_id
        LEFT JOIN player_points_gaps(@season, p_situation => @situation) pg ON pg.player_id = p.player_id
        WHERE p.name ILIKE '%' || @pattern || '%' ESCAPE '\'
        ORDER BY s.icetime_seconds DESC
        LIMIT 5";

    var rows = (await conn.QueryAsync<PlayerLine>(sql, new
    {
        season = targetSeason,
        situation = query.Situation,
        pattern = query.NamePattern
    })).ToList();

    return rows.Count == 0
        ? Results.NotFound(new { error = $"No player matching '{name!.Trim()}' in {targetSeason}" })
        : Results.Ok(rows);
});

// The same line as /players, one row per season, for "is this a slump or is he always like
// this?" questions. The name must match one player: several matches return 409 with their
// names, so the caller can ask which one was meant.
app.MapGet("/players/history", async (NpgsqlDataSource db, string? name, string? situation) =>
{
    var (query, error) = PlayerQueryParser.Parse(name, situation);
    if (query is null)
        return Results.BadRequest(new { error });

    await using var conn = await db.OpenConnectionAsync();
    var matches = (await conn.QueryAsync<(int Id, string Name)>(@"
        SELECT p.player_id, p.name
        FROM players p
        WHERE p.name ILIKE '%' || @pattern || '%' ESCAPE '\'
          AND EXISTS (SELECT 1 FROM skater_stats s WHERE s.player_id = p.player_id)
        ORDER BY p.name
        LIMIT 6", new { pattern = query.NamePattern })).ToList();

    if (matches.Count == 0)
        return Results.NotFound(new { error = $"No player matching '{name!.Trim()}'" });
    if (matches.Count > 1)
        return Results.Conflict(new
        {
            error = "Several players match. Use a fuller name.",
            matches = matches.Select(m => m.Name)
        });

    // The gap functions work on one season at a time, so run them once per season he played.
    const string sql = $@"
        WITH seasons AS (
            SELECT DISTINCT season::int AS season FROM skater_stats WHERE player_id = @playerId
        ),
        g AS (
            SELECT se.season, x.player_id, x.prior_xg, x.personal_expected, x.gap_vs_himself
            FROM seasons se
            CROSS JOIN LATERAL player_gaps(se.season, p_situation => @situation) x
            WHERE x.player_id = @playerId
        ),
        pg AS (
            SELECT se.season, x.player_id, x.expected_points, x.points_gap,
                   x.gap_own_shooting, x.gap_teammates, x.gap_assist_share
            FROM seasons se
            CROSS JOIN LATERAL player_points_gaps(se.season, p_situation => @situation) x
            WHERE x.player_id = @playerId
        )
        SELECT {PlayerSql.Columns}
        FROM players p
        JOIN skater_stats s ON s.player_id = p.player_id AND s.situation = @situation
        LEFT JOIN g  ON g.player_id = p.player_id  AND g.season = s.season
        LEFT JOIN pg ON pg.player_id = p.player_id AND pg.season = s.season
        WHERE p.player_id = @playerId
        ORDER BY s.season";

    var rows = await conn.QueryAsync<PlayerLine>(sql, new { playerId = matches[0].Id, situation = query.Situation });
    return Results.Ok(rows);
});

app.Run();

record PlayerGap(string Name, string Team, string Position, int Goals, double ExpectedGoals, double GapVsHimself);
record PlayerPointsGap(string Name, string Team, string Position, int Points, double ExpectedPoints, double PointsGap,
                       double OwnShooting, double Teammates, double AssistShare);

record PlayerLine(string Name, string Team, string Position, int Season, string Situation,
                  int GamesPlayed, double? IceTimePerGame, int Goals, int Assists, int Points,
                  int Shots, int ShotAttempts, int Hits, int ShotsBlocked, int OnIceGoalsFor,
                  int OnIceGoalsAgainst, double XGoals, bool Qualified, double? PriorXg,
                  double? ExpectedGoals, double? GoalsGap, double? ExpectedPoints, double? PointsGap,
                  double? OwnShooting, double? Teammates, double? AssistShare);

// Columns shared by /players and /players/history. Expects aliases p (players),
// s (skater_stats), g (player_gaps) and pg (player_points_gaps).
static class PlayerSql
{
    public const string Columns = @"p.name                                                        AS Name,
               s.team                                                        AS Team,
               s.position                                                    AS Position,
               s.season::int                                                 AS Season,
               s.situation                                                   AS Situation,
               s.games_played::int                                           AS GamesPlayed,
               ROUND(s.icetime_seconds / 60.0 / NULLIF(s.games_played, 0), 1)::float8 AS IceTimePerGame,
               s.goals::int                                                  AS Goals,
               (s.primary_assists + s.secondary_assists)::int                AS Assists,
               s.points::int                                                 AS Points,
               s.shots_on_goal::int                                          AS Shots,
               s.shot_attempts::int                                          AS ShotAttempts,
               s.hits::int                                                   AS Hits,
               s.shots_blocked::int                                          AS ShotsBlocked,
               s.oi_goals_for::int                                           AS OnIceGoalsFor,
               s.oi_goals_against::int                                       AS OnIceGoalsAgainst,
               ROUND(s.x_goals, 1)::float8                                   AS XGoals,
               (g.player_id IS NOT NULL)                                     AS Qualified,
               ROUND(g.prior_xg, 1)::float8                                  AS PriorXg,
               ROUND(g.personal_expected, 1)::float8                         AS ExpectedGoals,
               ROUND(g.gap_vs_himself, 1)::float8                            AS GoalsGap,
               ROUND(pg.expected_points, 1)::float8                          AS ExpectedPoints,
               ROUND(pg.points_gap, 1)::float8                               AS PointsGap,
               ROUND(pg.gap_own_shooting, 1)::float8                         AS OwnShooting,
               ROUND(pg.gap_teammates, 1)::float8                            AS Teammates,
               ROUND(pg.gap_assist_share, 1)::float8                         AS AssistShare";
}

// Lets the tests start the app with WebApplicationFactory<Program>.
public partial class Program { }