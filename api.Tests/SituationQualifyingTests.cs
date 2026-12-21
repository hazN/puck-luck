using Dapper;
using Xunit;

// Who counts as a qualifying player for a situation result. Uses the split seed data
// (PostgresFixture.SeedSplitAsync, season 2041): Grinder has 80 games and 96000 s in his
// 'all' row but only 600 s on the power play, far under 12 minutes a game.
[Collection("db")]
public class SituationQualifyingTests
{
    private readonly PostgresFixture _db;
    public SituationQualifyingTests(PostgresFixture db) => _db = db;

    private async Task<List<string>> NamesAsync(string function, string situation)
    {
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        var names = await conn.QueryAsync<string>(
            $"SELECT name FROM {function}(2041, p_situation => @situation) ORDER BY name",
            new { situation });
        return names.ToList();
    }

    [Theory]
    [InlineData("player_gaps")]
    [InlineData("player_points_gaps")]
    public async Task PowerPlay_QualifiesPlayersOnTheirAllRow(string function)
    {
        // Before the fix, 5on4 ice time was checked against 12 min a game and this was empty.
        Assert.Contains("Grinder", await NamesAsync(function, "5on4"));
    }

    [Theory]
    [InlineData("player_gaps")]
    [InlineData("player_points_gaps")]
    public async Task EverySituation_ReturnsTheSamePlayersAsAll(string function)
    {
        var all = await NamesAsync(function, "all");

        Assert.Equal(all, await NamesAsync(function, "5on5"));
        Assert.Equal(all, await NamesAsync(function, "5on4"));
    }

    [Fact]
    public async Task PowerPlayRow_StillScoresPowerPlayGoalsOnly()
    {
        // Qualifying uses the 'all' row, but the numbers must still come from the 5on4 row.
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        var goals = await conn.ExecuteScalarAsync<int>(
            "SELECT goals FROM player_gaps(2041, p_situation => '5on4') WHERE name = 'Splitter'");

        Assert.Equal(6, goals);   // 6 PP goals in 2041; his 'all' row has 12
    }
}
