public sealed record PlayerQuery(string NamePattern, string Situation);

public static class PlayerQueryParser
{
    public const int MinNameLength = 3;
    public const int MaxNameLength = 50;

    public static (PlayerQuery? Query, string? Error) Parse(string? name, string? situation)
    {
        var trimmed = MatchMoneyPuckSpelling(name ?? "").Trim();
        if (trimmed.Length < MinNameLength || trimmed.Length > MaxNameLength)
            return (null, $"name must be {MinNameLength} to {MaxNameLength} characters");

        var sit = situation ?? "all";
        if (!LeaderQueryParser.AllowedSituations.Contains(sit))
            return (null, "situation must be one of: " + string.Join(", ", LeaderQueryParser.AllowedSituations));

        return (new PlayerQuery(EscapeLike(trimmed), sit), null);
    }

    // MoneyPuck's files drop every non-ASCII character from names (Stützle is stored as
    // "Sttzle", Lafrenière as "Lafrenire"). Doing the same to the search lets the correct
    // spelling find them. The stored names stay exactly as MoneyPuck publishes them.
    public static string MatchMoneyPuckSpelling(string value) =>
        new string(value.Where(c => c < 128).ToArray());

    // The name is matched with ILIKE, where % and _ are wildcards. Escape them (and the
    // escape character itself) so "%" searches for a literal percent sign instead of
    // matching every player. The value is still passed as a parameter, never put in SQL text.
    public static string EscapeLike(string value) =>
        value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}
