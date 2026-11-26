using Dapper;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Hockey")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:Hockey");
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/leaders", async (NpgsqlDataSource db, int? season, string? direction,
                              int? limit, string? situation, decimal? k) =>
{
    var (query, error) = LeaderQueryParser.Parse(limit, situation, k, direction);
    if (query is null)
        return Results.BadRequest(new { error });

    await using var conn = await db.OpenConnectionAsync();

    // Default to the latest season in the database.
    var targetSeason = season
        ?? await conn.ExecuteScalarAsync<int>("SELECT MAX(season)::int FROM skater_stats");

    var sql = $@"
        SELECT name                                  AS Name,
               team                                  AS Team,
               goals::int                            AS Goals,
               ROUND(x_goals, 1)::float8             AS ExpectedGoals,
               ROUND(gap_vs_himself, 1)::float8      AS GapVsHimself
        FROM player_gaps(@season, p_situation => @situation, p_k => @k)
        WHERE prior_xg >= 20
        ORDER BY gap_vs_himself {query.Order}
        LIMIT @take";

    var rows = await conn.QueryAsync<PlayerGap>(sql, new
    {
        season = targetSeason,
        situation = query.Situation,
        k = query.K,
        take = query.Take
    });
    return Results.Ok(rows);
});

app.Run();

record PlayerGap(string Name, string Team, int Goals, double ExpectedGoals, double GapVsHimself);