using System.Text;
using SolarWin.Helpers;

namespace SolarWin.Services;

/// <summary>
/// WinUI-free post translator backed by <see cref="IAiChatService"/> with a bounded LRU cache
/// so switching between feed cards and post detail views reuses completed translations instantly.
/// </summary>
public sealed class PostTranslationService : IPostTranslationService
{
    public const int DefaultCacheCapacity = 256;
    private const long ProgressThrottleMs = 50;

    private readonly IAiChatService _chat;
    private readonly Func<PostTranslationConfig> _configProvider;
    private readonly int _capacity;
    private readonly object _cacheGate = new();
    private readonly Dictionary<CacheKey, LinkedListNode<CacheEntry>> _cacheMap = [];
    private readonly LinkedList<CacheEntry> _cacheOrder = new();

    public PostTranslationService(
        IAiChatService chat,
        Func<PostTranslationConfig> configProvider,
        int cacheCapacity = DefaultCacheCapacity)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(configProvider);
        _chat = chat;
        _configProvider = configProvider;
        _capacity = Math.Max(1, cacheCapacity);
    }

    public bool IsConfigured => _configProvider().IsConfigured;

    public bool TryGetCached(string sourceText, out PostTranslationResult cached)
    {
        cached = default!;
        if (string.IsNullOrWhiteSpace(sourceText))
        {
            return false;
        }

        var config = _configProvider();
        if (!config.IsConfigured)
        {
            return false;
        }

        return TryGetCachedCore(config, sourceText.Trim(), out cached);
    }

    public async Task<PostTranslationResult> TranslateAsync(
        string sourceText,
        Action<string>? onProgress = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceText))
        {
            return PostTranslationResult.Fail("没有可翻译的内容");
        }

        var config = _configProvider();
        if (!config.IsConfigured)
        {
            return PostTranslationResult.Fail("请先在 AI 页面配置 API URL、Key 与模型名称");
        }

        var trimmedSource = sourceText.Trim();
        if (!forceRefresh && TryGetCachedCore(config, trimmedSource, out var cached))
        {
            if (!string.IsNullOrEmpty(cached.Text))
            {
                onProgress?.Invoke(cached.Text);
            }

            return cached;
        }

        var model = config.ModelName.Trim();
        var request = new AiChatRequest
        {
            ApiUrl = config.ApiUrl.Trim(),
            ApiKey = config.ApiKey,
            Model = model,
            Messages = PostTranslationRules.BuildTranslationMessages(trimmedSource),
            Tools = null,
            ReasoningEffort = null,
            Use1MContext = false,
            Stream = true,
        };

        var bufGate = new object();
        var contentBuf = new StringBuilder();
        var lastProgressTick = 0L;

        var result = await _chat.StreamCompleteAsync(
            request,
            delta =>
            {
                if (string.IsNullOrEmpty(delta.Content))
                {
                    return Task.CompletedTask;
                }

                string? snapshot = null;
                lock (bufGate)
                {
                    contentBuf.Append(delta.Content);
                    if (onProgress is not null)
                    {
                        var now = Environment.TickCount64;
                        if (lastProgressTick == 0 || now - lastProgressTick >= ProgressThrottleMs)
                        {
                            lastProgressTick = now;
                            snapshot = contentBuf.ToString().TrimStart();
                        }
                    }
                }

                if (!string.IsNullOrEmpty(snapshot))
                {
                    onProgress?.Invoke(snapshot);
                }

                return Task.CompletedTask;
            },
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        if (!result.Ok)
        {
            return PostTranslationResult.Fail(result.Error ?? "翻译请求失败", model);
        }

        string rawText;
        lock (bufGate)
        {
            rawText = contentBuf.Length > 0
                ? contentBuf.ToString()
                : (result.Content ?? string.Empty);
        }

        var finalText = rawText.Trim();
        if (finalText.Length == 0 || string.Equals(finalText, "(无文本回复)", StringComparison.Ordinal))
        {
            return PostTranslationResult.Fail("模型未返回有效译文", model);
        }

        var completed = PostTranslationResult.Success(finalText, model);
        StoreCached(config, trimmedSource, completed);
        return completed;
    }

    private bool TryGetCachedCore(
        PostTranslationConfig config,
        string normalizedSource,
        out PostTranslationResult result)
    {
        var key = new CacheKey(
            config.ApiUrl.Trim().ToLowerInvariant(),
            config.ModelName.Trim(),
            normalizedSource);

        lock (_cacheGate)
        {
            if (_cacheMap.TryGetValue(key, out var node))
            {
                _cacheOrder.Remove(node);
                _cacheOrder.AddFirst(node);
                result = node.Value.Result;
                return true;
            }
        }

        result = default!;
        return false;
    }

    private void StoreCached(
        PostTranslationConfig config,
        string normalizedSource,
        PostTranslationResult result)
    {
        var key = new CacheKey(
            config.ApiUrl.Trim().ToLowerInvariant(),
            config.ModelName.Trim(),
            normalizedSource);

        lock (_cacheGate)
        {
            if (_cacheMap.TryGetValue(key, out var existing))
            {
                existing.Value = new CacheEntry(key, result);
                _cacheOrder.Remove(existing);
                _cacheOrder.AddFirst(existing);
                return;
            }

            while (_cacheMap.Count >= _capacity && _cacheOrder.Last is { } lru)
            {
                _cacheOrder.RemoveLast();
                _cacheMap.Remove(lru.Value.Key);
            }

            var added = _cacheOrder.AddFirst(new CacheEntry(key, result));
            _cacheMap[key] = added;
        }
    }

    private readonly record struct CacheKey(string ApiUrl, string Model, string SourceText);

    private readonly record struct CacheEntry(CacheKey Key, PostTranslationResult Result);
}
