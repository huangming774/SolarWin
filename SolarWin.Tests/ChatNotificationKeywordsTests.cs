using SolarWin.Helpers;

namespace SolarWin.Tests;

public sealed class ChatNotificationKeywordsTests
{
    [Fact]
    public void NullOrBlankRawProducesEmptyList()
    {
        Assert.Empty(ChatNotificationKeywords.Parse(null));
        Assert.Empty(ChatNotificationKeywords.Parse(string.Empty));
        Assert.Empty(ChatNotificationKeywords.Parse("   \r\n \n"));
    }

    [Fact]
    public void LinesAreTrimmedAndBlankLinesDropped()
    {
        var keywords = ChatNotificationKeywords.Parse("  紧急 \r\n\r\n 部署\n");

        Assert.Equal(new[] { "紧急", "部署" }, keywords);
    }

    [Fact]
    public void DuplicatesAreDroppedIgnoringCaseKeepingFirst()
    {
        var keywords = ChatNotificationKeywords.Parse("Deploy\ndeploy\nDEPLOY\n发布");

        Assert.Equal(new[] { "Deploy", "发布" }, keywords);
    }

    [Fact]
    public void OverlongLinesAreDroppedNotTruncated()
    {
        var tooLong = new string('a', ChatNotificationKeywords.MaxKeywordLength + 1);

        var keywords = ChatNotificationKeywords.Parse($"{tooLong}\nok");

        Assert.Equal(new[] { "ok" }, keywords);
    }

    [Fact]
    public void ExactlyMaxLengthLineIsKept()
    {
        var exact = new string('b', ChatNotificationKeywords.MaxKeywordLength);

        var keywords = ChatNotificationKeywords.Parse(exact);

        Assert.Equal(new[] { exact }, keywords);
    }

    [Fact]
    public void ListIsCappedAtMaxKeywords()
    {
        var raw = string.Join('\n', Enumerable.Range(0, ChatNotificationKeywords.MaxKeywords + 10).Select(i => $"k{i}"));

        var keywords = ChatNotificationKeywords.Parse(raw);

        Assert.Equal(ChatNotificationKeywords.MaxKeywords, keywords.Count);
        Assert.Equal("k0", keywords[0]);
        Assert.Equal($"k{ChatNotificationKeywords.MaxKeywords - 1}", keywords[^1]);
    }

    [Fact]
    public void MatchIsCaseInsensitiveSubstringAndReturnsStoredKeyword()
    {
        var keywords = ChatNotificationKeywords.Parse("Deploy\n发布");

        Assert.Equal("Deploy", ChatNotificationKeywords.Match(keywords, "please deploy now"));
        Assert.Equal("发布", ChatNotificationKeywords.Match(keywords, "今晚发布版本"));
    }

    [Fact]
    public void MatchReturnsFirstKeywordInListOrder()
    {
        var keywords = ChatNotificationKeywords.Parse("b\na");

        Assert.Equal("b", ChatNotificationKeywords.Match(keywords, "ab"));
    }

    [Fact]
    public void MatchReturnsNullForEmptyInputs()
    {
        Assert.Null(ChatNotificationKeywords.Match([], "任意文本"));
        Assert.Null(ChatNotificationKeywords.Match(ChatNotificationKeywords.Parse("部署"), null));
        Assert.Null(ChatNotificationKeywords.Match(ChatNotificationKeywords.Parse("部署"), "   "));
    }
}
