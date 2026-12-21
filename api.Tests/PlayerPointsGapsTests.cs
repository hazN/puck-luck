using Dapper;
using Xunit;

// Seed data is in PostgresFixture.SeedPointsAsync. Expected values are worked out by hand
// in the comments, from the 2023 history: league goals/xG = 1, on-ice goals/xG = 1,
// forwards 0.4 primary + 0.3 secondary assists per teammate goal, defense 0.2 + 0.3.
[Collection("db")]
public class PlayerPointsGapsTests
{
    private readonly PostgresFixture _db;
    public PlayerPointsGapsTests(PostgresFixture db) => _db = db;

    private const string PointsSql = @"
        SELECT name                      AS Name,
               points                    AS Points,
               his_ratio::float8         AS HisRatio,
               onice_ratio::float8       AS OniceRatio,
               primary_share::float8     AS PrimaryShare,
               secondary_share::float8   AS SecondaryShare,
               expected_goals::float8    AS ExpectedGoals,
               expected_assists::float8  AS ExpectedAssists,
               expected_points::float8   AS ExpectedPoints,
               points_gap::float8        AS PointsGap,
               gap_own_shooting::float8  AS GapOwnShooting,
               gap_teammates::float8     AS GapTeammates,
               gap_assist_share::float8  AS GapAssistShare
        FROM player_points_gaps(2024, p_situation => '5on4',
                                p_k_goals => @k, p_k_onice => @k,
                                p_k_primary => @k, p_k_secondary => @k)";

    private async Task<Dictionary<string, PointsRow>> GetAsync(decimal k)
    {
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        var rows = await conn.QueryAsync<PointsRow>(PointsSql, new { k });
        return rows.ToDictionary(r => r.Name);
    }

    [Fact]
    public async Task Playmaker_WithNoShrinkage_IsMeasuredAgainstHisOwnRates()
    {
        var p = (await GetAsync(0m))["Playmaker"];

        // His 2023: 20 G on 20 xG, 60 on-ice goals on 60 xG, 20 + 10 assists on 40 teammate goals.
        Assert.Equal(1.0, p.HisRatio, 6);
        Assert.Equal(1.0, p.OniceRatio, 6);
        Assert.Equal(0.5, p.PrimaryShare, 6);
        Assert.Equal(0.25, p.SecondaryShare, 6);

        // 2024: expected goals 10, expected teammate goals 50 - 10 = 40, assists 40 * 0.75 = 30
        Assert.Equal(10.0, p.ExpectedGoals, 6);
        Assert.Equal(30.0, p.ExpectedAssists, 6);
        Assert.Equal(40.0, p.ExpectedPoints, 6);
        Assert.Equal(10.0, p.PointsGap, 6);          // 50 points - 40

        Assert.Equal(2.0, p.GapOwnShooting, 6);      // 12 goals - 10
        Assert.Equal(6.0, p.GapTeammates, 6);        // (48 actual - 40 expected teammate goals) * 0.75
        Assert.Equal(2.0, p.GapAssistShare, 6);      // 38 assists - 48 * 0.75
    }

    [Fact]
    public async Task Defenseman_GetsHisOwnShares_AndCanRunCold()
    {
        var p = (await GetAsync(0m))["Blueliner"];

        Assert.Equal(0.2, p.PrimaryShare, 6);        // 8 / 40
        Assert.Equal(0.3, p.SecondaryShare, 6);      // 12 / 40
        Assert.Equal(27.5, p.ExpectedPoints, 6);     // 5 + (50 - 5) * 0.5
        Assert.Equal(-3.5, p.PointsGap, 6);          // 24 - 27.5
        Assert.Equal(-1.0, p.GapOwnShooting, 6);     // 4 - 5
        Assert.Equal(-4.5, p.GapTeammates, 6);       // (36 - 45) * 0.5
        Assert.Equal(2.0, p.GapAssistShare, 6);      // 20 - 36 * 0.5
    }

    [Fact]
    public async Task Newcomer_WithNoHistory_GetsLeagueAndForwardAverages()
    {
        // k = 0 with no history would divide by zero without the fallback.
        var p = (await GetAsync(0m))["Newcomer"];

        Assert.Equal(1.0, p.HisRatio, 6);
        Assert.Equal(1.0, p.OniceRatio, 6);
        Assert.Equal(0.4, p.PrimaryShare, 6);
        Assert.Equal(0.3, p.SecondaryShare, 6);
        Assert.Equal(19.0, p.ExpectedPoints, 6);     // 5 + (25 - 5) * 0.7
        Assert.Equal(0.0, p.PointsGap, 6);
    }

    [Fact]
    public async Task ExpectedTeammateGoals_NeverGoBelowZero()
    {
        // Solo's own expected goals (6) are more than his whole on-ice expectation (5).
        var p = (await GetAsync(0m))["Solo"];

        Assert.Equal(0.0, p.ExpectedAssists, 6);
        Assert.Equal(6.0, p.ExpectedPoints, 6);
        Assert.Equal(-2.0, p.PointsGap, 6);          // 4 - 6
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(1000)]
    public async Task GapParts_AlwaysAddUpToThePointsGap(int k)
    {
        foreach (var p in (await GetAsync(k)).Values)
        {
            Assert.Equal(p.PointsGap, p.GapOwnShooting + p.GapTeammates + p.GapAssistShare, 6);
            Assert.Equal(p.ExpectedPoints, p.ExpectedGoals + p.ExpectedAssists, 6);
            Assert.Equal(p.Points - p.ExpectedPoints, p.PointsGap, 6);
        }
    }

    [Fact]
    public async Task Shrinkage_PullsAssistSharesTowardThePositionAverage()
    {
        var none = (await GetAsync(0m))["Playmaker"].PrimaryShare;      // his own: 20 / 40 = 0.5
        var some = (await GetAsync(20m))["Playmaker"].PrimaryShare;     // (20 + 20 * 0.4) / 60
        var heavy = (await GetAsync(1_000_000m))["Playmaker"].PrimaryShare;

        Assert.Equal(0.5, none, 6);
        Assert.Equal(28.0 / 60.0, some, 6);
        Assert.InRange(heavy, 0.3999, 0.4001);
    }

    [Fact]
    public async Task OnlyTheRequestedSituation_IsUsed()
    {
        // The 'all' players from PlayerGapsTests must not show up in '5on4'.
        var rows = await GetAsync(0m);

        Assert.Equal(new[] { "Blueliner", "Newcomer", "Playmaker", "Solo" }, rows.Keys.OrderBy(n => n));
    }
}

public record PointsRow(string Name, short Points, double HisRatio, double OniceRatio,
                        double PrimaryShare, double SecondaryShare, double ExpectedGoals,
                        double ExpectedAssists, double ExpectedPoints, double PointsGap,
                        double GapOwnShooting, double GapTeammates, double GapAssistShare);
