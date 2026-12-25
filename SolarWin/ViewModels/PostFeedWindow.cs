using SolarWin.Helpers;

namespace SolarWin.ViewModels;

internal readonly record struct PostFeedAnchor(Guid Id, double Top, double Offset);

internal sealed class PostFeedWindow
{
    internal PostItemViewModel[] Rows = [];
    internal int Offset;
    internal bool HasMore = true;
    internal bool Timeline;
    internal bool Subscribed;
    internal PostFeedAnchor Anchor;
    internal long LoadedAt;

    internal bool IsFresh => LoadedAt != 0 && Environment.TickCount64 - LoadedAt < 60_000;

    internal static async Task RefreshAsync(RangeObservableCollection<PostItemViewModel> items,
        IReadOnlyList<PreparedPostData> prepared, CancellationToken token)
    {
        var existing = new Dictionary<Guid, PostItemViewModel>(items.Count);
        foreach (var row in items)
            if (row.Id != Guid.Empty) existing.TryAdd(row.Id, row);

        var rows = new List<PostItemViewModel>(prepared.Count);
        var budget = new UiFrameBudget();
        foreach (var data in prepared)
        {
            token.ThrowIfCancellationRequested();
            if (existing.TryGetValue(data.Post.Id, out var current) && current.TryRefreshFeedCard(data))
                rows.Add(current);
            else
                rows.Add(new PostItemViewModel(data));
            await budget.YieldIfNeededAsync(token);
        }

        token.ThrowIfCancellationRequested();
        foreach (var _ in PostWindowDiff.Apply(items, rows, static p => p.Id))
        {
            await budget.YieldIfNeededAsync(token);
            token.ThrowIfCancellationRequested();
        }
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
