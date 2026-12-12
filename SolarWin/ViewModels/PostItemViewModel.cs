using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.ViewModels;

/// <summary>
/// One row in the post feed (also reused for replies).
/// Posts UI binds <see cref="AvatarUrl"/> / <see cref="FirstImageUrl"/> to <c>GpuImage</c>;
/// <see cref="AvatarImage"/> / <see cref="FirstImage"/> are legacy BitmapImage slots kept only for
/// non-migrated consumers and are no longer filled on the posts path.
/// </summary>
public partial class PostItemViewModel : ObservableObject
{
    /// <summary>
    /// Server default reaction symbols (not emoji): thumb_up, heart, clap, …
    /// Custom symbols require a subscription.
    /// </summary>
    public const string DefaultLikeSymbol = "thumb_up";

    public PostItemViewModel(
        SnPost post,
        DysonFileImageLoader? imageLoader = null,
        bool bindCachedImages = true)
    {
        // imageLoader / bindCachedImages retained for call-site compatibility; posts path uses URLs + GpuImage.
        _ = imageLoader;
        _ = bindCachedImages;
        Post = post;
        Id = post.Id;
        ApplyPost(post);
    }

    public SnPost Post { get; private set; }

    public Guid Id { get; private set; }

    public string AuthorName { get; private set; } = string.Empty;

    public string AuthorHandle { get; private set; } = string.Empty;

    public Visibility AuthorHandleVisibility =>
        !string.IsNullOrWhiteSpace(AuthorHandle) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Passport account handle (preferred for profile page).</summary>
    public string? AuthorAccountName { get; private set; }

    public Guid? AuthorAccountId { get; private set; }

    /// <summary>Sphere publisher name (fallback / open publisher).</summary>
    public string? PublisherName { get; private set; }

    public bool CanOpenAuthorProfile =>
        !string.IsNullOrWhiteSpace(AuthorAccountName) || !string.IsNullOrWhiteSpace(PublisherName);

    public string? AvatarUrl { get; private set; }

    public bool HasAvatar { get; private set; }

    /// <summary>Legacy BitmapImage slot; posts pipeline uses <see cref="AvatarUrl"/> + GpuImage.</summary>
    [ObservableProperty]
    public partial BitmapImage? AvatarImage { get; set; }

    public string Initials => AuthorName.Length > 0 ? AuthorName[..1].ToUpperInvariant() : "?";

    public string Title { get; private set; } = string.Empty;

    public bool HasTitle { get; private set; }

    public Visibility TitleVisibility => HasTitle ? Visibility.Visible : Visibility.Collapsed;

    public string ContentText { get; private set; } = string.Empty;

    public bool HasContent => !string.IsNullOrWhiteSpace(ContentText);

    public Visibility ContentVisibility => HasContent ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Compact single-line title fallback for pickers and summary cards.</summary>
    public string DisplayHeadline
    {
        get
        {
            if (HasTitle)
            {
                return Title;
            }

            if (HasContent)
            {
                var line = ContentText.Replace("\r", " ").Replace("\n", " ").Trim();
                return line.Length <= 48 ? line : line[..48] + "…";
            }

            return string.IsNullOrWhiteSpace(AuthorName) ? "未命名帖子" : $"{AuthorName} 的帖子";
        }
    }

    public string PickerLabel =>
        string.IsNullOrWhiteSpace(AuthorName)
            ? DisplayHeadline
            : $"{DisplayHeadline} · {AuthorName}";

    public string MediaBadgeText =>
        HasVideo ? "含视频" : HasImages ? $"{ImageUrls.Count} 图" : string.Empty;

    public Visibility MediaBadgeVisibility =>
        (HasVideo || HasImages) ? Visibility.Visible : Visibility.Collapsed;

    public string ForwardedAuthor { get; private set; } = string.Empty;

    public string ForwardedContent { get; private set; } = string.Empty;

    public string? ForwardedText { get; private set; }

    public bool HasForwarded => !string.IsNullOrWhiteSpace(ForwardedText);

    public Visibility ForwardedVisibility => HasForwarded ? Visibility.Visible : Visibility.Collapsed;

