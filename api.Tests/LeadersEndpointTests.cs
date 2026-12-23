using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

// Runs the real app in memory against the Testcontainers database, so the SQL in
// Program.cs is tested end to end, not just the parser.
[Collection("db")]
public class LeadersEndpointTests : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public LeadersEndpointTests(PostgresFixture db)
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("ConnectionStrings:Hockey", db.ConnectionString));
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task Goals_IsTheDefaultMetric()
    {
        // k = 20 to match the hand-worked numbers in PlayerGapsTests (the API default is 40).
        var rows = await _client.GetFromJsonAsync<List<GoalsDto>>("/leaders?season=2024&k=20");

        // Only players with 20+ xG of history: Sharpshooter (gap -1) then Average (gap -3).
        Assert.Equal(new[] { "Sharpshooter", "Average" }, rows!.Select(r => r.Name));
        Assert.Equal(-1.0, rows![0].GapVsHimself);
        Assert.Equal("C", rows![0].Position);
        // ExpectedGoals is his personal baseline (25), not raw xG (20), so the numbers add up.
        Assert.Equal(25.0, rows![0].ExpectedGoals);
        Assert.Equal(rows![0].Goals - rows![0].ExpectedGoals, rows![0].GapVsHimself);
    }

    [Fact]
    public async Task Points_ReturnsTheGapAndItsThreeParts()
    {
        var rows = await _client.GetFromJsonAsync<List<PointsDto>>(
            "/leaders?season=2024&situation=5on4&metric=points");

        // Playmaker is the only 5on4 player with 20+ xG of history.
        var p = Assert.Single(rows!);
        Assert.Equal("Playmaker", p.Name);
        Assert.Equal(50, p.Points);
        Assert.Equal("C", p.Position);
        // Each value is rounded to 1 decimal by the API, so allow a little rounding drift.
        Assert.Equal(p.PointsGap, p.OwnShooting + p.Teammates + p.AssistShare, tolerance: 0.15);
    }

    [Theory]
    [InlineData("C", 2)]
    [InlineData("F", 2)]   // F is any forward
    [InlineData("D", 0)]   // every goals seed player is a center
    public async Task Position_FiltersTheRanking(string position, int expected)
    {
        var rows = await _client.GetFromJsonAsync<List<GoalsDto>>($"/leaders?season=2024&k=20&position={position}");

        Assert.Equal(expected, rows!.Count);
    }

    [Fact]
    public async Task UnknownPosition_Returns400()
    {
        var res = await _client.GetAsync("/leaders?position=G");

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task UnknownMetric_Returns400()
    {
        var res = await _client.GetAsync("/leaders?metric=assists");

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    private record GoalsDto(string Name, string Team, string Position, int Goals, double ExpectedGoals, double GapVsHimself);
    private record PointsDto(string Name, string Team, string Position, int Points, double ExpectedPoints, double PointsGap,
                             double OwnShooting, double Teammates, double AssistShare);
}
