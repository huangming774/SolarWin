using System.Collections.Concurrent;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Services;

/// <summary>Resolved DysonFS file reference and display label for a <c>:prefix+slug:</c> sticker.</summary>
public readonly record struct ResolvedStickerInfo(string FileId, string Title);

/// <summary>
/// Resolves <c>:prefix+slug:</c> sticker placeholders across Posts, Replies, Forwarded posts, and Chat,
/// backed by a shared process-wide cache.
/// </summary>
public interface IStickerResolverService
{
    bool TryGetCached(string? placeholder, out ResolvedStickerInfo info);

    void Remember(string? placeholder, string? fileId, string? title = null);

    void RememberPack(StickerPack? pack, IEnumerable<SnSticker>? stickers);

    Task<IReadOnlyDictionary<string, ResolvedStickerInfo>> ResolveAsync(
        IEnumerable<string> placeholders,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Process-wide thread-safe cache for <c>prefix+slug</c> → DysonFS file id mappings.
/// Accessible synchronously during ViewModel construction so already-known stickers bind on frame zero
/// with zero async delay or layout churn.
/// </summary>
public static class StickerLookupCache
{
    private const int MaxEntries = 2048;
    private const long NegativeCacheTtlMs = 45_000;

    private static readonly ConcurrentDictionary<string, ResolvedStickerInfo> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, long> NegativeUntilTick =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool TryGet(string? placeholder, out ResolvedStickerInfo info)
    {
        var key = MessageTextScanner.NormalizeStickerIdentifier(placeholder);
        if (key.Length == 0)
        {
            info = default;
            return false;
        }

        return Cache.TryGetValue(key, out info) && !string.IsNullOrWhiteSpace(info.FileId);
    }

    public static bool IsRecentlyMissing(string? placeholder, long nowTick)
    {
        var key = MessageTextScanner.NormalizeStickerIdentifier(placeholder);
        if (key.Length == 0 || !NegativeUntilTick.TryGetValue(key, out var expiresAt))
        {
            return false;
        }

        if (nowTick < expiresAt)
        {
            return true;
        }

        NegativeUntilTick.TryRemove(key, out _);
        return false;
    }

    public static void MarkMissing(string? placeholder, long nowTick)
    {
        var key = MessageTextScanner.NormalizeStickerIdentifier(placeholder);
        if (key.Length == 0 || Cache.ContainsKey(key))
        {
            return;
        }

        if (NegativeUntilTick.Count > MaxEntries)
        {
            NegativeUntilTick.Clear();
        }

        NegativeUntilTick[key] = nowTick + NegativeCacheTtlMs;
    }

    public static void Remember(string? placeholder, string? fileId, string? title = null)
    {
        var key = MessageTextScanner.NormalizeStickerIdentifier(placeholder);
        if (key.Length == 0 || !key.Contains('+') || string.IsNullOrWhiteSpace(fileId))
        {
            return;
        }

        var trimmedFileId = fileId.Trim();
        var effectiveTitle = !string.IsNullOrWhiteSpace(title)
            ? title.Trim()
            : ExtractDefaultTitle(key);

        if (Cache.TryGetValue(key, out var existing)
            && string.Equals(existing.FileId, trimmedFileId, StringComparison.Ordinal)
            && (string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(existing.Title)))
        {
            return;
        }

        TrimIfNeeded();
        Cache[key] = new ResolvedStickerInfo(trimmedFileId, effectiveTitle);
        NegativeUntilTick.TryRemove(key, out _);
    }

    public static void RememberSticker(string? placeholder, SnSticker? sticker, string? fallbackPrefix = null)
    {
        if (sticker is null)
        {
            return;
        }

        var fileId = CloudFileUrlHelper.ResolveFileId(sticker.Image)
            ?? CloudFileUrlHelper.Resolve(sticker.Image);
        if (string.IsNullOrWhiteSpace(fileId))
        {
            return;
        }

        var title = sticker.DisplayName;
        if (!string.IsNullOrWhiteSpace(placeholder))
        {
            Remember(placeholder, fileId, title);
        }

        if (!string.IsNullOrWhiteSpace(fallbackPrefix) && !string.IsNullOrWhiteSpace(sticker.Slug))
        {
            Remember($"{fallbackPrefix.Trim()}+{sticker.Slug.Trim()}", fileId, title);
        }
    }

    public static void RememberPack(StickerPack? pack, IEnumerable<SnSticker>? stickers)
    {
        var prefix = pack?.Prefix?.Trim();
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return;
        }

        var source = stickers ?? pack?.Stickers;
        if (source is null)
        {
            return;
        }

        foreach (var sticker in source)
        {
            if (sticker is null || string.IsNullOrWhiteSpace(sticker.Slug))
            {
                continue;
            }

            RememberSticker($"{prefix}+{sticker.Slug}", sticker, prefix);
        }
    }

    public static string ExtractDefaultTitle(string? placeholder)
    {
        var key = MessageTextScanner.NormalizeStickerIdentifier(placeholder);
        var plus = key.IndexOf('+');
        return plus >= 0 && plus < key.Length - 1 ? key[(plus + 1)..] : (key.Length > 0 ? key : "贴纸");
    }

    internal static void ClearForTests()
    {
        Cache.Clear();
        NegativeUntilTick.Clear();
    }

    private static void TrimIfNeeded()
    {
        if (Cache.Count <= MaxEntries)
        {
            return;
        }

        var toRemove = Cache.Count - (MaxEntries / 2);
        foreach (var key in Cache.Keys)
        {
            if (toRemove-- <= 0)
            {
                break;
            }

            Cache.TryRemove(key, out _);
        }
    }
}

public sealed class StickerResolverService : IStickerResolverService
{
    private static readonly IReadOnlyDictionary<string, ResolvedStickerInfo> EmptyResult =
        new Dictionary<string, ResolvedStickerInfo>(StringComparer.OrdinalIgnoreCase);

