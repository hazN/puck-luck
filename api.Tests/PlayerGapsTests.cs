using Dapper;
using Xunit;

public class PlayerGapsTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _db;
    public PlayerGapsTests(PostgresFixture db) => _db = db;

    private const string GapsSql = @"
        SELECT name                      AS Name,
               prior_xg::float8          AS PriorXg,
               league_ratio::float8      AS LeagueRatio,
               his_ratio::float8         AS HisRatio,
               personal_expected::float8 AS PersonalExpected,
               gap_vs_himself::float8    AS GapVsHimself,
               gap_vs_league::float8     AS GapVsLeague
        FROM player_gaps(2024, p_situation => 'all', p_k => @k)";

    private async Task<Dictionary<string, GapRow>> GetGapsAsync(decimal k)
    {
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        var rows = await conn.QueryAsync<GapRow>(GapsSql, new { k });
        return rows.ToDictionary(r => r.Name);
    }

    [Fact]
    public async Task LeagueRatio_UsesOnlyEarlierSeasons_AndOnlyTheRequestedSituation()
    {
        var gaps = await GetGapsAsync(20m);

        // 2023 'all': 40 goals / 40 xG = 1.0. The 5on5 decoy row must not leak in.
        Assert.All(gaps.Values, r => Assert.Equal(1.0, r.LeagueRatio, 6));
    }

    [Fact]
    public async Task Sharpshooter_IsMeasuredAgainstHisOwnHistory()
    {
        var p = (await GetGapsAsync(20m))["Sharpshooter"];

        // ratio = (30 + 20*1.0) / (20 + 20) = 1.25; expected = 20 * 1.25 = 25
        Assert.Equal(20.0, p.PriorXg, 6);
        Assert.Equal(1.25, p.HisRatio, 6);
        Assert.Equal(25.0, p.PersonalExpected, 6);
        Assert.Equal(-1.0, p.GapVsHimself, 6);   // 24 - 25
        Assert.Equal(4.0, p.GapVsLeague, 6);     // 24 - 20*1.0
    }

    [Fact]
    public async Task AverageShooter_GetsABelowLeagueBaseline()
    {
        var p = (await GetGapsAsync(20m))["Average"];

        // ratio = (10 + 20) / (20 + 20) = 0.75; expected = 15
        Assert.Equal(0.75, p.HisRatio, 6);
        Assert.Equal(15.0, p.PersonalExpected, 6);
        Assert.Equal(-3.0, p.GapVsHimself, 6);   // 12 - 15
        Assert.Equal(-8.0, p.GapVsLeague, 6);    // 12 - 20
    }

    [Fact]
    public async Task Rookie_WithNoHistory_GetsTheLeagueRatio()
    {
        var p = (await GetGapsAsync(20m))["Rookie"];

        Assert.Equal(0.0, p.PriorXg, 6);
        Assert.Equal(1.0, p.HisRatio, 6);
        Assert.Equal(0.0, p.GapVsHimself, 6);    // 15 - 15*1.0
    }

    [Fact]
    public async Task Rookie_WithKZero_StillFallsBackToTheLeagueRatio()
    {
        // k = 0 and no history would divide by zero without the fallback.
        var p = (await GetGapsAsync(0m))["Rookie"];

        Assert.Equal(1.0, p.HisRatio, 6);
    }

    [Fact]
    public async Task PlayersBelowTheGamesOrMinutesCutoffs_AreExcluded()
    {
        var gaps = await GetGapsAsync(20m);

        Assert.DoesNotContain("Bench", gaps.Keys);       // 5 games
        Assert.DoesNotContain("LowMinutes", gaps.Keys);  // 5 min/game
        Assert.Equal(3, gaps.Count);
    }

    [Fact]
    public async Task LargerK_PullsAPlayerTowardTheLeagueAverage()
    {
        var noShrink = (await GetGapsAsync(0m))["Sharpshooter"].HisRatio;      // his own: 1.5
        var medium = (await GetGapsAsync(20m))["Sharpshooter"].HisRatio;     // 1.25
        var heavy = (await GetGapsAsync(1000m))["Sharpshooter"].HisRatio;   // ~1.0098

        Assert.True(noShrink > medium && medium > heavy);
        Assert.InRange(heavy, 1.0, 1.02);
    }
}

public record GapRow(string Name, double PriorXg, double LeagueRatio, double HisRatio,
                     double PersonalExpected, double GapVsHimself, double GapVsLeague);