    public string TimeText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string StatsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int RepliesCount { get; set; }

    [ObservableProperty]
    public partial int BoostCount { get; set; }

    [ObservableProperty]
    public partial int Upvotes { get; set; }

    [ObservableProperty]
    public partial bool IsLiked { get; set; }

    [ObservableProperty]
    public partial bool IsBookmarked { get; set; }

    [ObservableProperty]
    public partial bool IsBoosted { get; set; }

    [ObservableProperty]
    public partial bool IsInteractionBusy { get; set; }

    public bool CanInteract => !IsInteractionBusy;

    public Visibility LikedVisibility => IsLiked ? Visibility.Visible : Visibility.Collapsed;

    public Visibility UnlikedVisibility => IsLiked ? Visibility.Collapsed : Visibility.Visible;

    public Visibility BookmarkedVisibility => IsBookmarked ? Visibility.Visible : Visibility.Collapsed;

    public Visibility UnbookmarkedVisibility => IsBookmarked ? Visibility.Collapsed : Visibility.Visible;

    public string LikeCountText => Upvotes > 0 ? PostPresentationRules.FormatCount(Upvotes) : "赞";

    public string ReplyCountText => RepliesCount > 0 ? PostPresentationRules.FormatCount(RepliesCount) : "回复";

    public string BoostCountText => BoostCount > 0 ? PostPresentationRules.FormatCount(BoostCount) : "转发";

    public string LikeLabel => IsLiked ? $"赞 {Upvotes}" : (Upvotes > 0 ? $"赞 {Upvotes}" : "赞");

    public string BoostLabel => BoostCount > 0 ? $"转发 {BoostCount}" : "转发";

    public string ReplyLabel => RepliesCount > 0 ? $"回复 {RepliesCount}" : "回复";

    public string BookmarkLabel => IsBookmarked ? "已收藏" : "收藏";

    /// <summary>List/feed decode URLs (thumbnail preferred).</summary>
    public List<string> ImageUrls { get; private set; } = [];

    /// <summary>Full-resolution attachment URLs for detail / lightbox.</summary>
    public List<string> FullImageUrls { get; private set; } = [];

    /// <summary>Up to 4 preview tiles for multi-image grids in feed cards.</summary>
    public IReadOnlyList<PostImagePreviewItem> PreviewImages { get; private set; } = [];

    public string? FirstImageUrl => ImageUrls.Count > 0 ? ImageUrls[0] : null;

    public bool HasImages { get; private set; }

    public Visibility ImagesVisibility => HasImages ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SingleImageVisibility => ImageUrls.Count == 1 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility MultiImageVisibility => ImageUrls.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

    public bool HasExtraImages { get; private set; }

    public Visibility ExtraImagesVisibility => HasExtraImages ? Visibility.Visible : Visibility.Collapsed;

    public string ExtraImagesText { get; private set; } = string.Empty;

    public string? VideoSourceKey { get; private set; }

    public string VideoName { get; private set; } = string.Empty;

    public string VideoMimeType { get; private set; } = string.Empty;

    public bool HasVideo => !string.IsNullOrWhiteSpace(VideoSourceKey);

    public Visibility VideoVisibility => HasVideo ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    public partial string? VideoThumbnailPath { get; set; }

    /// <summary>Legacy BitmapImage slot; posts pipeline uses <see cref="FirstImageUrl"/> + GpuImage.</summary>
    [ObservableProperty]
    public partial BitmapImage? FirstImage { get; set; }

    /// <summary>Indent for threaded replies (0 = top-level).</summary>
    public int Depth { get; set; }

    public Thickness ReplyIndent => new(Math.Min(Depth, 6) * 16, 0, 0, 0);

    public Visibility ReplyIndentLineVisibility => Depth > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string ThreadRepliesLabel =>
        Post.ThreadRepliesCount > 0 ? $"线程回复 {Post.ThreadRepliesCount}" : string.Empty;

    public Visibility ThreadRepliesVisibility =>
        Post.ThreadRepliesCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    partial void OnIsLikedChanged(bool value)
    {
        OnPropertyChanged(nameof(LikeLabel));
        OnPropertyChanged(nameof(LikedVisibility));
        OnPropertyChanged(nameof(UnlikedVisibility));
    }

