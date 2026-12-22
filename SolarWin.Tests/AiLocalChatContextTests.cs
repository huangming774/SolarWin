using System.Text.Json;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Tests;

public sealed class LocalChatContextBuilderTests
{
    private static AiContextMessage Msg(
        string? content,
        string? sender = "张三",
        int minute = 0,
        bool encrypted = false)
        => new(new DateTimeOffset(2026, 12, 21, 10, minute, 0, TimeSpan.FromHours(8)), sender, content, encrypted);

    [Fact]
    public void EmptyInputProducesEmptyBlock()
    {
        var block = LocalChatContextBuilder.Build([]);

        Assert.Same(AiContextBlock.Empty, block);
    }

    [Fact]
    public void LinesAreChronologicalAndCarryTimeSenderAndContent()
    {
        var first = Msg("第一条", minute: 1);
        var block = LocalChatContextBuilder.Build([Msg("第二条", minute: 5), first]);

        Assert.Equal(2, block.IncludedCount);
        Assert.Equal(0, block.SkippedCount);
        Assert.False(block.Truncated);
        var lines = block.Text.Split(Environment.NewLine);
        Assert.Equal(2, lines.Length);
        Assert.Contains("第一条", lines[0]);
        Assert.Contains("第二条", lines[1]);
        Assert.Contains("张三", lines[0]);
        Assert.Contains(first.SentAt!.Value.ToLocalTime().ToString("HH:mm"), lines[0]);
    }

    [Fact]
    public void MessagesWithoutTextAreSkippedAndCounted()
    {
        var block = LocalChatContextBuilder.Build([Msg(null), Msg("   "), Msg("有内容")]);

        Assert.Equal(1, block.IncludedCount);
        Assert.Equal(2, block.SkippedCount);
        Assert.Single(block.Text.Split(Environment.NewLine));
    }

    [Fact]
    public void UndecryptedEncryptedMessagesNeverLeakCiphertext()
    {
        var block = LocalChatContextBuilder.Build([Msg(null, encrypted: true), Msg("明文", encrypted: true)]);

        Assert.Equal(1, block.IncludedCount);
        Assert.Equal(1, block.SkippedCount);
        Assert.Contains("明文", block.Text);
    }

    [Fact]
    public void MissingSenderFallsBackToMemberLabel()
    {
        var block = LocalChatContextBuilder.Build([Msg("你好", sender: null)]);

        Assert.Contains("成员", block.Text);
    }

    [Fact]
    public void OverlongMessageIsCapped()
    {
        var block = LocalChatContextBuilder.Build([Msg(new string('字', LocalChatContextBuilder.MaxMessageChars * 3))]);

        Assert.Equal(1, block.IncludedCount);
        Assert.Contains("…", block.Text);
        Assert.True(block.Text.Length < LocalChatContextBuilder.MaxMessageChars * 2);
    }

    [Fact]
    public void BudgetKeepsNewestMessagesAndReportsTruncation()
    {
        var messages = Enumerable.Range(0, 40)
            .Select(i => Msg($"消息{i:00}" + new string('补', 60), minute: i))
            .ToList();

        var block = LocalChatContextBuilder.Build(messages, maxChars: 600);

        Assert.True(block.Truncated);
        Assert.True(block.IncludedCount > 0);
        Assert.True(block.IncludedCount < 40);
        Assert.Contains("消息39", block.Text);
        Assert.DoesNotContain("消息00", block.Text);
        Assert.True(block.Text.Length <= 600);
    }

    [Fact]
    public void NonPositiveBudgetProducesEmptyBlock()
    {
        var block = LocalChatContextBuilder.Build([Msg("你好")], maxChars: 0);

        Assert.Same(AiContextBlock.Empty, block);
    }
}

public sealed class AiLocalChatPolicyTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void LocalChatIsExposedOnlyWhenEnabledAndSignedIn(bool enabled, bool authenticated, bool expected)
    {
        Assert.Equal(expected, AiLocalChatPolicy.CanExposeLocalChat(enabled, authenticated));
    }

    [Fact]
    public void StatusTextExplainsEveryState()
    {
        Assert.Contains("已关闭", AiLocalChatPolicy.DescribeStatus(false, true));
        Assert.Contains("未登录", AiLocalChatPolicy.DescribeStatus(true, false));
        Assert.Contains("已开启", AiLocalChatPolicy.DescribeStatus(true, true));
    }
}

