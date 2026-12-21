public sealed record PlayerQuery(string NamePattern, string Situation);

public static class PlayerQueryParser
{
    public const int MinNameLength = 3;
    public const int MaxNameLength = 50;

    public static (PlayerQuery? Query, string? Error) Parse(string? name, string? situation)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length < MinNameLength || trimmed.Length > MaxNameLength)
            return (null, $"name must be {MinNameLength} to {MaxNameLength} characters");

        var sit = situation ?? "all";
        if (!LeaderQueryParser.AllowedSituations.Contains(sit))
            return (null, "situation must be one of: " + string.Join(", ", LeaderQueryParser.AllowedSituations));

        return (new PlayerQuery(EscapeLike(trimmed), sit), null);
    }

    // The name is matched with ILIKE, where % and _ are wildcards. Escape them (and the
    // escape character itself) so "%" searches for a literal percent sign instead of
    // matching every player. The value is still passed as a parameter, never put in SQL text.
    public static string EscapeLike(string value) =>
        value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}
