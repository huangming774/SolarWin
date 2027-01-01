using System.Collections.Specialized;
using SolarWin.Helpers;

namespace SolarWin.ViewModels;

internal readonly record struct PostFeedAnchor(Guid Id, double Top, double Offset);

internal sealed class PostFeedWindow
{
    private readonly List<(int Version, PostItemViewModel Item)> _pendingPrepends = [];
    private readonly List<(int Version, Guid Id)> _pendingRemovals = [];

    internal PostItemViewModel[] Rows = [];
    internal int Offset;
    internal bool HasMore = true;
    internal bool Timeline;
    internal bool Subscribed;
    internal PostFeedAnchor Anchor;
    internal long LoadedAt;
    internal int MutationVersion { get; private set; }

    internal bool IsFresh => LoadedAt != 0 && Environment.TickCount64 - LoadedAt < 60_000;

    internal int BumpMutationVersion() => ++MutationVersion;

    internal void NotifyClearOrReplace()
    {
        ++MutationVersion;
        _pendingPrepends.Clear();
        _pendingRemovals.Clear();
    }

    internal void NotifyItemPrepended(PostItemViewModel item)
    {
        var version = ++MutationVersion;
        if (item.Id != Guid.Empty)
        {
            _pendingRemovals.RemoveAll(r => r.Id == item.Id);
            _pendingPrepends.RemoveAll(p => p.Item.Id == item.Id);
            _pendingPrepends.Insert(0, (version, item));
        }
    }

    internal void NotifyItemRemoved(Guid id)
    {
        var version = ++MutationVersion;
        if (id != Guid.Empty)
        {
            _pendingPrepends.RemoveAll(p => p.Item.Id == id);
            _pendingRemovals.RemoveAll(r => r.Id == id);
            _pendingRemovals.Add((version, id));
        }
    }

    private void PruneMutationsThrough(int version)
    {
        _pendingPrepends.RemoveAll(p => p.Version <= version);
        _pendingRemovals.RemoveAll(r => r.Version <= version);
    }

    internal static Task RefreshAsync(RangeObservableCollection<PostItemViewModel> items,
        IReadOnlyList<PreparedPostData> prepared, CancellationToken token)
        => RefreshCoreAsync(window: null, items, prepared, baseMutationVersion: 0, token);

    internal Task RefreshAsync(RangeObservableCollection<PostItemViewModel> items,
        IReadOnlyList<PreparedPostData> prepared, CancellationToken token, int? baseMutationVersion = null)
        => RefreshCoreAsync(this, items, prepared, baseMutationVersion ?? MutationVersion, token);

