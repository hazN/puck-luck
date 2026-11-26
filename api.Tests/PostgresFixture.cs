using Dapper;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

public class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:16")
        .Build();

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        await RunScriptAsync(FindRepoFile("schema.sql"));
        await RunScriptAsync(FindRepoFile("sql/player_gaps.sql"));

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
    }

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