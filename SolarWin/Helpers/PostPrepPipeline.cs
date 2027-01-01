using System.Globalization;
using SolarWin.Models;
using SolarWin.ViewModels;

namespace SolarWin.Helpers;

/// <summary>
/// Thread-safe, WinUI-free precomputed post payload produced off the UI thread by
/// <see cref="PostPrepPipeline"/> so the UI thread only performs lightweight field binding
/// when materializing <see cref="PostItemViewModel"/> cards.
/// </summary>
public sealed class PreparedPostData
{
    public required SnPost Post { get; init; }
    public required string AuthorName { get; init; }
    public required string AuthorHandle { get; init; }
    public string? PublisherName { get; init; }
    public string? AuthorAccountName { get; init; }
    public Guid? AuthorAccountId { get; init; }
    public string? AvatarUrl { get; init; }
    public bool HasAvatar { get; init; }
    public required string Title { get; init; }
    public bool HasTitle { get; init; }
    public required string ContentText { get; init; }
    public required string DisplayHeadline { get; init; }
    public required string ForwardedAuthor { get; init; }
    public required string ForwardedContent { get; init; }
    public string? ForwardedText { get; init; }
    public required string TimeText { get; init; }
    public int RepliesCount { get; init; }
    public int BoostCount { get; init; }
    public int Upvotes { get; init; }
    public bool IsBookmarked { get; init; }
    public bool IsLiked { get; init; }
    public required List<string> ImageUrls { get; init; }
    public required List<string> FullImageUrls { get; init; }
    public bool HasImages { get; init; }
    public double FirstImageAspectRatio { get; init; }
    public required IReadOnlyList<PostImageTileDescriptor> PreviewTiles { get; init; }
    public bool HasExtraImages { get; init; }
    public required string ExtraImagesText { get; init; }
    public string? VideoSourceKey { get; init; }
    public required string VideoName { get; init; }
    public required string VideoMimeType { get; init; }
    public IReadOnlyList<string> StickerPlaceholders { get; init; } = [];
    public IReadOnlyList<string> ForwardedStickerPlaceholders { get; init; } = [];
    public bool IsTranslatableEnglish { get; init; }
    public string TranslationSourceText { get; init; } = string.Empty;
}

/// <summary>
/// Background preprocessing pipeline for Sphere post feeds.
/// Offloads content normalization, headline generation, handle validation, forwarded post truncation,
/// single-pass attachment classification, aspect-ratio resolution, and feed deduplication onto
/// <see cref="BoundedPriorityWorkQueue.Shared"/>.
/// </summary>
public static class PostPrepPipeline
{
    public const string DefaultLikeSymbol = "thumb_up";

    private static readonly List<string> EmptyUrlList = [];
    private static readonly string[] EmptyStickerList = [];
    private static readonly PostImageTileDescriptor[] EmptyTileList = [];

