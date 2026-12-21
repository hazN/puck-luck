public sealed record LeaderQuery(int Take, string Situation, decimal K, string Order, string Metric,
                                 string? Position = null);

public static class LeaderQueryParser
{
    public static readonly string[] AllowedSituations = { "all", "5on5", "5on4", "4on5", "other" };
    public static readonly string[] AllowedMetrics = { "goals", "points" };
    // C, L, R and D are MoneyPuck's positions; F means any forward (C, L or R).
    public static readonly string[] AllowedPositions = { "C", "L", "R", "D", "F" };

    public static (LeaderQuery? Query, string? Error) Parse(
        int? limit, string? situation, decimal? k, string? direction, string? metric = null,
        string? position = null)
    {
        var take = limit ?? 10;
        if (take < 1 || take > 50)
            return (null, "limit must be between 1 and 50");

        var sit = situation ?? "all";
        if (!AllowedSituations.Contains(sit))
            return (null, "situation must be one of: " + string.Join(", ", AllowedSituations));

        var shrink = k ?? 40m;
        if (shrink < 0 || shrink > 1000)
            return (null, "k must be between 0 and 1000");

        // metric only ever picks one of two fixed SQL statements in Program.cs.
        var what = metric ?? "goals";
        if (!AllowedMetrics.Contains(what))
            return (null, "metric must be one of: " + string.Join(", ", AllowedMetrics));

        // position is only ever a parameter value, never SQL text.
        var pos = position?.Trim().ToUpperInvariant();
        if (pos is not null && !AllowedPositions.Contains(pos))
            return (null, "position must be one of: " + string.Join(", ", AllowedPositions));

        var order = direction == "under" ? "ASC" : "DESC";
        return (new LeaderQuery(take, sit, shrink, order, what, pos), null);
    }
}