    private static async Task RefreshCoreAsync(
        PostFeedWindow? window,
        RangeObservableCollection<PostItemViewModel> items,
        IReadOnlyList<PreparedPostData> prepared,
        int baseMutationVersion,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var applyingOwnMutation = false;
        var externalMutationCount = 0;
        var externalReset = false;
        List<PostItemViewModel>? externalPrepends = null;
        HashSet<Guid>? externalRemovals = null;

        void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (applyingOwnMutation)
            {
                return;
            }

            externalMutationCount++;
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Reset:
                    externalReset = true;
                    externalPrepends?.Clear();
                    externalRemovals?.Clear();
                    break;

                case NotifyCollectionChangedAction.Add when e.NewItems is not null && e.NewStartingIndex == 0:
                    externalPrepends ??= [];
                    for (var idx = e.NewItems.Count - 1; idx >= 0; idx--)
                    {
                        if (e.NewItems[idx] is PostItemViewModel added)
                        {
                            if (added.Id != Guid.Empty)
                            {
                                externalRemovals?.Remove(added.Id);
                                externalPrepends.RemoveAll(p => p.Id == added.Id);
                            }

                            externalPrepends.Insert(0, added);
                        }
                    }

                    break;

                case NotifyCollectionChangedAction.Remove when e.OldItems is not null:
                    externalRemovals ??= [];
                    foreach (var old in e.OldItems)
                    {
                        if (old is PostItemViewModel removed && removed.Id != Guid.Empty)
                        {
                            externalRemovals.Add(removed.Id);
                            externalPrepends?.RemoveAll(p => p.Id == removed.Id);
                        }
                    }

                    break;
            }
        }

        items.CollectionChanged += OnCollectionChanged;
        try
        {
            var existing = new Dictionary<Guid, PostItemViewModel>(items.Count);
            foreach (var row in items)
            {
                if (row.Id != Guid.Empty)
                {
                    existing.TryAdd(row.Id, row);
                }
            }

            var rows = new List<PostItemViewModel>(prepared.Count);
            var budget = new UiFrameBudget();
            foreach (var data in prepared)
            {
                token.ThrowIfCancellationRequested();
                if (externalReset)
                {
                    return;
                }

                if (existing.TryGetValue(data.Post.Id, out var current) && current.TryRefreshFeedCard(data))
                {
                    rows.Add(current);
                }
                else
                {
                    rows.Add(new PostItemViewModel(data));
                }

                await budget.YieldIfNeededAsync(token);
                if (externalReset)
                {
                    return;
                }
            }

            token.ThrowIfCancellationRequested();
            if (externalReset)
            {
                return;
            }

            var targetRows = BuildTargetSnapshot(rows, window, baseMutationVersion, externalPrepends, externalRemovals);
            var preDiffItems = items.ToArray();
            var diffStartWindowVersion = window?.MutationVersion ?? 0;
            var diffStartExternalCount = externalMutationCount;
            var appliedVersion = diffStartWindowVersion;
            var mutatedByDiff = false;

            using var enumerator = PostWindowDiff.Apply(items, targetRows, static p => p.Id).GetEnumerator();
            while (true)
            {
                if (token.IsCancellationRequested)
                {
                    if (mutatedByDiff && !externalReset
                        && externalMutationCount == diffStartExternalCount
                        && (window is null || window.MutationVersion == diffStartWindowVersion))
                    {
                        ApplyAtomic(items, preDiffItems, ref applyingOwnMutation);
                    }

                    token.ThrowIfCancellationRequested();
                }

                if (externalReset)
                {
                    return;
                }

                if (externalMutationCount != diffStartExternalCount
                    || (window is not null && window.MutationVersion != diffStartWindowVersion))
                {
                    appliedVersion = window?.MutationVersion ?? 0;
                    var reconciled = BuildTargetSnapshot(rows, window, baseMutationVersion, externalPrepends, externalRemovals);
                    ApplyAtomic(items, reconciled, ref applyingOwnMutation);
                    break;
                }

                applyingOwnMutation = true;
                bool hasNext;
                try
                {
                    hasNext = enumerator.MoveNext();
                }
                finally
                {
                    applyingOwnMutation = false;
                }

                if (!hasNext)
                {
                    break;
                }

                mutatedByDiff = true;

                try
                {
                    await budget.YieldIfNeededAsync(token);
                }
                catch (OperationCanceledException)
                {
                    if (mutatedByDiff && !externalReset
                        && externalMutationCount == diffStartExternalCount
                        && (window is null || window.MutationVersion == diffStartWindowVersion))
                    {
                        ApplyAtomic(items, preDiffItems, ref applyingOwnMutation);
                    }

                    throw;
                }
            }

            window?.PruneMutationsThrough(appliedVersion);
        }
        finally
        {
            items.CollectionChanged -= OnCollectionChanged;
        }
    }

    private static void ApplyAtomic(
        RangeObservableCollection<PostItemViewModel> items,
        IReadOnlyList<PostItemViewModel> target,
        ref bool applyingOwnMutation)
    {
        applyingOwnMutation = true;
        try
        {
            PostWindowDiff.ApplyImmediate(items, target, static p => p.Id);
        }
        finally
        {
            applyingOwnMutation = false;
        }
    }

    private static IReadOnlyList<PostItemViewModel> BuildTargetSnapshot(
        List<PostItemViewModel> fetchedRows,
        PostFeedWindow? window,
        int baseMutationVersion,
        List<PostItemViewModel>? externalPrepends,
        HashSet<Guid>? externalRemovals)
    {
        HashSet<Guid>? removedIds = null;
        if (window is not null)
        {
            for (var i = 0; i < window._pendingRemovals.Count; i++)
            {
                var (ver, id) = window._pendingRemovals[i];
                if (ver > baseMutationVersion && id != Guid.Empty)
                {
                    removedIds ??= [];
                    removedIds.Add(id);
                }
            }
        }

        if (externalRemovals is { Count: > 0 })
        {
            removedIds ??= [];
            foreach (var id in externalRemovals)
            {
                removedIds.Add(id);
            }
        }

        List<PostItemViewModel>? prepends = null;
        if (window is not null)
        {
            for (var i = 0; i < window._pendingPrepends.Count; i++)
            {
                var (ver, item) = window._pendingPrepends[i];
                if (ver > baseMutationVersion && (removedIds is null || !removedIds.Contains(item.Id)))
                {
                    prepends ??= [];
                    prepends.Add(item);
                }
            }
        }

        if (externalPrepends is { Count: > 0 })
        {
            foreach (var item in externalPrepends)
            {
                if (removedIds is not null && item.Id != Guid.Empty && removedIds.Contains(item.Id))
                {
                    continue;
                }

                if (prepends is not null && item.Id != Guid.Empty && prepends.Any(p => p.Id == item.Id))
                {
                    continue;
                }

                prepends ??= [];
                prepends.Add(item);
            }
        }

        if (removedIds is null && prepends is null)
        {
            return fetchedRows;
        }

        var merged = new List<PostItemViewModel>(fetchedRows.Count + (prepends?.Count ?? 0));
        var seen = new HashSet<Guid>();
        if (prepends is not null)
        {
            foreach (var item in prepends)
            {
                if (item.Id == Guid.Empty || seen.Add(item.Id))
                {
                    merged.Add(item);
                }
            }
        }

        foreach (var row in fetchedRows)
        {
            if (row.Id != Guid.Empty)
            {
                if (removedIds is not null && removedIds.Contains(row.Id))
                {
                    continue;
                }

                if (!seen.Add(row.Id))
                {
                    continue;
                }
            }

            merged.Add(row);
        }

        return merged;
    }
}