    /// <summary>
    /// Prepares one <see cref="SnPost"/> into a WinUI-free <see cref="PreparedPostData"/> snapshot.
    /// Safe to invoke from any thread.
    /// </summary>
    public static PreparedPostData PrepareSingle(SnPost post, DateTimeOffset? referenceLocalNow = null)
    {
        ArgumentNullException.ThrowIfNull(post);

        var publisher = post.Publisher;
        var authorName = publisher?.Nick ?? publisher?.Name ?? "未知发布者";
        var authorHandle = string.IsNullOrWhiteSpace(publisher?.Name) ? string.Empty : $"@{publisher.Name}";
        var publisherName = publisher?.Name;

        // Only passport account handle — never fall back to Nick / Chinese display name.
        var authorAccountName = publisher?.Account?.Name;
        var authorAccountId = publisher?.AccountId ?? publisher?.Account?.Id;
        if (string.IsNullOrWhiteSpace(authorAccountName) && publisher?.Account is { Name: { } accName })
        {
            authorAccountName = accName;
        }

        if (!string.IsNullOrWhiteSpace(authorAccountName)
            && !PostItemHandleRules.LooksLikeAccountHandle(authorAccountName))
        {
            authorAccountName = null;
        }

        var avatarUrl = CloudFileUrlHelper.Resolve(publisher?.Picture)
            ?? CloudFileUrlHelper.Resolve(publisher?.Account?.Profile?.Picture);
        var hasAvatar = !string.IsNullOrWhiteSpace(avatarUrl);

        var title = post.Title?.Trim() ?? string.Empty;
        var hasTitle = !string.IsNullOrWhiteSpace(title);
        var rawContentText = PostPresentationRules.NormalizeContent(post.Content, post.Description);
        var stickerPlaceholders = MessageTextScanner.ExtractStickerPlaceholders(rawContentText);
        var contentText = stickerPlaceholders.Count > 0
            ? MessageTextScanner.StripStickerPlaceholders(rawContentText).Trim()
            : rawContentText;
        var headlineContent = !string.IsNullOrWhiteSpace(contentText)
            ? contentText
            : (stickerPlaceholders.Count > 0 ? "[贴纸]" : contentText);
        var displayHeadline = PostPresentationRules.BuildDisplayHeadline(
            hasTitle ? title : null,
            headlineContent,
            authorName);

        var forwardedAuthor = string.Empty;
        var forwardedContent = string.Empty;
        var fullForwardedText = string.Empty;
        string? forwardedText = null;
        IReadOnlyList<string> forwardedStickerPlaceholders = EmptyStickerList;
        if (post.ForwardedPost is { } forwarded)
        {
            var fwdAuthor = forwarded.Publisher?.Nick ?? forwarded.Publisher?.Name ?? "未知";
            var fwdRawBody = PostPresentationRules.NormalizeContent(forwarded.Content, forwarded.Description);
            var fwdStickers = MessageTextScanner.ExtractStickerPlaceholders(fwdRawBody);
            if (fwdStickers.Count > 0)
            {
                forwardedStickerPlaceholders = fwdStickers;
            }

            var fwdCleanBody = fwdStickers.Count > 0
                ? MessageTextScanner.StripStickerPlaceholders(fwdRawBody).Trim()
                : fwdRawBody;
            fullForwardedText = PostTranslationRules.CombineTitleAndBody(forwarded.Title, fwdCleanBody);
            var fwdContent = PostPresentationRules.TruncatePreview(
                fwdCleanBody,
                maxLength: 200);
            forwardedAuthor = fwdAuthor;
            forwardedContent = fwdContent;
            forwardedText = !string.IsNullOrEmpty(fwdContent)
                ? $"转发自 {fwdAuthor}：{fwdContent}"
                : fwdStickers.Count > 0
                    ? $"转发自 {fwdAuthor}：[贴纸]"
                    : $"转发自 {fwdAuthor}";
        }

        var translationSourceText = PostTranslationRules.BuildTranslationSourceText(
            title,
            contentText,
            forwardedAuthor,
            fullForwardedText,
            post.Language);
        var isTranslatableEnglish = translationSourceText.Length > 0;

        var nowLocal = referenceLocalNow ?? DateTimeOffset.Now;
        var timeText = FormatTime(post.PublishedAt ?? post.CreatedAt, nowLocal);
        var isLiked = HasReaction(post, DefaultLikeSymbol) || HasAnyPositiveReaction(post);

        // Single-pass attachment classification: avoids LINQ passes and skips list allocations on text-only posts.
        List<string>? imageUrls = null;
        List<string>? fullImageUrls = null;
        SnCloudFile? firstImage = null;
        SnCloudFile? video = null;

        if (post.Attachments is { Count: > 0 } attachments)
        {
            for (var i = 0; i < attachments.Count; i++)
            {
                var file = attachments[i];
                if (CloudFileUrlHelper.IsLikelyImage(file))
                {
                    var listUrl = CloudFileUrlHelper.ResolveListImage(file);
                    if (!string.IsNullOrWhiteSpace(listUrl))
                    {
                        imageUrls ??= new List<string>(attachments.Count);
                        imageUrls.Add(listUrl);
                        firstImage ??= file;
                    }

                    var fullUrl = CloudFileUrlHelper.Resolve(file);
                    if (!string.IsNullOrWhiteSpace(fullUrl))
                    {
                        fullImageUrls ??= new List<string>(attachments.Count);
                        fullImageUrls.Add(fullUrl);
                    }
                }
                else if (video is null && CloudFileUrlHelper.IsLikelyVideo(file))
                {
                    video = file;
                }
            }
        }

        var resolvedImages = imageUrls ?? EmptyUrlList;
        var resolvedFullImages = fullImageUrls ?? EmptyUrlList;
        var hasImages = resolvedImages.Count > 0;
        var aspectRatio = MediaAspectRatio.Resolve(
            firstImage?.Width,
            firstImage?.Height,
            firstImage?.FileMeta,
            16d / 9);
        var previewTiles = hasImages
            ? PostPresentationRules.BuildPreviewTiles(resolvedImages, resolvedFullImages)
            : EmptyTileList;

        var hasExtraImages = resolvedImages.Count > 1;
        var extraImagesText = hasExtraImages ? $"+{resolvedImages.Count - 1}" : string.Empty;

        var videoSourceKey = video is null
            ? null
            : CloudFileUrlHelper.ResolveFileId(video) ?? CloudFileUrlHelper.Resolve(video);
        var videoName = video?.Name ?? "视频";
        var videoMimeType = video?.MimeType ?? string.Empty;

        return new PreparedPostData
        {
            Post = post,
            AuthorName = authorName,
            AuthorHandle = authorHandle,
            PublisherName = publisherName,
            AuthorAccountName = authorAccountName,
            AuthorAccountId = authorAccountId,
            AvatarUrl = avatarUrl,
            HasAvatar = hasAvatar,
            Title = title,
            HasTitle = hasTitle,
            ContentText = contentText,
            DisplayHeadline = displayHeadline,
            ForwardedAuthor = forwardedAuthor,
            ForwardedContent = forwardedContent,
            ForwardedText = forwardedText,
            TimeText = timeText,
            RepliesCount = post.RepliesCount,
            BoostCount = post.BoostCount,
            Upvotes = post.Upvotes,
            IsBookmarked = post.IsBookmarked,
            IsLiked = isLiked,
            ImageUrls = resolvedImages,
            FullImageUrls = resolvedFullImages,
            HasImages = hasImages,
            FirstImageAspectRatio = aspectRatio,
            PreviewTiles = previewTiles,
            HasExtraImages = hasExtraImages,
            ExtraImagesText = extraImagesText,
            VideoSourceKey = videoSourceKey,
            VideoName = videoName,
            VideoMimeType = videoMimeType,
            StickerPlaceholders = stickerPlaceholders.Count > 0 ? stickerPlaceholders : EmptyStickerList,
            ForwardedStickerPlaceholders = forwardedStickerPlaceholders,
            IsTranslatableEnglish = isTranslatableEnglish,
            TranslationSourceText = translationSourceText,
        };
    }

