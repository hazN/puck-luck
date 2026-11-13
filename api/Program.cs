var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/leaders", (string? direction) =>
{
    // Hard-coded for now. Later this comes from the player_gaps() function.
    var sample = new[]
    {
        new PlayerGap("Artturi Lehkonen", "COL", 10, 4.9, 5.5),
        new PlayerGap("Evan Bouchard",    "EDM",  7, 2.3, 4.2),
        new PlayerGap("Carter Verhaeghe", "FLA",  8, 4.3, 3.8),
    };

    var ordered = direction == "under"
        ? sample.OrderBy(p => p.GapVsHimself)
        : sample.OrderByDescending(p => p.GapVsHimself);

    return Results.Ok(ordered);
});

app.Run();

record PlayerGap(string Name, string Team, int Goals, double ExpectedGoals, double GapVsHimself);