public partial class PostItemViewModel
{
    internal bool TryRefreshFeedCard(PreparedPostData data)
    {
        // Some template fields use OneTime bindings. Replace the card if any of
        // those fields changed. Keep realized images and buttons on stats updates.
        if (AuthorName != data.AuthorName || AuthorHandle != data.AuthorHandle ||
            AuthorAccountName != data.AuthorAccountName || AuthorAccountId != data.AuthorAccountId ||
            PublisherName != data.PublisherName || AvatarUrl != data.AvatarUrl ||
            Title != data.Title || TimeText != data.TimeText || ContentText != data.ContentText ||
            ForwardedText != data.ForwardedText || FirstImageAspectRatio != data.FirstImageAspectRatio ||
            VideoSourceKey != data.VideoSourceKey || VideoName != data.VideoName || VideoMimeType != data.VideoMimeType ||
            !ImageUrls.SequenceEqual(data.ImageUrls) || !FullImageUrls.SequenceEqual(data.FullImageUrls) ||
            !StickerPlaceholders.SequenceEqual(data.StickerPlaceholders, StringComparer.OrdinalIgnoreCase) ||
            !ForwardedStickerPlaceholders.SequenceEqual(data.ForwardedStickerPlaceholders, StringComparer.OrdinalIgnoreCase))
            return false;

        Post = data.Post;
        if (!IsInteractionBusy)
        {
            IsLiked = data.IsLiked;
            IsBookmarked = data.IsBookmarked;
            Upvotes = data.Upvotes;
            RepliesCount = data.RepliesCount;
            BoostCount = data.BoostCount;
        }
        return true;
    }
}