    partial void OnUpvotesChanged(int value)
    {
        OnPropertyChanged(nameof(LikeLabel));
        OnPropertyChanged(nameof(LikeCountText));
        RefreshStatsText();
    }

    partial void OnBoostCountChanged(int value)
    {
        OnPropertyChanged(nameof(BoostLabel));
        OnPropertyChanged(nameof(BoostCountText));
        RefreshStatsText();
    }

    partial void OnRepliesCountChanged(int value)
    {
        OnPropertyChanged(nameof(ReplyLabel));
        OnPropertyChanged(nameof(ReplyCountText));
        RefreshStatsText();
    }

    partial void OnIsBookmarkedChanged(bool value)
    {
        OnPropertyChanged(nameof(BookmarkLabel));
        OnPropertyChanged(nameof(BookmarkedVisibility));
        OnPropertyChanged(nameof(UnbookmarkedVisibility));
    }

    partial void OnIsBoostedChanged(bool value)
    {
        OnPropertyChanged(nameof(BoostLabel));
    }

    partial void OnIsInteractionBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanInteract));
    }

    /// <summary>Sync interaction updates made in detail view back to this feed card.</summary>
    public void SyncInteractionState(
        bool isLiked,
        int upvotes,
        bool isBookmarked,
        bool isBoosted,
        int boostCount,
        int repliesCount)
    {
        IsLiked = isLiked;
        Upvotes = Math.Max(0, upvotes);
        IsBookmarked = isBookmarked;
        IsBoosted = isBoosted;
        BoostCount = Math.Max(0, boostCount);
        RepliesCount = Math.Max(0, repliesCount);
        RefreshStatsText();
    }

    /// <summary>Refresh display fields from a newer server post payload.</summary>
    public void UpdateFrom(SnPost post, DysonFileImageLoader? imageLoader = null)
    {
        _ = imageLoader;
        Post = post;
        Id = post.Id;
        ApplyPost(post);
        OnPropertyChanged(nameof(AuthorName));
        OnPropertyChanged(nameof(AuthorHandle));
        OnPropertyChanged(nameof(AuthorHandleVisibility));
        OnPropertyChanged(nameof(AuthorAccountName));
        OnPropertyChanged(nameof(AuthorAccountId));
        OnPropertyChanged(nameof(PublisherName));
        OnPropertyChanged(nameof(CanOpenAuthorProfile));
        OnPropertyChanged(nameof(AvatarUrl));
        OnPropertyChanged(nameof(HasAvatar));
        OnPropertyChanged(nameof(Initials));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(HasTitle));
        OnPropertyChanged(nameof(TitleVisibility));
        OnPropertyChanged(nameof(ContentText));
        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(ContentVisibility));
        OnPropertyChanged(nameof(DisplayHeadline));
        OnPropertyChanged(nameof(PickerLabel));
        OnPropertyChanged(nameof(MediaBadgeText));
        OnPropertyChanged(nameof(MediaBadgeVisibility));
        OnPropertyChanged(nameof(ForwardedAuthor));
        OnPropertyChanged(nameof(ForwardedContent));
        OnPropertyChanged(nameof(ForwardedText));
        OnPropertyChanged(nameof(HasForwarded));
        OnPropertyChanged(nameof(ForwardedVisibility));
        OnPropertyChanged(nameof(TimeText));
        OnPropertyChanged(nameof(ImageUrls));
        OnPropertyChanged(nameof(FullImageUrls));
        OnPropertyChanged(nameof(PreviewImages));
        OnPropertyChanged(nameof(FirstImageUrl));
        OnPropertyChanged(nameof(HasImages));
        OnPropertyChanged(nameof(ImagesVisibility));
        OnPropertyChanged(nameof(SingleImageVisibility));
        OnPropertyChanged(nameof(MultiImageVisibility));
        OnPropertyChanged(nameof(ExtraImagesText));
        OnPropertyChanged(nameof(HasExtraImages));
        OnPropertyChanged(nameof(ExtraImagesVisibility));
        OnPropertyChanged(nameof(VideoSourceKey));
        OnPropertyChanged(nameof(VideoName));
        OnPropertyChanged(nameof(VideoMimeType));
        OnPropertyChanged(nameof(HasVideo));
        OnPropertyChanged(nameof(VideoVisibility));
        OnPropertyChanged(nameof(LikeLabel));
        OnPropertyChanged(nameof(LikeCountText));
        OnPropertyChanged(nameof(BoostLabel));
        OnPropertyChanged(nameof(BoostCountText));
        OnPropertyChanged(nameof(ReplyLabel));
        OnPropertyChanged(nameof(ReplyCountText));
        OnPropertyChanged(nameof(BookmarkLabel));
        OnPropertyChanged(nameof(LikedVisibility));
        OnPropertyChanged(nameof(UnlikedVisibility));
        OnPropertyChanged(nameof(BookmarkedVisibility));
        OnPropertyChanged(nameof(UnbookmarkedVisibility));
    }

    public void ApplyInteractionCounts(SnPost post)
    {
        RepliesCount = post.RepliesCount;
        BoostCount = post.BoostCount;
        Upvotes = post.Upvotes;
        IsBookmarked = post.IsBookmarked;
        IsLiked = HasReaction(post, DefaultLikeSymbol) || post.Upvotes > 0 && HasAnyPositiveReaction(post);
        RefreshStatsText();
    }

    /// <summary>Build nav args for the author's passport profile, if resolvable.</summary>
    public UserProfileNavArgs? TryCreateAuthorProfileArgs()
    {
        // Passport GET /accounts/{name} needs the handle (Name), never display Nick (e.g. 清沫).
        var name = AuthorAccountName;
        if (string.IsNullOrWhiteSpace(name) && PostItemHandleRules.LooksLikeAccountHandle(PublisherName))
        {
            // Individual publishers often reuse the account handle as publisher name.
            name = PublisherName;
        }

        if (string.IsNullOrWhiteSpace(name) || !PostItemHandleRules.LooksLikeAccountHandle(name))
        {
            return null;
        }

        return new UserProfileNavArgs(name.TrimStart('@'), AuthorAccountId, AuthorName);
    }

    /// <inheritdoc cref="PostItemHandleRules.LooksLikeAccountHandle"/>
    internal static bool LooksLikeAccountHandle(string? value)
        => PostItemHandleRules.LooksLikeAccountHandle(value);

    private void ApplyPost(SnPost post)
    {
        var publisher = post.Publisher;
        AuthorName = publisher?.Nick ?? publisher?.Name ?? "未知发布者";
        AuthorHandle = string.IsNullOrWhiteSpace(publisher?.Name) ? string.Empty : $"@{publisher.Name}";
        PublisherName = publisher?.Name;
        // Only passport account handle — never fall back to Nick / Chinese display name.
        AuthorAccountName = publisher?.Account?.Name;
        AuthorAccountId = publisher?.AccountId ?? publisher?.Account?.Id;
        if (string.IsNullOrWhiteSpace(AuthorAccountName) && publisher?.Account is { Name: { } accName })
        {
            AuthorAccountName = accName;
        }

        if (!string.IsNullOrWhiteSpace(AuthorAccountName)
            && !PostItemHandleRules.LooksLikeAccountHandle(AuthorAccountName))
        {
            AuthorAccountName = null;
        }

        AvatarUrl = CloudFileUrlHelper.Resolve(publisher?.Picture)
            ?? CloudFileUrlHelper.Resolve(publisher?.Account?.Profile?.Picture);
        HasAvatar = !string.IsNullOrWhiteSpace(AvatarUrl);

        Title = post.Title?.Trim() ?? string.Empty;
        HasTitle = !string.IsNullOrWhiteSpace(Title);
        ContentText = PostPresentationRules.NormalizeContent(post.Content, post.Description);

        ForwardedAuthor = string.Empty;
        ForwardedContent = string.Empty;
        ForwardedText = null;
        if (post.ForwardedPost is { } forwarded)
        {
            var fwdAuthor = forwarded.Publisher?.Nick ?? forwarded.Publisher?.Name ?? "未知";
            var fwdContent = PostPresentationRules.TruncatePreview(
                PostPresentationRules.NormalizeContent(forwarded.Content, forwarded.Description),
                maxLength: 200);
            ForwardedAuthor = fwdAuthor;
            ForwardedContent = fwdContent;
            ForwardedText = string.IsNullOrEmpty(fwdContent)
                ? $"转发自 {fwdAuthor}"
                : $"转发自 {fwdAuthor}：{fwdContent}";
        }

        TimeText = FormatTime(post.PublishedAt ?? post.CreatedAt);
        RepliesCount = post.RepliesCount;
        BoostCount = post.BoostCount;
        Upvotes = post.Upvotes;
        IsBookmarked = post.IsBookmarked;
        IsLiked = HasReaction(post, DefaultLikeSymbol) || HasAnyPositiveReaction(post);
        // Boosted state is not returned on SnPost; UI may set IsBoosted after local action.
        RefreshStatsText();

        // Feed cards prefer thumbnail URLs when the gateway embeds them (faster list paint).
        ImageUrls = (post.Attachments ?? [])
            .Where(CloudFileUrlHelper.IsLikelyImage)
            .Select(CloudFileUrlHelper.ResolveListImage)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Cast<string>()
            .ToList();
        FullImageUrls = (post.Attachments ?? [])
            .Where(CloudFileUrlHelper.IsLikelyImage)
            .Select(CloudFileUrlHelper.Resolve)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Cast<string>()
            .ToList();
        HasImages = ImageUrls.Count > 0;
        PreviewImages = PostPresentationRules.BuildPreviewTiles(ImageUrls, FullImageUrls)
            .Select(tile => new PostImagePreviewItem(
                tile.Index,
                tile.TotalCount,
                tile.ThumbnailUrl,
                tile.FullUrl,
                tile.OverflowLabel,
                tile.HasOverflow ? Visibility.Visible : Visibility.Collapsed))
            .ToList();

        ExtraImagesText = ImageUrls.Count > 1 ? $"+{ImageUrls.Count - 1}" : string.Empty;
        HasExtraImages = ImageUrls.Count > 1;

        var video = (post.Attachments ?? []).FirstOrDefault(CloudFileUrlHelper.IsLikelyVideo);
        VideoSourceKey = video is null
            ? null
            : CloudFileUrlHelper.ResolveFileId(video) ?? CloudFileUrlHelper.Resolve(video);
        VideoName = video?.Name ?? "视频";
        VideoMimeType = video?.MimeType ?? string.Empty;
        if (video is null)
        {
            VideoThumbnailPath = null;
        }
    }

    private void RefreshStatsText()
    {
        StatsText = $"回复 {RepliesCount} · 转发 {BoostCount} · 赞 {Upvotes}";
    }

    private static bool HasReaction(SnPost post, string symbol)
    {
        if (post.ReactionsMade is null)
        {
            return false;
        }

        return post.ReactionsMade.TryGetValue(symbol, out var made) && made;
    }

    private static bool HasAnyPositiveReaction(SnPost post)
    {
        if (post.ReactionsMade is null)
        {
            return false;
        }

        return post.ReactionsMade.Any(kv => kv.Value);
    }

    private static string FormatTime(DateTimeOffset? time)
    {
        if (time is null)
        {
            return string.Empty;
        }

        var local = time.Value.ToLocalTime();
        var now = DateTimeOffset.Now;
        if (local.Date == now.Date)
        {
            return local.ToString("HH:mm");
        }

        if (local.Year == now.Year)
        {
            return local.ToString("MM-dd HH:mm");
        }

        return local.ToString("yyyy-MM-dd");
    }
}

/// <summary>One image tile inside a multi-image feed card preview grid.</summary>
public sealed record PostImagePreviewItem(
    int Index,
    int TotalCount,
    string ThumbnailUrl,
    string FullUrl,
    string OverflowText,
    Visibility OverflowVisibility)
{
    public string PreviewTitle => TotalCount > 1 ? $"图片预览 ({Index + 1}/{TotalCount})" : "图片预览";
}