    private readonly ISolarApiClient _api;
    private readonly ConcurrentDictionary<string, Task<ResolvedStickerInfo?>> _inFlight =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _inFlightGate = new();

    public StickerResolverService(ISolarApiClient api)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
    }

    public bool TryGetCached(string? placeholder, out ResolvedStickerInfo info)
        => StickerLookupCache.TryGet(placeholder, out info);

    public void Remember(string? placeholder, string? fileId, string? title = null)
        => StickerLookupCache.Remember(placeholder, fileId, title);

    public void RememberPack(StickerPack? pack, IEnumerable<SnSticker>? stickers)
        => StickerLookupCache.RememberPack(pack, stickers);

    public async Task<IReadOnlyDictionary<string, ResolvedStickerInfo>> ResolveAsync(
        IEnumerable<string> placeholders,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(placeholders);
        cancellationToken.ThrowIfCancellationRequested();

        var results = new Dictionary<string, ResolvedStickerInfo>(StringComparer.OrdinalIgnoreCase);
        List<string>? needNetwork = null;
        List<(string Key, Task<ResolvedStickerInfo?> Task)>? waitTasks = null;
        Dictionary<string, TaskCompletionSource<ResolvedStickerInfo?>>? ownedBatch = null;

        var nowTick = Environment.TickCount64;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in placeholders)
        {
            var key = MessageTextScanner.NormalizeStickerIdentifier(raw);
            if (key.Length == 0 || !key.Contains('+') || !seen.Add(key))
            {
                continue;
            }

            if (StickerLookupCache.TryGet(key, out var cached))
            {
                results[key] = cached;
                continue;
            }

            if (StickerLookupCache.IsRecentlyMissing(key, nowTick))
            {
                continue;
            }

            lock (_inFlightGate)
            {
                if (StickerLookupCache.TryGet(key, out cached))
                {
                    results[key] = cached;
                    continue;
                }

                if (_inFlight.TryGetValue(key, out var existingTask))
                {
                    waitTasks ??= [];
                    waitTasks.Add((key, existingTask));
                    continue;
                }

                var tcs = new TaskCompletionSource<ResolvedStickerInfo?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _inFlight[key] = tcs.Task;
                ownedBatch ??= new Dictionary<string, TaskCompletionSource<ResolvedStickerInfo?>>(
                    StringComparer.OrdinalIgnoreCase);
                ownedBatch[key] = tcs;
                needNetwork ??= [];
                needNetwork.Add(key);
                waitTasks ??= [];
                waitTasks.Add((key, tcs.Task));
            }
        }

        if (ownedBatch is { Count: > 0 } && needNetwork is { Count: > 0 })
        {
            // Run batch lookup decoupled from one caller's cancellation if other callers join,
            // while still honoring cancellation when awaiting below.
            _ = ExecuteOwnedBatchAsync(needNetwork, ownedBatch);
        }

        if (waitTasks is null || waitTasks.Count == 0)
        {
            return results.Count == 0 ? EmptyResult : results;
        }

        for (var i = 0; i < waitTasks.Count; i++)
        {
            var (key, task) = waitTasks[i];
            var resolved = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (resolved is { } info && !string.IsNullOrWhiteSpace(info.FileId))
            {
                results[key] = info;
            }
        }

        return results.Count == 0 ? EmptyResult : results;
    }

    private async Task ExecuteOwnedBatchAsync(
        List<string> keys,
        Dictionary<string, TaskCompletionSource<ResolvedStickerInfo?>> completionMap)
    {
        try
        {
            var hits = await _api.LookupStickersBatchAsync(keys, CancellationToken.None).ConfigureAwait(false);
            var resolvedTick = Environment.TickCount64;

            foreach (var hit in hits)
            {
                if (hit.Sticker is null)
                {
                    continue;
                }

                var normalized = MessageTextScanner.NormalizeStickerIdentifier(hit.Placeholder);
                StickerLookupCache.RememberSticker(normalized, hit.Sticker);

                if (normalized.Length > 0
                    && StickerLookupCache.TryGet(normalized, out var info)
                    && completionMap.Remove(normalized, out var tcs))
                {
                    RemoveInFlight(normalized, tcs.Task);
                    tcs.TrySetResult(info);
                }
            }

            // Complete any remaining unmatched keys (server returned null / 404).
            foreach (var (key, tcs) in completionMap)
            {
                RemoveInFlight(key, tcs.Task);
                if (StickerLookupCache.TryGet(key, out var lateHit))
                {
                    tcs.TrySetResult(lateHit);
                }
                else
                {
                    StickerLookupCache.MarkMissing(key, resolvedTick);
                    tcs.TrySetResult(null);
                }
            }
        }
        catch (Exception)
        {
            // Transient network error: do not negative-cache so next load/refresh retries cleanly.
            foreach (var (key, tcs) in completionMap)
            {
                RemoveInFlight(key, tcs.Task);
                tcs.TrySetResult(null);
            }
        }
    }

    private void RemoveInFlight(string key, Task<ResolvedStickerInfo?> task)
    {
        lock (_inFlightGate)
        {
            if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, task))
            {
                _inFlight.TryRemove(key, out _);
            }
        }
    }
}
