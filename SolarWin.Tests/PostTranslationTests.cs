using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class PostTranslationTests
{
    [Theory]
    [InlineData("https://api.openai.com/v1", "sk-test", "gpt-4o-mini", true)]
    [InlineData("", "sk-test", "gpt-4o-mini", false)]
    [InlineData("   ", "sk-test", "gpt-4o-mini", false)]
    [InlineData("https://api.openai.com/v1", "", "gpt-4o-mini", false)]
    [InlineData("https://api.openai.com/v1", "sk-test", "", false)]
    [InlineData(null, "sk-test", "gpt-4o-mini", false)]
    public void IsAiConfigured_RequiresUrlKeyAndModel(
        string? url,
        string? key,
        string? model,
        bool expected)
        => Assert.Equal(expected, PostTranslationRules.IsAiConfigured(url, key, model));

    [Theory]
    [InlineData("Just shipped SolarWin 2.1 on Windows 11! Everything feels snappy.", null, true)]
    [InlineData("Good morning everyone!", null, true)]
    [InlineData("Congratulations!", null, true)]
    [InlineData("Don't forget to check out our release notes.", null, true)]
    [InlineData("Win", "en-US", true)]
    [InlineData("ok", null, false)]
    [InlineData("lol", null, false)]
    [InlineData("666", null, false)]
    [InlineData("今天发布了新版本，欢迎大家体验！", null, false)]
    [InlineData("今天把 WinUI 3 的 ListView 滚动性能优化了一下", null, false)]
    [InlineData("这个 API 的 response header 有点问题", null, false)]
    [InlineData("分享一个仓库 https://github.com/microsoft/microsoft-ui-xaml/issues/1234", null, false)]
    [InlineData("https://example.com/some/very/long/english/article/path", null, false)]
    [InlineData("@alice_dev @bob_smith #WinUI3 #DotNet10", null, false)]
    [InlineData(":solar+party_parrot: :demo+smile:", null, false)]
    [InlineData("发现一个必现问题：\n```csharp\npublic static void Main(string[] args)\n{\n    Console.WriteLine(\"Hello World from SolarWin!\");\n}\n```", null, false)]
    [InlineData("修好了 `NullReferenceException` 和 `ArgumentOutOfRangeException` 的问题", null, false)]
    [InlineData("Found a startup bug:\n```csharp\nConsole.WriteLine(\"Crash\");\n```", null, true)]
    [InlineData("Just shipped SolarWin v2.1 today (附截图)! Memory usage is down 40% across all feeds.", null, true)]
    [InlineData("今日はいい天気ですね", null, false)]
    [InlineData("오늘 날씨가 정말 좋네요", null, false)]
    [InlineData("Сегодня отличная погода для прогулки", null, false)]
    public void IsLikelyEnglishText_ClassifiesPostsAccurately(
        string text,
        string? languageHint,
        bool expected)
        => Assert.Equal(expected, PostTranslationRules.IsLikelyEnglishText(text.AsSpan(), languageHint));

    [Fact]
    public void PrepareSingle_MarksEnglishAndQuotedEnglishPostsTranslatable()
    {
        var englishPost = new SnPost
        {
            Id = Guid.NewGuid(),
            Title = "Release Notes",
            Content = "We reduced memory footprint across all feed windows.",
        };
        var preparedEn = PostPrepPipeline.PrepareSingle(englishPost);
        Assert.True(preparedEn.IsTranslatableEnglish);
        Assert.Contains("Release Notes", preparedEn.TranslationSourceText);
        Assert.Contains("We reduced memory footprint", preparedEn.TranslationSourceText);

        var chinesePost = new SnPost
        {
            Id = Guid.NewGuid(),
            Content = "今天更新了客户端，欢迎反馈问题",
        };
        var preparedZh = PostPrepPipeline.PrepareSingle(chinesePost);
        Assert.False(preparedZh.IsTranslatableEnglish);
        Assert.Equal(string.Empty, preparedZh.TranslationSourceText);

        var quotedEnglishPost = new SnPost
        {
            Id = Guid.NewGuid(),
            Content = "看看这篇公告",
            ForwardedPost = new SnPost
            {
                Id = Guid.NewGuid(),
                Content = "Our new open-source desktop client is now live for everyone to try!",
                Publisher = new SnPublisher { Name = "dyson", Nick = "Dyson Team" },
            },
        };
        var preparedQuoted = PostPrepPipeline.PrepareSingle(quotedEnglishPost);
        Assert.True(preparedQuoted.IsTranslatableEnglish);
        Assert.Contains("转发自 Dyson Team", preparedQuoted.TranslationSourceText);
        Assert.Contains("Our new open-source desktop client", preparedQuoted.TranslationSourceText);
    }

    [Fact]
    public async Task PostTranslationService_FailsFastWhenAiNotConfigured()
    {
        var fakeChat = new FakeAiChatService();
        var service = new PostTranslationService(
            fakeChat,
            () => new PostTranslationConfig("", "", ""));

        Assert.False(service.IsConfigured);
        var result = await service.TranslateAsync("Hello world from SolarWin!");

        Assert.False(result.Ok);
        Assert.Equal(0, fakeChat.CallCount);
    }

    [Fact]
    public async Task PostTranslationService_StreamsCachesAndHonorsForceRefreshAndEviction()
    {
        var fakeChat = new FakeAiChatService
        {
            Handler = (req, onDelta) =>
            {
                var userTurn = req.Messages.Last().Content;
                return StreamChunksAsync($"译({req.Model}):{userTurn}", onDelta);
            },
        };

        var config = new PostTranslationConfig("https://api.example.com/v1", "sk-123", "gpt-test");
        var service = new PostTranslationService(fakeChat, () => config, cacheCapacity: 2);

        var progressUpdates = new List<string>();
        var first = await service.TranslateAsync(
            "Hello world!",
            p => progressUpdates.Add(p));

        Assert.True(first.Ok);
        Assert.Equal("译(gpt-test):Hello world!", first.Text);
        Assert.Equal("gpt-test", first.ModelName);
        Assert.Equal(1, fakeChat.CallCount);
        Assert.NotEmpty(progressUpdates);

        // Cached hit does not invoke underlying chat service again.
        Assert.True(service.TryGetCached("Hello world!", out var cached));
        Assert.Equal("译(gpt-test):Hello world!", cached.Text);

        var second = await service.TranslateAsync("Hello world!");
        Assert.True(second.Ok);
        Assert.Equal("译(gpt-test):Hello world!", second.Text);
        Assert.Equal(1, fakeChat.CallCount);

        // Force refresh bypasses cache.
        var refreshed = await service.TranslateAsync("Hello world!", forceRefresh: true);
        Assert.True(refreshed.Ok);
        Assert.Equal(2, fakeChat.CallCount);

        // Changing model name uses a distinct cache key.
        config = config with { ModelName = "gpt-next" };
        var differentModel = await service.TranslateAsync("Hello world!");
        Assert.True(differentModel.Ok);
        Assert.Equal("译(gpt-next):Hello world!", differentModel.Text);
        Assert.Equal(3, fakeChat.CallCount);

        // Capacity=2 LRU eviction: adding a 3rd distinct entry evicts the oldest ("gpt-test").
        _ = await service.TranslateAsync("Another English post to translate.");
        Assert.Equal(4, fakeChat.CallCount);

        config = config with { ModelName = "gpt-test" };
        Assert.False(service.TryGetCached("Hello world!", out _));
    }

    private static async Task<AiChatResult> StreamChunksAsync(
        string fullText,
        Func<AiChatDelta, Task> onDelta)
    {
        var mid = fullText.Length / 2;
        await onDelta(new AiChatDelta { Content = "  " + fullText[..mid] });
        await onDelta(new AiChatDelta { Content = fullText[mid..] + "\n" });
        return new AiChatResult { Ok = true, Content = string.Empty, UsedStreaming = true };
    }

    private sealed class FakeAiChatService : IAiChatService
    {
        public int CallCount { get; private set; }

        public Func<AiChatRequest, Func<AiChatDelta, Task>, Task<AiChatResult>>? Handler { get; set; }

        public Task<AiChatResult> StreamCompleteAsync(
            AiChatRequest request,
            Func<AiChatDelta, Task> onDelta,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (Handler is not null)
            {
                return Handler(request, onDelta);
            }

            return Task.FromResult(AiChatResult.Success("默认译文"));
        }

        public Task<AiChatResult> CompleteAsync(
            AiChatRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(AiChatResult.Success("默认译文"));
        }
    }
}