public sealed class AiRoomResolverTests
{
    private static readonly AiRoomRef Work = new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "工作群");
    private static readonly AiRoomRef Family = new(Guid.Parse("22222222-2222-2222-2222-222222222222"), "家人");
    private static readonly AiRoomRef[] Rooms = [Work, Family];

    [Fact]
    public void ResolvesById()
    {
        Assert.True(AiRoomResolver.TryResolve("11111111-1111-1111-1111-111111111111", Rooms, out var roomId, out var error));
        Assert.Equal(Work.RoomId, roomId);
        Assert.Null(error);
    }

    [Fact]
    public void ResolvesByNameIgnoringCase()
    {
        Assert.True(AiRoomResolver.TryResolve("工作群", Rooms, out var roomId, out _));
        Assert.Equal(Work.RoomId, roomId);
    }

    [Fact]
    public void UnknownReferenceReportsError()
    {
        Assert.False(AiRoomResolver.TryResolve("不存在的会话", Rooms, out _, out var error));
        Assert.NotNull(error);
        Assert.Contains("工作群", error);
    }

    [Fact]
    public void UnknownIdIsRejectedInsteadOfQueryed()
    {
        Assert.False(AiRoomResolver.TryResolve(Guid.NewGuid().ToString(), Rooms, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void AmbiguousNameListsCandidates()
    {
        var rooms = new[] { new AiRoomRef(Guid.NewGuid(), "项目"), new AiRoomRef(Guid.NewGuid(), "项目") };

        Assert.False(AiRoomResolver.TryResolve("项目", rooms, out _, out var error));
        Assert.NotNull(error);
        Assert.Contains("项目", error);
    }

    [Fact]
    public void EmptyReferenceIsRejected()
    {
        Assert.False(AiRoomResolver.TryResolve("  ", Rooms, out _, out var error));
        Assert.NotNull(error);
    }
}

public sealed class AiToolArgumentsTests
{
    [Fact]
    public void EmptyArgumentsBecomeEmptyObject()
    {
        Assert.True(AiToolArguments.TryParseObject("   ", out var root));
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.Null(AiToolArguments.GetString(root, "query"));
    }

    [Fact]
    public void MalformedArgumentsAreRejected()
    {
        Assert.False(AiToolArguments.TryParseObject("{not json", out _));
        Assert.False(AiToolArguments.TryParseObject("[1,2]", out _));
    }

    [Fact]
    public void NumbersAreClampedToRange()
    {
        Assert.True(AiToolArguments.TryParseObject("""{"count": 5000}""", out var root));

        Assert.Equal(100, AiToolArguments.GetInt(root, "count", fallback: 20, min: 1, max: 100));
    }

    [Fact]
    public void MissingOrInvalidNumbersUseFallback()
    {
        Assert.True(AiToolArguments.TryParseObject("""{"count": "abc"}""", out var root));

        Assert.Equal(20, AiToolArguments.GetInt(root, "count", fallback: 20, min: 1, max: 100));
        Assert.Equal(20, AiToolArguments.GetInt(root, "missing", fallback: 20, min: 1, max: 100));
    }

    [Fact]
    public void CatalogDefinesTheThreeReadOnlyToolsWithSchemas()
    {
        var names = AiLocalChatToolCatalog.All.Select(tool => tool.Name).ToList();

        Assert.Equal(
            [AiLocalChatToolCatalog.ListConversations, AiLocalChatToolCatalog.GetRecentMessages, AiLocalChatToolCatalog.SearchMessages],
            names);

        foreach (var tool in AiLocalChatToolCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
            using var schema = JsonDocument.Parse(tool.ParametersJsonSchema);
            Assert.Equal(JsonValueKind.Object, schema.RootElement.ValueKind);
            Assert.Equal("object", schema.RootElement.GetProperty("type").GetString());
        }
    }
}

public sealed class AiContextMessageFactoryTests
{
    private static readonly Guid SelfId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTimeOffset SentAt = new(2026, 12, 21, 10, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void OwnMessagesAreLabelledAsMe()
    {
        var message = new SnChatMessage
        {
            CreatedAt = SentAt,
            Content = "我发的",
            Sender = new SnChatMember { AccountId = SelfId, Nick = "我的昵称" },
        };

        var context = AiContextMessageFactory.FromMessage(message, SelfId);

        Assert.Equal("我", context.Sender);
        Assert.Equal("我发的", context.Content);
        Assert.Equal(SentAt, context.SentAt);
    }

    [Fact]
    public void SenderNameFallsBackThroughNickUsernameAndAccount()
    {
        Assert.Equal(
            "张三",
            AiContextMessageFactory.FromMessage(
                new SnChatMessage { Sender = new SnChatMember { Nick = "张三", Username = "zhangsan" } },
                null).Sender);
        Assert.Equal(
            "zhangsan",
            AiContextMessageFactory.FromMessage(
                new SnChatMessage { Sender = new SnChatMember { Username = "zhangsan" } },
                null).Sender);
        Assert.Null(AiContextMessageFactory.FromMessage(new SnChatMessage(), null).Sender);
    }

    [Fact]
    public void UndecryptedMessagesCarryNoContent()
    {
        var message = new SnChatMessage
        {
            Content = null,
            IsEncrypted = true,
            Ciphertext = [1, 2, 3],
        };

        var context = AiContextMessageFactory.FromMessage(message, null);

        Assert.True(context.IsEncrypted);
        Assert.Null(context.Content);
    }
}
