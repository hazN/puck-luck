using Dapper;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Hockey")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:Hockey");
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/leaders", async (NpgsqlDataSource db, int? season, string? direction,
                              int? limit, string? situation, decimal? k, string? metric) =>
{
    var (query, error) = LeaderQueryParser.Parse(limit, situation, k, direction, metric);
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
        take = query.Take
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
            ORDER BY points_gap {query.Order}
            LIMIT @take";

        return Results.Ok(await conn.QueryAsync<PlayerPointsGap>(pointsSql, args));
    }

    var sql = $@"
        SELECT name                                  AS Name,
               team                                  AS Team,
               player_position                       AS Position,
               goals::int                            AS Goals,
               ROUND(x_goals, 1)::float8             AS ExpectedGoals,
               ROUND(gap_vs_himself, 1)::float8      AS GapVsHimself
        FROM player_gaps(@season, p_situation => @situation, p_k => @k)
        WHERE prior_xg >= 20
        ORDER BY gap_vs_himself {query.Order}
        LIMIT @take";

    var rows = await conn.QueryAsync<PlayerGap>(sql, args);
    return Results.Ok(rows);
});

app.Run();

record PlayerGap(string Name, string Team, string Position, int Goals, double ExpectedGoals, double GapVsHimself);
record PlayerPointsGap(string Name, string Team, string Position, int Points, double ExpectedPoints, double PointsGap,
                       double OwnShooting, double Teammates, double AssistShare);

// Lets the tests start the app with WebApplicationFactory<Program>.
public partial class Program { }