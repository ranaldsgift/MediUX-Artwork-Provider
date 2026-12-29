using Jellyfin.Plugin.Mediux.Selection;

namespace Jellyfin.Plugin.Mediux.Tests;

public class CollectionMatcherTests
{
    private static readonly string[] Titles =
    [
        "Star Wars Collection",
        "Star Wars: The Ewok Adventures Collection",
        "LEGO Star Wars Collection",
        "Star Trek: The Original Series Collection",
        "Star Trek: The Next Generation Collection",
        "Star Trek: Alternate Reality Collection",
        "The Lord of the Rings Collection",
        "The Lord of the Rings (Animated) Collection",
        "The Avengers Collection",
        "Ultimate Avengers Collection"
    ];

    [Theory]
    [InlineData("Star Wars", "Star Wars Collection")]
    [InlineData("star wars collection", "Star Wars Collection")]
    [InlineData("Lord of the Rings", "The Lord of the Rings Collection")]
    [InlineData("The Lord of the Rings Trilogy", "The Lord of the Rings Collection")]
    [InlineData("Avengers", "The Avengers Collection")]
    [InlineData("Star Trek - Alternate Reality", "Star Trek: Alternate Reality Collection")]
    public void Same_Name_Matches_Only_That_Collection(string name, string expected)
        => Assert.Equal([expected], CollectionMatcher.Match(name, Titles, static t => t));

    [Fact]
    public void Franchise_Name_Matches_All_Parts()
        => Assert.Equal(Titles[3..6], CollectionMatcher.Match("Star Trek", Titles, static t => t));

    [Theory]
    [InlineData("Star")]
    [InlineData("LEGO")]
    [InlineData("My Favourites")]
    [InlineData("")]
    [InlineData(null)]
    public void Unrelated_Names_Match_Nothing(string? name)
        => Assert.Empty(CollectionMatcher.Match(name, Titles, static t => t));
}
