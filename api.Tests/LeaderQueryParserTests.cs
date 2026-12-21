using Xunit;

public class LeaderQueryParserTests
{
    [Fact]
    public void Defaults_AreApplied_WhenNothingIsProvided()
    {
        var (query, error) = LeaderQueryParser.Parse(null, null, null, null);

        Assert.Null(error);
        Assert.NotNull(query);
        Assert.Equal(10, query!.Take);
        Assert.Equal("all", query.Situation);
        Assert.Equal(40m, query.K);
        Assert.Equal("DESC", query.Order);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(51)]
    public void Limit_OutOfRange_IsRejected(int limit)
    {
        var (query, error) = LeaderQueryParser.Parse(limit, null, null, null);

        Assert.Null(query);
        Assert.Contains("limit", error);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public void Limit_AtTheBoundaries_IsAccepted(int limit)
    {
        var (query, error) = LeaderQueryParser.Parse(limit, null, null, null);

        Assert.Null(error);
        Assert.Equal(limit, query!.Take);
    }

    [Fact]
    public void UnknownSituation_IsRejected()
    {
        var (query, error) = LeaderQueryParser.Parse(null, "banana", null, null);

        Assert.Null(query);
        Assert.Contains("situation", error);
    }

    [Fact]
    public void DirectionUnder_SortsAscending()
    {
        var (query, _) = LeaderQueryParser.Parse(null, null, null, "under");

        Assert.Equal("ASC", query!.Order);
    }

    [Theory]
    [InlineData("ASC; DROP TABLE players")]
    [InlineData("over")]
    [InlineData("")]
    public void AnyOtherDirection_FallsBackToDesc_NeverRawInput(string direction)
    {
        var (query, _) = LeaderQueryParser.Parse(null, null, null, direction);

        Assert.Equal("DESC", query!.Order);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1001)]
    public void K_OutOfRange_IsRejected(int k)
    {
        var (query, error) = LeaderQueryParser.Parse(null, null, (decimal)k, null);

        Assert.Null(query);
        Assert.Contains("k", error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public void K_AtTheBoundaries_IsAccepted(int k)
    {
        var (query, error) = LeaderQueryParser.Parse(null, null, (decimal)k, null);

        Assert.Null(error);
        Assert.Equal((decimal)k, query!.K);
    }
}
public class LeaderQueryParserMetricTests
{
    [Fact]
    public void Metric_DefaultsToGoals()
    {
        var (query, error) = LeaderQueryParser.Parse(null, null, null, null);

        Assert.Null(error);
        Assert.Equal("goals", query!.Metric);
    }

    [Theory]
    [InlineData("goals")]
    [InlineData("points")]
    public void KnownMetrics_AreAccepted(string metric)
    {
        var (query, error) = LeaderQueryParser.Parse(null, null, null, null, metric);

        Assert.Null(error);
        Assert.Equal(metric, query!.Metric);
    }

    [Theory]
    [InlineData("assists")]
    [InlineData("Points")]
    [InlineData("points; DROP TABLE players")]
    public void UnknownMetric_IsRejected(string metric)
    {
        var (query, error) = LeaderQueryParser.Parse(null, null, null, null, metric);

        Assert.Null(query);
        Assert.Contains("metric", error);
    }
}

public class LeaderQueryParserPositionTests
{
    [Fact]
    public void Position_DefaultsToNull_MeaningEveryone()
    {
        var (query, _) = LeaderQueryParser.Parse(null, null, null, null);

        Assert.Null(query!.Position);
    }

    [Theory]
    [InlineData("D", "D")]
    [InlineData("f", "F")]
    [InlineData(" c ", "C")]
    public void Position_IsAccepted_AndUppercased(string position, string expected)
    {
        var (query, error) = LeaderQueryParser.Parse(null, null, null, null, null, position);

        Assert.Null(error);
        Assert.Equal(expected, query!.Position);
    }

    [Theory]
    [InlineData("G")]
    [InlineData("defense")]
    [InlineData("D' OR 1=1 --")]
    public void UnknownPosition_IsRejected(string position)
    {
        var (query, error) = LeaderQueryParser.Parse(null, null, null, null, null, position);

        Assert.Null(query);
        Assert.Contains("position", error);
    }
}