    /// <summary>
    /// Filters, deduplicates, optionally trims to <paramref name="maxCount"/>, and prepares a batch
    /// of feed posts off the UI thread. Malformed individual posts are skipped defensively.
    /// </summary>
    public static List<PreparedPostData> PrepareFeedBatch(
        IReadOnlyList<SnPost> posts,
        HashSet<Guid>? existingIds = null,
        int maxCount = int.MaxValue,
        bool topLevelOnly = true,
        bool requireNonEmptyId = true,
        bool takeTailWhenOverMax = true,
        DateTimeOffset? referenceLocalNow = null)
    {
        if (posts is null || posts.Count == 0 || maxCount <= 0)
        {
            return [];
        }

        HashSet<Guid>? seen = null;
        if (requireNonEmptyId)
        {
            seen = existingIds is not null
                ? new HashSet<Guid>(existingIds)
                : new HashSet<Guid>(posts.Count);
        }

        // First collect accepted posts so takeTailWhenOverMax avoids preparing items that will be trimmed.
        var accepted = new List<SnPost>(Math.Min(posts.Count, maxCount));
        for (var i = 0; i < posts.Count; i++)
        {
            var post = posts[i];
            if (post is null)
            {
                continue;
            }

            if (requireNonEmptyId && post.Id == Guid.Empty)
            {
                continue;
            }

            if (topLevelOnly && (post.RepliedPostId is not null || post.RepliedPost is not null))
            {
                continue;
            }

            if (seen is not null && !seen.Add(post.Id))
            {
                continue;
            }

            accepted.Add(post);
            if (!takeTailWhenOverMax && accepted.Count >= maxCount)
            {
                break;
            }
        }

        if (accepted.Count == 0)
        {
            return [];
        }

        var startIndex = takeTailWhenOverMax && accepted.Count > maxCount
            ? accepted.Count - maxCount
            : 0;
        var count = accepted.Count - startIndex;
        var nowLocal = referenceLocalNow ?? DateTimeOffset.Now;
        var prepared = new List<PreparedPostData>(count);

        for (var i = startIndex; i < accepted.Count; i++)
        {
            try
            {
                prepared.Add(PrepareSingle(accepted[i], nowLocal));
            }
            catch
            {
                // One malformed post payload must not wipe the whole feed.
            }
        }

        return prepared;
    }

    /// <summary>
    /// Runs <see cref="PrepareFeedBatch"/> on <see cref="BoundedPriorityWorkQueue.Shared"/>.
    /// </summary>
    public static Task<List<PreparedPostData>> PrepareFeedBatchAsync(
        IReadOnlyList<SnPost> posts,
        HashSet<Guid>? existingIds = null,
        int maxCount = int.MaxValue,
        bool topLevelOnly = true,
        bool requireNonEmptyId = true,
        bool takeTailWhenOverMax = true,
        WorkPriority priority = WorkPriority.Normal,
        CancellationToken cancellationToken = default)
    {
        if (posts is null || posts.Count == 0 || maxCount <= 0)
        {
            return Task.FromResult<List<PreparedPostData>>([]);
        }

        return BoundedPriorityWorkQueue.Shared.RunAsync(
            priority,
            () => PrepareFeedBatch(
                posts,
                existingIds,
                maxCount,
                topLevelOnly,
                requireNonEmptyId,
                takeTailWhenOverMax),
            cancellationToken);
    }

    internal static bool HasReaction(SnPost post, string symbol)
        => post.ReactionsMade is not null
           && post.ReactionsMade.TryGetValue(symbol, out var made)
           && made;

    internal static bool HasAnyPositiveReaction(SnPost post)
    {
        if (post.ReactionsMade is not { Count: > 0 } reactions)
        {
            return false;
        }

        foreach (var kv in reactions)
        {
            if (kv.Value)
            {
                return true;
            }
        }

        return false;
    }

    internal static string FormatTime(DateTimeOffset? time, DateTimeOffset nowLocal)
    {
        if (time is null)
        {
            return string.Empty;
        }

        var local = time.Value.ToLocalTime();
        if (local.Date == nowLocal.Date)
        {
            return local.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        if (local.Year == nowLocal.Year)
        {
            return local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        return local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
