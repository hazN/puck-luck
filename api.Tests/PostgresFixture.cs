using Dapper;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

// One Postgres container shared by every test class in the "db" collection.
[CollectionDefinition("db")]
public class DbCollection : ICollectionFixture<PostgresFixture> { }

public class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:16")
        .Build();

    public NpgsqlDataSource DataSource { get; private set; } = null!;
    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        await RunScriptAsync(FindRepoFile("schema.sql"));
        await RunScriptAsync(FindRepoFile("sql/player_gaps.sql"));
        await RunScriptAsync(FindRepoFile("sql/player_points_gaps.sql"));
        await RunScriptAsync(FindRepoFile("sql/player_points_gaps_split.sql"));

        DataSource = NpgsqlDataSource.Create(_container.GetConnectionString());
        await SeedAsync();
    }

    public async Task DisposeAsync()
    {
        if (DataSource is not null) await DataSource.DisposeAsync();
        await _container.DisposeAsync();
    }

    private async Task RunScriptAsync(string path)
    {
        // ON_ERROR_STOP makes psql exit non-zero if any statement fails.
        var script = "\\set ON_ERROR_STOP on\n" + await File.ReadAllTextAsync(path);
        var result = await _container.ExecScriptAsync(script);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{path} failed:\n{result.Stderr}");
    }

    // Walk up from the test's bin folder until we find the file in the repo.
    private static string FindRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not find {relativePath} above {AppContext.BaseDirectory}");
    }

    private async Task SeedAsync()
    {
        await using var conn = await DataSource.OpenConnectionAsync();

        await conn.ExecuteAsync(@"INSERT INTO players (player_id, name) VALUES
            (1, 'Sharpshooter'), (2, 'Average'), (3, 'Rookie'), (4, 'Bench'), (5, 'LowMinutes')");

        // 2023: the history the baseline is built from (80 games, 20 min/game)
        await Insert(conn, 1, 2023, "all", 80, 96000, 30, 20m);
        await Insert(conn, 2, 2023, "all", 80, 96000, 10, 20m);
        // Decoy: a different situation that must be ignored when asking for 'all'
        await Insert(conn, 1, 2023, "5on5", 80, 96000, 100, 1m);

        // 2024: the season being evaluated
        await Insert(conn, 1, 2024, "all", 80, 96000, 24, 20m);
        await Insert(conn, 2, 2024, "all", 80, 96000, 12, 20m);
        await Insert(conn, 3, 2024, "all", 80, 96000, 15, 15m);  // rookie: no history
        await Insert(conn, 4, 2024, "all", 5, 6000, 3, 2m);      // too few games (< 10)
        await Insert(conn, 5, 2024, "all", 20, 6000, 4, 3m);     // too little ice time (5 min/game)

        await SeedPointsAsync(conn);
        await SeedSplitAsync(conn);
    }

    // Points model data lives in '5on4' so it can't change the 'all' numbers above.
    // Every 2023 total is chosen so league goals/xG = 1, on-ice goals/xG = 1,
    // forward assist shares = 0.4 primary and 0.3 secondary, defense = 0.2 and 0.3.
    private static async Task SeedPointsAsync(NpgsqlConnection conn)
    {
        await conn.ExecuteAsync(@"INSERT INTO players (player_id, name) VALUES
            (10, 'Playmaker'), (11, 'Passenger'), (12, 'Blueliner'), (13, 'Newcomer'), (14, 'Solo')");

        //                                 id  season  pos  G   xG   oiGF oiXGF A1  A2
        await InsertPoints(conn, 10, 2023, "C", 20, 20m, 60, 60m, 20, 10);  // 40 teammate goals
        await InsertPoints(conn, 11, 2023, "C", 10, 10m, 30, 30m, 4, 8);    // 20 teammate goals
        await InsertPoints(conn, 12, 2023, "D", 5, 5m, 45, 45m, 8, 12);     // 40 teammate goals

        await InsertPoints(conn, 10, 2024, "C", 12, 10m, 60, 50m, 30, 8);
        await InsertPoints(conn, 12, 2024, "D", 4, 5m, 40, 50m, 10, 10);
        await InsertPoints(conn, 13, 2024, "C", 5, 5m, 25, 25m, 8, 6);      // no history
        await InsertPoints(conn, 14, 2024, "C", 3, 6m, 4, 5m, 1, 0);        // own xG > on-ice xG
    }

    // Split model data lives in 2040-2041, far from the seasons the other tests evaluate.
    // Splitter has no assists and every on-ice goal is his own, so expected points are just
    // expected goals, which keeps the hand-worked numbers simple. His power-play finishing
    // (5 goals on 2 xG) is far better than his even-strength finishing (10 on 10).
    private static async Task SeedSplitAsync(NpgsqlConnection conn)
    {
        await conn.ExecuteAsync(@"INSERT INTO players (player_id, name) VALUES (20, 'Splitter'), (21, 'Grinder')");

        //                                id  season situation  GP  TOI     G   xG   oiGF oiXGF A1 A2
        await InsertSituation(conn, 20, 2040, "all",  80, 96000, 15, 12m, 15, 12m, 0, 0);
        await InsertSituation(conn, 20, 2040, "5on5", 80, 80000, 10, 10m, 10, 10m, 0, 0);
        await InsertSituation(conn, 20, 2040, "5on4", 80, 16000, 5, 2m, 5, 2m, 0, 0);

        await InsertSituation(conn, 20, 2041, "all",  80, 96000, 12, 12m, 12, 12m, 0, 0);
        await InsertSituation(conn, 20, 2041, "5on5", 80, 80000, 6, 8m, 6, 8m, 0, 0);
        await InsertSituation(conn, 20, 2041, "5on4", 80, 16000, 6, 4m, 6, 4m, 0, 0);

        // Grinder barely plays on the PP (600 s all season) but qualifies on his 'all' row.
        // 2 of his points are outside 5on5 and 5on4, so they land in the "other" bucket.
        await InsertSituation(conn, 21, 2041, "all",  80, 96000, 8, 9m, 30, 28m, 12, 6);
        await InsertSituation(conn, 21, 2041, "5on5", 80, 90000, 7, 8m, 26, 25m, 10, 5);
        await InsertSituation(conn, 21, 2041, "5on4", 80, 600, 0, 0.5m, 2, 2m, 1, 1);
    }

    private static Task InsertSituation(NpgsqlConnection conn, int playerId, int season, string situation,
                                        int games, int icetimeSeconds, int goals, decimal xGoals,
                                        int oiGoalsFor, decimal oiXGoalsFor, int primary, int secondary) =>
        conn.ExecuteAsync(@"
            INSERT INTO skater_stats (player_id, season, situation, team, position, games_played,
                icetime_seconds, goals, primary_assists, secondary_assists, points, shots_on_goal,
                shot_attempts, x_goals, hits, shots_blocked, oi_goals_for, oi_xgoals_for,
                oi_shots_for, oi_goals_against, oi_xgoals_against, oi_shots_against)
            VALUES (@playerId, @season, @situation, 'TST', 'C', @games, @icetimeSeconds,
                @goals, @primary, @secondary, @goals + @primary + @secondary, 0, 0, @xGoals, 0, 0,
                @oiGoalsFor, @oiXGoalsFor, 0, 0, 0, 0)",
            new { playerId, season, situation, games, icetimeSeconds, goals, xGoals, oiGoalsFor, oiXGoalsFor, primary, secondary });

    private static Task InsertPoints(NpgsqlConnection conn, int playerId, int season, string position,
                                     int goals, decimal xGoals, int oiGoalsFor, decimal oiXGoalsFor,
                                     int primary, int secondary) =>
        conn.ExecuteAsync(@"
            INSERT INTO skater_stats (player_id, season, situation, team, position, games_played,
                icetime_seconds, goals, primary_assists, secondary_assists, points, shots_on_goal,
                shot_attempts, x_goals, hits, shots_blocked, oi_goals_for, oi_xgoals_for,
                oi_shots_for, oi_goals_against, oi_xgoals_against, oi_shots_against)
            VALUES (@playerId, @season, '5on4', 'TST', @position, 80, 96000,
                @goals, @primary, @secondary, @goals + @primary + @secondary, 0, 0, @xGoals, 0, 0,
                @oiGoalsFor, @oiXGoalsFor, 0, 0, 0, 0)",
            new { playerId, season, position, goals, xGoals, oiGoalsFor, oiXGoalsFor, primary, secondary });

    private static Task Insert(NpgsqlConnection conn, int playerId, int season, string situation,
                               int games, int icetimeSeconds, int goals, decimal xGoals) =>
        conn.ExecuteAsync(@"
            INSERT INTO skater_stats (player_id, season, situation, team, position, games_played,
                icetime_seconds, goals, primary_assists, secondary_assists, points, shots_on_goal,
                shot_attempts, x_goals, hits, shots_blocked, oi_goals_for, oi_xgoals_for,
                oi_shots_for, oi_goals_against, oi_xgoals_against, oi_shots_against)
            VALUES (@playerId, @season, @situation, 'TST', 'C', @games, @icetimeSeconds,
                @goals, 0, 0, @goals, 0, 0, @xGoals, 0, 0, 0, 0, 0, 0, 0, 0)",
            new { playerId, season, situation, games, icetimeSeconds, goals, xGoals });
}