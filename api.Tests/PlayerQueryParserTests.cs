using Xunit;

public class PlayerQueryParserTests
{
    [Fact]
    public void Defaults_AreApplied_WhenOnlyANameIsProvided()
    {
        var (query, error) = PlayerQueryParser.Parse("Vilardi", null);

        Assert.Null(error);
        Assert.Equal("Vilardi", query!.NamePattern);
        Assert.Equal("all", query.Situation);
    }

    [Fact]
    public void Name_IsTrimmed()
    {
        var (query, _) = PlayerQueryParser.Parse("  Vilardi ", null);

        Assert.Equal("Vilardi", query!.NamePattern);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("ab")]
    public void Name_TooShortOrMissing_IsRejected(string? name)
    {
        var (query, error) = PlayerQueryParser.Parse(name, null);

        Assert.Null(query);
        Assert.Contains("name", error);
    }

    [Fact]
    public void Name_TooLong_IsRejected()
    {
        var (query, error) = PlayerQueryParser.Parse(new string('a', 51), null);

        Assert.Null(query);
        Assert.Contains("name", error);
    }

    [Theory]
    [InlineData("5on4")]
    [InlineData("other")]
    public void AllowedSituation_IsAccepted(string situation)
    {
        var (query, error) = PlayerQueryParser.Parse("Vilardi", situation);

        Assert.Null(error);
        Assert.Equal(situation, query!.Situation);
    }

    [Fact]
    public void UnknownSituation_IsRejected()
    {
        var (query, error) = PlayerQueryParser.Parse("Vilardi", "5on3");

        Assert.Null(query);
        Assert.Contains("situation", error);
    }

    [Theory]
    [InlineData("Stützle", "Sttzle")]
    [InlineData("Lafrenière", "Lafrenire")]
    [InlineData("Slafkovský", "Slafkovsk")]
    public void AccentedLetters_AreDropped_LikeMoneyPuckDoes(string name, string expected)
    {
        var (query, _) = PlayerQueryParser.Parse(name, null);

        Assert.Equal(expected, query!.NamePattern);
    }

    [Fact]
    public void NameThatIsOnlyAccents_IsRejected_AsTooShort()
    {
        var (query, error) = PlayerQueryParser.Parse("éèü", null);

        Assert.Null(query);
        Assert.Contains("name", error);
    }

    [Theory]
    [InlineData("100%", @"100\%")]
    [InlineData("a_b", @"a\_b")]
    [InlineData(@"a\b", @"a\\b")]
    [InlineData("'; DROP TABLE players; --", "'; DROP TABLE players; --")]
    public void LikeWildcards_AreEscaped(string name, string expected)
    {
        // Quotes and SQL keywords pass through unchanged: they are harmless because the
        // value is sent as a parameter. Only ILIKE's own wildcards need escaping.
        var (query, _) = PlayerQueryParser.Parse(name, null);

        Assert.Equal(expected, query!.NamePattern);
    }
}
