using Dapper;
using Xunit;

// Seed data is in PostgresFixture.SeedSplitAsync (seasons 2040-2041).
[Collection("db")]
public class PlayerPointsGapsSplitTests
{
    private readonly PostgresFixture _db;
    public PlayerPointsGapsSplitTests(PostgresFixture db) => _db = db;

    private const string SplitSql = @"
        SELECT name                           AS Name,
               goals                          AS Goals,
               assists                        AS Assists,
               points                         AS Points,
               expected_points::float8        AS ExpectedPoints,
               points_gap::float8             AS PointsGap,
               gap_own_shooting::float8       AS GapOwnShooting,
               gap_teammates::float8          AS GapTeammates,
               gap_assist_share::float8       AS GapAssistShare,
               ev_points                      AS EvPoints,
               ev_expected_points::float8     AS EvExpectedPoints,
               ev_points_gap::float8          AS EvPointsGap,
               pp_points                      AS PpPoints,
               pp_expected_points::float8     AS PpExpectedPoints,
               pp_points_gap::float8          AS PpPointsGap,
               other_points                   AS OtherPoints,
               other_points_gap::float8       AS OtherPointsGap
        FROM player_points_gaps_split(2041, p_k_goals => @k, p_k_onice => @k,
                                      p_k_primary => @k, p_k_secondary => @k)";

    private async Task<Dictionary<string, SplitRow>> GetAsync(decimal k)
    {
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        var rows = await conn.QueryAsync<SplitRow>(SplitSql, new { k });
        return rows.ToDictionary(r => r.Name);
    }

    [Fact]
    public async Task EachBucket_UsesItsOwnFinishingHistory()
    {
        var p = (await GetAsync(0m))["Splitter"];

        // Even strength: 10 G on 10 xG before, so 8 xG now means 8 expected. He scored 6.
        Assert.Equal(6, p.EvPoints);
        Assert.Equal(8.0, p.EvExpectedPoints, 6);
        Assert.Equal(-2.0, p.EvPointsGap, 6);

        // Power play: 5 G on 2 xG before (2.5x), so 4 xG now means 10 expected. He scored 6.
        Assert.Equal(6, p.PpPoints);
        Assert.Equal(10.0, p.PpExpectedPoints, 6);
        Assert.Equal(-4.0, p.PpPointsGap, 6);

        Assert.Equal(18.0, p.ExpectedPoints, 6);
        Assert.Equal(-6.0, p.PointsGap, 6);
    }

    [Fact]
    public async Task Split_DiffersFromTheAllSituationsModel_ForTheSamePlayer()
    {
        // One 'all' ratio (15 G on 12 xG = 1.25) gives 12 * 1.25 = 15 expected, not 18:
        // it can't tell that his xG this season came more from 5on5, where he finishes worse.
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        var all = await conn.ExecuteScalarAsync<double>(@"
            SELECT expected_points::float8 FROM player_points_gaps(2041, p_situation => 'all',
                p_k_goals => 0, p_k_onice => 0, p_k_primary => 0, p_k_secondary => 0)
            WHERE name = 'Splitter'");

        Assert.Equal(15.0, all, 6);
        Assert.Equal(18.0, (await GetAsync(0m))["Splitter"].ExpectedPoints, 6);
    }

    [Fact]
    public async Task Buckets_AddUpToTheAllRow()
    {
        var g = (await GetAsync(40m))["Grinder"];

        // 'all' row: 8 G, 12 + 6 A = 26 points. 5on5 has 22, 5on4 has 2, the rest is "other".
        Assert.Equal(8, g.Goals);
        Assert.Equal(18, g.Assists);
        Assert.Equal(26, g.Points);
        Assert.Equal(22, g.EvPoints);
        Assert.Equal(2, g.PpPoints);
        Assert.Equal(2, g.OtherPoints);
    }

    [Fact]
    public async Task PlayerWithLittlePowerPlayTime_StillQualifies_FromHisAllRow()
    {
        // Grinder's 5on4 row has 600 seconds all season, far under 12 minutes a game.
        var rows = await GetAsync(40m);

        Assert.Contains("Grinder", rows.Keys);
        Assert.Equal(new[] { "Grinder", "Splitter" }, rows.Keys.OrderBy(n => n));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(40)]
    [InlineData(1000)]
    public async Task GapIdentities_HoldForEveryPlayer(int k)
    {
        foreach (var p in (await GetAsync(k)).Values)
        {
            Assert.Equal(p.PointsGap, p.EvPointsGap + p.PpPointsGap + p.OtherPointsGap, 6);
            Assert.Equal(p.PointsGap, p.GapOwnShooting + p.GapTeammates + p.GapAssistShare, 6);
            Assert.Equal(p.Points - p.ExpectedPoints, p.PointsGap, 6);
        }
    }
}

public record SplitRow(string Name, int Goals, int Assists, int Points, double ExpectedPoints,
                       double PointsGap, double GapOwnShooting, double GapTeammates,
                       double GapAssistShare, int EvPoints, double EvExpectedPoints,
                       double EvPointsGap, int PpPoints, double PpExpectedPoints,
                       double PpPointsGap, int OtherPoints, double OtherPointsGap);
