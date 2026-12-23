using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

// /players end to end against the Testcontainers database. Seed data: PostgresFixture.
[Collection("db")]
public class PlayersEndpointTests : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public PlayersEndpointTests(PostgresFixture db)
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
    public async Task Name_MatchesPartOfTheName_IgnoringCase()
    {
        var rows = await _client.GetFromJsonAsync<List<PlayerDto>>("/players?name=SHARP&season=2024");

        var p = Assert.Single(rows!);
        Assert.Equal("Sharpshooter", p.Name);
        Assert.Equal("C", p.Position);
        Assert.Equal(80, p.GamesPlayed);
        Assert.Equal(20.0, p.IceTimePerGame);   // 96000 s over 80 games
        Assert.Equal(24, p.Goals);
        Assert.True(p.Qualified);
        Assert.Equal(p.Goals - p.ExpectedGoals!.Value, p.GoalsGap!.Value, 1);
    }

    [Fact]
    public async Task PlayerWhoDoesNotQualify_StillGetsHisStats_WithoutGaps()
    {
        // Bench played 5 games in 2024, under the 10 game minimum.
        var p = Assert.Single((await _client.GetFromJsonAsync<List<PlayerDto>>("/players?name=bench&season=2024"))!);

        Assert.Equal(5, p.GamesPlayed);
        Assert.Equal(3, p.Goals);
        Assert.False(p.Qualified);
        Assert.Null(p.GoalsGap);
        Assert.Null(p.PointsGap);
    }

    [Fact]
    public async Task Situation_ReturnsThatSituationsStats_AndThePointsBreakdown()
    {
        var p = Assert.Single((await _client.GetFromJsonAsync<List<PlayerDto>>(
            "/players?name=playmaker&season=2024&situation=5on4"))!);

        Assert.Equal("5on4", p.Situation);
        Assert.Equal(50, p.Points);
        Assert.Equal(38, p.Assists);
        // Each value is rounded to 1 decimal by the API, so allow a little rounding drift.
        Assert.Equal(p.PointsGap!.Value, p.OwnShooting!.Value + p.Teammates!.Value + p.AssistShare!.Value, 0.15);
    }

    [Fact]
    public async Task UnknownName_Returns404()
    {
        var res = await _client.GetAsync("/players?name=Gretzky&season=2024");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Wildcards_AreSearchedLiterally_NotMatchingEveryone()
    {
        // Unescaped, '%%%' would match every player. Escaped, no name contains it.
        var res = await _client.GetAsync("/players?name=" + Uri.EscapeDataString("%%%") + "&season=2024");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task ShortName_Returns400()
    {
        var res = await _client.GetAsync("/players?name=ab");

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task History_ReturnsOneRowPerSeason_InOrder()
    {
        var rows = await _client.GetFromJsonAsync<List<PlayerDto>>("/players/history?name=sharpshooter");

        Assert.Equal(new[] { 2023, 2024 }, rows!.Select(r => r.Season));
        Assert.Equal(new[] { 30, 24 }, rows!.Select(r => r.Goals));
        // 2023 is the first season in the data, so there is no earlier history to compare to.
        Assert.Null(rows![0].GoalsGap);
        Assert.NotNull(rows![1].GoalsGap);
    }

    [Fact]
    public async Task History_UsesTheRequestedSituationOnly()
    {
        // Sharpshooter's 2023 5on5 decoy row has 100 goals; it must not leak into 'all'.
        var rows = await _client.GetFromJsonAsync<List<PlayerDto>>("/players/history?name=sharpshooter&situation=5on5");

        var r = Assert.Single(rows!);
        Assert.Equal(100, r.Goals);
        Assert.Equal("5on5", r.Situation);
    }

    [Fact]
    public async Task History_WithSeveralMatches_Returns409WithTheirNames()
    {
        // Sharpshooter and Splitter both contain "ter".
        var res = await _client.GetAsync("/players/history?name=ter");

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("Sharpshooter", body);
        Assert.Contains("Splitter", body);
    }

    [Fact]
    public async Task History_UnknownName_Returns404()
    {
        var res = await _client.GetAsync("/players/history?name=Gretzky");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    private record PlayerDto(string Name, string Team, string Position, int Season, string Situation,
                             int GamesPlayed, double? IceTimePerGame, int Goals, int Assists, int Points,
                             int Shots, int ShotAttempts, int Hits, int ShotsBlocked, int OnIceGoalsFor,
                             int OnIceGoalsAgainst, double XGoals, bool Qualified, double? PriorXg,
                             double? ExpectedGoals, double? GoalsGap, double? ExpectedPoints,
                             double? PointsGap, double? OwnShooting, double? Teammates, double? AssistShare);
}
