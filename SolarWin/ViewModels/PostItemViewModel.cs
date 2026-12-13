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

    private static readonly List<string> EmptyUrlList = [];
    private static readonly PostImagePreviewItem[] EmptyPreviewList = [];

    public PostItemViewModel(
        SnPost post,
        DysonFileImageLoader? imageLoader = null,
        bool bindCachedImages = true)
        : this(PostPrepPipeline.PrepareSingle(post), imageLoader, bindCachedImages)
    {
    }

    internal PostItemViewModel(
        PreparedPostData prepared,
        DysonFileImageLoader? imageLoader = null,
        bool bindCachedImages = true)
    {
        // imageLoader / bindCachedImages retained for call-site compatibility; posts path uses URLs + FastWin2DImage.
        _ = imageLoader;
        _ = bindCachedImages;
        Post = prepared.Post;
        Id = prepared.Post.Id;
        ApplyPrepared(prepared);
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

    /// <summary>Compact single-line title fallback for pickers and summary cards (precomputed in ApplyPost).</summary>
    public string DisplayHeadline { get; private set; } = string.Empty;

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

    public bool Unliked => !IsLiked;
    public bool Unbookmarked => !IsBookmarked;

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
    public List<string> ImageUrls { get; private set; } = EmptyUrlList;

    /// <summary>Full-resolution attachment URLs for detail / lightbox.</summary>
    public List<string> FullImageUrls { get; private set; } = EmptyUrlList;

    /// <summary>Up to 4 preview tiles for multi-image grids in feed cards.</summary>
    public IReadOnlyList<PostImagePreviewItem> PreviewImages { get; private set; } = EmptyPreviewList;

    public string? FirstImageUrl => ImageUrls.Count > 0 ? ImageUrls[0] : null;

    public bool HasImages { get; private set; }

    public bool HasSingleImage => ImageUrls.Count == 1;
    public bool HasMultipleImages => ImageUrls.Count > 1;
    public double FirstImageAspectRatio { get; private set; } = 16d / 9;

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
        OnPropertyChanged(nameof(Unliked));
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
        OnPropertyChanged(nameof(Unbookmarked));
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
        OnPropertyChanged(nameof(HasSingleImage));
        OnPropertyChanged(nameof(HasMultipleImages));
        OnPropertyChanged(nameof(FirstImageAspectRatio));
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
        OnPropertyChanged(nameof(Unliked));
        OnPropertyChanged(nameof(UnlikedVisibility));
        OnPropertyChanged(nameof(BookmarkedVisibility));
        OnPropertyChanged(nameof(Unbookmarked));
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
        => ApplyPrepared(PostPrepPipeline.PrepareSingle(post));

    private void ApplyPrepared(PreparedPostData data)
    {
        AuthorName = data.AuthorName;
        AuthorHandle = data.AuthorHandle;
        PublisherName = data.PublisherName;
        AuthorAccountName = data.AuthorAccountName;
        AuthorAccountId = data.AuthorAccountId;
        AvatarUrl = data.AvatarUrl;
        HasAvatar = data.HasAvatar;

        Title = data.Title;
        HasTitle = data.HasTitle;
        ContentText = data.ContentText;
        DisplayHeadline = data.DisplayHeadline;

        ForwardedAuthor = data.ForwardedAuthor;
        ForwardedContent = data.ForwardedContent;
        ForwardedText = data.ForwardedText;

        TimeText = data.TimeText;
        RepliesCount = data.RepliesCount;
        BoostCount = data.BoostCount;
        Upvotes = data.Upvotes;
        IsBookmarked = data.IsBookmarked;
        IsLiked = data.IsLiked;
        // Boosted state is not returned on SnPost; UI may set IsBoosted after local action.
        RefreshStatsText();

        ImageUrls = data.ImageUrls;
        FullImageUrls = data.FullImageUrls;
        HasImages = data.HasImages;
        FirstImageAspectRatio = data.FirstImageAspectRatio;
        if (data.PreviewTiles.Count > 0)
        {
            var tiles = data.PreviewTiles;
            var preview = new PostImagePreviewItem[tiles.Count];
            for (var i = 0; i < tiles.Count; i++)
            {
                var tile = tiles[i];
                preview[i] = new PostImagePreviewItem(
                    tile.Index,
                    tile.TotalCount,
                    tile.ThumbnailUrl,
                    tile.FullUrl,
                    tile.OverflowLabel,
                    tile.HasOverflow ? Visibility.Visible : Visibility.Collapsed);
            }

            PreviewImages = preview;
        }
        else
        {
            PreviewImages = EmptyPreviewList;
        }

        ExtraImagesText = data.ExtraImagesText;
        HasExtraImages = data.HasExtraImages;

        VideoSourceKey = data.VideoSourceKey;
        VideoName = data.VideoName;
        VideoMimeType = data.VideoMimeType;
        if (data.VideoSourceKey is null)
        {
            VideoThumbnailPath = null;
        }
    }

    private void RefreshStatsText()
    {
        StatsText = $"回复 {RepliesCount} · 转发 {BoostCount} · 赞 {Upvotes}";
    }

    private static bool HasReaction(SnPost post, string symbol)
        => PostPrepPipeline.HasReaction(post, symbol);

    private static bool HasAnyPositiveReaction(SnPost post)
        => PostPrepPipeline.HasAnyPositiveReaction(post);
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
