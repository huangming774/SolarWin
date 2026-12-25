using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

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
    public const int MaxVisibleStickers = 8;

    private static readonly List<string> EmptyUrlList = [];
    private static readonly string[] EmptyPlaceholderList = [];
    private static readonly PostImagePreviewItem[] EmptyPreviewList = [];
    private static readonly ImagePreviewGalleryItem[] EmptyGalleryList = [];
    private static readonly ObservableCollection<MessageStickerViewModel> EmptyStickers = [];

    private ObservableCollection<MessageStickerViewModel>? _stickers;
    private ObservableCollection<MessageStickerViewModel>? _forwardedStickers;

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
        bool bindCachedImages = true,
        bool isReplyItem = false)
    {
        // imageLoader / bindCachedImages retained for call-site compatibility; posts path uses URLs + FastWin2DImage.
        _ = imageLoader;
        _ = bindCachedImages;
        IsReplyItem = isReplyItem;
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
        HasVideo ? "含视频" : HasImages ? $"{ImageUrls.Count} 图" : HasStickers ? "含贴纸" : string.Empty;

    public Visibility MediaBadgeVisibility =>
        (HasVideo || HasImages || HasStickers) ? Visibility.Visible : Visibility.Collapsed;

    public IReadOnlyList<string> StickerPlaceholders { get; private set; } = EmptyPlaceholderList;

    public IReadOnlyList<string> ForwardedStickerPlaceholders { get; private set; } = EmptyPlaceholderList;

    public ObservableCollection<MessageStickerViewModel> Stickers => _stickers ?? EmptyStickers;

    public ObservableCollection<MessageStickerViewModel> ForwardedStickers => _forwardedStickers ?? EmptyStickers;

    public bool HasStickers => _stickers is { Count: > 0 };

    public Visibility StickersVisibility => HasStickers ? Visibility.Visible : Visibility.Collapsed;

    public bool IsStickerOnly { get; private set; }

    public string ForwardedAuthor { get; private set; } = string.Empty;

    public string ForwardedContent { get; private set; } = string.Empty;

    public bool HasForwardedContent => !string.IsNullOrWhiteSpace(ForwardedContent);

    public Visibility ForwardedContentVisibility => HasForwardedContent ? Visibility.Visible : Visibility.Collapsed;

    public bool HasForwardedStickers => _forwardedStickers is { Count: > 0 };

    public Visibility ForwardedStickersVisibility => HasForwardedStickers ? Visibility.Visible : Visibility.Collapsed;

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

    /// <summary>Full ordered gallery list (all images of this post, including +N overflow images).</summary>
    public IReadOnlyList<ImagePreviewGalleryItem> GalleryImages { get; private set; } = EmptyGalleryList;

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

    /// <summary>True when rendered inside a reply thread list rather than a top-level post card.</summary>
    public bool IsReplyItem { get; init; }

    private bool _isAiConfigured;

    public bool IsTranslatableEnglish { get; private set; }

    public string TranslationSourceText { get; private set; } = string.Empty;

    public bool ShowTranslateRow => IsTranslatableEnglish && _isAiConfigured;

    public Visibility TranslateRowVisibility => ShowTranslateRow ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    public partial bool IsTranslating { get; set; }

    [ObservableProperty]
    public partial string TranslatedText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? TranslationModelName { get; set; }

    [ObservableProperty]
    public partial string? TranslationError { get; set; }

    [ObservableProperty]
    public partial bool IsTranslationExpanded { get; set; }

    public bool HasTranslation => !string.IsNullOrWhiteSpace(TranslatedText);

    public bool HasTranslationError => !string.IsNullOrWhiteSpace(TranslationError);

    public bool ShowTranslationPanel =>
        ShowTranslateRow && IsTranslationExpanded && (IsTranslating || HasTranslation || HasTranslationError);

    public Visibility TranslationPanelVisibility =>
        ShowTranslationPanel ? Visibility.Visible : Visibility.Collapsed;

    public Visibility TranslatingRingVisibility =>
        IsTranslating ? Visibility.Visible : Visibility.Collapsed;

    public Visibility TranslateIconVisibility =>
        IsTranslating ? Visibility.Collapsed : Visibility.Visible;

    public Visibility RetranslateVisibility =>
        !IsTranslating && HasTranslation && IsTranslationExpanded ? Visibility.Visible : Visibility.Collapsed;

    public Visibility TranslatedContentVisibility =>
        (HasTranslation || IsTranslating) ? Visibility.Visible : Visibility.Collapsed;

    public Visibility TranslationErrorVisibility =>
        !IsTranslating && HasTranslationError ? Visibility.Visible : Visibility.Collapsed;

    public bool CanClickTranslate => !IsTranslating;

    public string TranslateButtonText
    {
        get
        {
            if (IsTranslating)
            {
                return "翻译中…";
            }

            if (HasTranslationError && IsTranslationExpanded)
            {
                return "重试翻译";
            }

            if (HasTranslation)
            {
                return IsTranslationExpanded ? "收起译文" : "查看译文";
            }

            return IsReplyItem ? "翻译回复" : "翻译帖子";
        }
    }

    public string TranslationHeaderText =>
        string.IsNullOrWhiteSpace(TranslationModelName) ? "AI 译文" : $"AI 译文 · {TranslationModelName}";

    public string TranslationDisplayBody =>
        HasTranslation ? TranslatedText : (IsTranslating ? "正在翻译…" : string.Empty);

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

    partial void OnIsTranslatingChanged(bool value) => NotifyTranslationUi();

    partial void OnTranslatedTextChanged(string value) => NotifyTranslationUi();

    partial void OnTranslationModelNameChanged(string? value)
        => OnPropertyChanged(nameof(TranslationHeaderText));

    partial void OnTranslationErrorChanged(string? value) => NotifyTranslationUi();

    partial void OnIsTranslationExpandedChanged(bool value) => NotifyTranslationUi();

    private void NotifyTranslationUi()
    {
        OnPropertyChanged(nameof(ShowTranslateRow));
        OnPropertyChanged(nameof(TranslateRowVisibility));
        OnPropertyChanged(nameof(HasTranslation));
        OnPropertyChanged(nameof(HasTranslationError));
        OnPropertyChanged(nameof(ShowTranslationPanel));
        OnPropertyChanged(nameof(TranslationPanelVisibility));
        OnPropertyChanged(nameof(TranslatingRingVisibility));
        OnPropertyChanged(nameof(TranslateIconVisibility));
        OnPropertyChanged(nameof(RetranslateVisibility));
        OnPropertyChanged(nameof(TranslatedContentVisibility));
        OnPropertyChanged(nameof(TranslationErrorVisibility));
        OnPropertyChanged(nameof(CanClickTranslate));
        OnPropertyChanged(nameof(TranslateButtonText));
        OnPropertyChanged(nameof(TranslationHeaderText));
        OnPropertyChanged(nameof(TranslationDisplayBody));
    }

    public void RefreshAiAvailability(bool isConfigured)
    {
        if (_isAiConfigured == isConfigured)
        {
            return;
        }

        _isAiConfigured = isConfigured;
        NotifyTranslationUi();
    }

    public void SyncTranslationState(string? translatedText, string? modelName, bool expanded)
    {
        TranslatedText = translatedText ?? string.Empty;
        TranslationModelName = modelName;
        TranslationError = null;
        IsTranslationExpanded = expanded && !string.IsNullOrWhiteSpace(TranslatedText);
    }

    public async Task TranslateOrToggleAsync(
        IPostTranslationService translator,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(translator);

        RefreshAiAvailability(translator.IsConfigured);
        if (IsTranslating || !ShowTranslateRow || string.IsNullOrWhiteSpace(TranslationSourceText))
        {
            return;
        }

        if (!forceRefresh && HasTranslation && !HasTranslationError)
        {
            IsTranslationExpanded = !IsTranslationExpanded;
            return;
        }

        if (!forceRefresh
            && translator.TryGetCached(TranslationSourceText, out var cached)
            && cached.Ok
            && !string.IsNullOrWhiteSpace(cached.Text))
        {
            TranslatedText = cached.Text;
            TranslationModelName = cached.ModelName;
            TranslationError = null;
            IsTranslationExpanded = true;
            return;
        }

        var sourceSnapshot = TranslationSourceText;
        TranslationError = null;
        if (forceRefresh)
        {
            TranslatedText = string.Empty;
        }

        IsTranslating = true;
        IsTranslationExpanded = true;

        try
        {
            var result = await translator.TranslateAsync(
                sourceSnapshot,
                partialText =>
                {
                    var dq = App.DispatcherQueue;
                    if (dq is not null)
                    {
                        dq.TryEnqueue(() =>
                        {
                            if (IsTranslating && string.Equals(TranslationSourceText, sourceSnapshot, StringComparison.Ordinal))
                            {
                                TranslatedText = partialText;
                            }
                        });
                    }
                    else if (IsTranslating && string.Equals(TranslationSourceText, sourceSnapshot, StringComparison.Ordinal))
                    {
                        TranslatedText = partialText;
                    }
                },
                forceRefresh,
                cancellationToken).ConfigureAwait(true);

            if (!string.Equals(TranslationSourceText, sourceSnapshot, StringComparison.Ordinal))
            {
                return;
            }

            if (result.Ok && !string.IsNullOrWhiteSpace(result.Text))
            {
                TranslatedText = result.Text;
                TranslationModelName = result.ModelName;
                TranslationError = null;
                IsTranslationExpanded = true;
            }
            else
            {
                TranslationError = result.Error ?? "翻译失败";
                TranslationModelName = result.ModelName ?? TranslationModelName;
                IsTranslationExpanded = true;
            }
        }
        catch (OperationCanceledException)
        {
            if (string.IsNullOrWhiteSpace(TranslatedText))
            {
                IsTranslationExpanded = false;
            }
        }
        catch (Exception ex)
        {
            TranslationError = ex.Message;
            IsTranslationExpanded = true;
        }
        finally
        {
            IsTranslating = false;
        }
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
        OnPropertyChanged(nameof(StickerPlaceholders));
        OnPropertyChanged(nameof(Stickers));
        OnPropertyChanged(nameof(HasStickers));
        OnPropertyChanged(nameof(StickersVisibility));
        OnPropertyChanged(nameof(IsStickerOnly));
        OnPropertyChanged(nameof(ForwardedAuthor));
        OnPropertyChanged(nameof(ForwardedContent));
        OnPropertyChanged(nameof(HasForwardedContent));
        OnPropertyChanged(nameof(ForwardedContentVisibility));
        OnPropertyChanged(nameof(ForwardedStickerPlaceholders));
        OnPropertyChanged(nameof(ForwardedStickers));
        OnPropertyChanged(nameof(HasForwardedStickers));
        OnPropertyChanged(nameof(ForwardedStickersVisibility));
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
        NotifyTranslationUi();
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
        GalleryImages = data.HasImages
            ? ImagePreviewLayout.BuildGalleryItems(data.ImageUrls, data.FullImageUrls)
            : EmptyGalleryList;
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
                    tile.HasOverflow ? Visibility.Visible : Visibility.Collapsed,
                    GalleryImages);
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

        StickerPlaceholders = data.StickerPlaceholders;
        ForwardedStickerPlaceholders = data.ForwardedStickerPlaceholders;
        IsStickerOnly = StickerPlaceholders.Count > 0
            && !HasContent
            && !HasImages
            && !HasVideo;

        var primaryStickerSide = IsStickerOnly && StickerPlaceholders.Count <= 1
            ? (IsReplyItem ? 116.0 : 144.0)
            : (IsReplyItem ? 64.0 : 76.0);
        _stickers = BuildStickerSlots(StickerPlaceholders, primaryStickerSide);
        _forwardedStickers = BuildStickerSlots(ForwardedStickerPlaceholders, maxSide: 56.0);

        var previousSource = TranslationSourceText;
        IsTranslatableEnglish = data.IsTranslatableEnglish;
        TranslationSourceText = data.TranslationSourceText;
        _isAiConfigured = AppSettings.IsAiConfigured;
        if (previousSource.Length > 0
            && !string.Equals(previousSource, TranslationSourceText, StringComparison.Ordinal))
        {
            TranslatedText = string.Empty;
            TranslationError = null;
            IsTranslationExpanded = false;
        }
    }

    private static ObservableCollection<MessageStickerViewModel>? BuildStickerSlots(
        IReadOnlyList<string> placeholders,
        double maxSide)
    {
        if (placeholders.Count == 0)
        {
            return null;
        }

        var count = Math.Min(placeholders.Count, MaxVisibleStickers);
        var slots = new ObservableCollection<MessageStickerViewModel>();
        for (var i = 0; i < count; i++)
        {
            var ph = placeholders[i];
            if (StickerLookupCache.TryGet(ph, out var cached))
            {
                slots.Add(new MessageStickerViewModel(ph, cached.FileId, maxSide, cached.Title));
            }
            else
            {
                slots.Add(new MessageStickerViewModel(ph, fileId: null, maxSide));
            }
        }

        return slots;
    }

    internal void CollectUnresolvedStickerPlaceholders(ref List<string>? target)
    {
        CollectFromSlots(_stickers, ref target);
        CollectFromSlots(_forwardedStickers, ref target);
    }

    internal void ApplyResolvedStickers(IReadOnlyDictionary<string, ResolvedStickerInfo> resolved)
    {
        ApplyToSlots(_stickers, resolved);
        ApplyToSlots(_forwardedStickers, resolved);
    }

    private static void CollectFromSlots(
        ObservableCollection<MessageStickerViewModel>? slots,
        ref List<string>? target)
    {
        if (slots is null)
        {
            return;
        }

        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (!string.IsNullOrWhiteSpace(slot.FileId))
            {
                continue;
            }

            if (StickerLookupCache.TryGet(slot.Placeholder, out var cached))
            {
                slot.FileId = cached.FileId;
                slot.Title = cached.Title;
                continue;
            }

            target ??= [];
            target.Add(slot.Placeholder);
        }
    }

    private static void ApplyToSlots(
        ObservableCollection<MessageStickerViewModel>? slots,
        IReadOnlyDictionary<string, ResolvedStickerInfo> resolved)
    {
        if (slots is null)
        {
            return;
        }

        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (!string.IsNullOrWhiteSpace(slot.FileId))
            {
                continue;
            }

            var key = MessageTextScanner.NormalizeStickerIdentifier(slot.Placeholder);
            if (key.Length > 0 && resolved.TryGetValue(key, out var info) && !string.IsNullOrWhiteSpace(info.FileId))
            {
                slot.FileId = info.FileId;
                slot.Title = info.Title;
            }
            else if (StickerLookupCache.TryGet(slot.Placeholder, out var cached))
            {
                slot.FileId = cached.FileId;
                slot.Title = cached.Title;
            }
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
    Visibility OverflowVisibility,
    IReadOnlyList<ImagePreviewGalleryItem> GalleryImages)
{
    public string PreviewTitle => TotalCount > 1 ? $"图片预览 ({Index + 1}/{TotalCount})" : "图片预览";
}
