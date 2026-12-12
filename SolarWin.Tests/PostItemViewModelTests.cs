using SolarWin.ViewModels;

namespace SolarWin.Tests;

/// <summary>
/// Pure-logic checks for post item handle validation.
/// Full PostItemViewModel construction needs WinUI / CommunityToolkit and is not linked here.
/// </summary>
public class PostItemViewModelHandleTests
{
    [Theory]
    [InlineData("alice", true)]
    [InlineData("alice_01", true)]
    [InlineData("user.name", true)]
    [InlineData("清沫", false)]
    [InlineData("a b", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void LooksLikeAccountHandle_ValidatesSlug(string? value, bool expected)
        => Assert.Equal(expected, PostItemHandleRules.LooksLikeAccountHandle(value));

    [Theory]
    [InlineData(-1, "0")]
    [InlineData(0, "0")]
    [InlineData(42, "42")]
    [InlineData(999, "999")]
    [InlineData(1000, "1k")]
    [InlineData(1250, "1.3k")]
    [InlineData(10000, "1w")]
    [InlineData(15400, "1.5w")]
    public void FormatCount_FormatsCompactCounts(int count, string expected)
        => Assert.Equal(expected, PostPresentationRules.FormatCount(count));

    [Theory]
    [InlineData("  hello  ", "desc", "hello")]
    [InlineData(" ", "fallback", "fallback")]
    [InlineData("   ", "  ", "")]
    [InlineData(null, null, "")]
    public void NormalizeContent_CollapsesWhitespaceOnlyFallbacks(string? content, string? description, string expected)
        => Assert.Equal(expected, PostPresentationRules.NormalizeContent(content, description));

    [Fact]
    public void BuildPreviewTiles_CapsAtFourAndMarksOverflow()
    {
        var thumbs = new[] { "t1", "t2", "t3", "t4", "t5", "t6" };
        var fulls = new[] { "f1", "f2", "f3", "f4", "f5", "f6" };

        var tiles = PostPresentationRules.BuildPreviewTiles(thumbs, fulls);

        Assert.Equal(4, tiles.Count);
        Assert.Equal("f1", tiles[0].FullUrl);
        Assert.False(tiles[2].HasOverflow);
        Assert.True(tiles[3].HasOverflow);
        Assert.Equal(2, tiles[3].OverflowCount);
        Assert.Equal("+2", tiles[3].OverflowLabel);
        Assert.Equal(6, tiles[3].TotalCount);
    }

    [Fact]
    public void BuildPreviewTiles_FallsBackToThumbnailWhenFullUrlMissing()
    {
        var tiles = PostPresentationRules.BuildPreviewTiles(["t1", "t2"], ["f1"]);

        Assert.Equal(2, tiles.Count);
        Assert.Equal("f1", tiles[0].FullUrl);
        Assert.Equal("t2", tiles[1].FullUrl);
        Assert.False(tiles[1].HasOverflow);
    }

    [Theory]
    [InlineData(0, null, true)]
    [InlineData(0, "", true)]
    [InlineData(0, "winui", false)]
    [InlineData(1, null, false)]
    [InlineData(2, null, false)]
    public void ShouldFallbackToPublicWhenEmpty_OnlyAppliesToUnfilteredTimeline(
        int feedModeIndex,
        string? activeSearchQuery,
        bool expected)
        => Assert.Equal(expected, PostPresentationRules.ShouldFallbackToPublicWhenEmpty(feedModeIndex, activeSearchQuery));
}
