using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

/// <summary>Navigation payload for opening <see cref="Views.PostDetailPage"/> with optional reply focus.</summary>
public sealed record PostDetailRequest(PostItemViewModel Item, bool FocusReply = false);

/// <summary>
/// Full single-post view: detail fetch, interactions, replies.
/// Images bind URL lists to <c>GpuImage</c>; no BitmapImage assignment on this path.
/// Page must call <see cref="Cleanup"/> from <c>OnNavigatedFrom</c> to cancel in-flight work
/// and drop media bindings so GpuImage can release VRAM leases immediately.
/// </summary>
public partial class PostDetailViewModel : ObservableObject
{
    private const int ReplyPageSize = 20;

    /// <summary>Stop paging past this many replies — long threads otherwise accumulate unbounded.</summary>
    private const int MaxReplies = 500;

    private readonly ISolarApiClient _api;
    private readonly IToastService _toast;
    private readonly DysonFileImageLoader _imageLoader;
    private readonly IAuthService _auth;
    private readonly IPostTranslationService _translator;
    private readonly IStickerResolverService _stickerResolver;

    /// <summary>One CTS per page session; cancelled in <see cref="Cleanup"/>.</summary>
    private CancellationTokenSource? _sessionCts;
    private PostItemViewModel? _sourceItem;

    private Guid _postId;
    private int _replyOffset;
    private string? _publisherName;
    private bool _publisherResolved;
    private Guid _publisherAccountId;
    private bool _busyAction;
    private int _subscriptionEpoch;
    private int _subscriptionQueryEpoch;
    private bool _subscriptionQueryInFlight;
    private bool _subscriptionWriteInFlight;

    private bool CanTogglePostSubscribe => !_busyAction && !_subscriptionQueryInFlight && _postId != Guid.Empty;

    private void NotifySubscribeCommand() => TogglePostSubscribeCommand.NotifyCanExecuteChanged();

    public PostDetailViewModel(
        ISolarApiClient api,
        IToastService toast,
        DysonFileImageLoader imageLoader,
        IAuthService auth,
        IPostTranslationService translator,
        IStickerResolverService stickerResolver)
    {
        _api = api;
        _toast = toast;
        _imageLoader = imageLoader;
        _auth = auth;
        _translator = translator;
        _stickerResolver = stickerResolver;
    }

    /// <summary>Detail attachment image URLs (full resolution preferred) for FastWin2DImage.</summary>
    public RangeObservableCollection<string> ImageUrls { get; } = [];

    /// <summary>Resolved inline/shortcode stickers (<c>:prefix+slug:</c>) in the main post body.</summary>
    public RangeObservableCollection<MessageStickerViewModel> Stickers { get; } = [];

    /// <summary>Resolved inline/shortcode stickers in the quoted/forwarded post body.</summary>
    public RangeObservableCollection<MessageStickerViewModel> ForwardedStickers { get; } = [];

    public Visibility StickersVisibility =>
        Stickers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ForwardedContentVisibility =>
        !string.IsNullOrWhiteSpace(ForwardedContent) ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ForwardedStickersVisibility =>
        ForwardedStickers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public RangeObservableCollection<PostItemViewModel> Replies { get; } = [];

    [ObservableProperty]
    public partial string? AvatarUrl { get; set; }

    [ObservableProperty]
    public partial string AuthorName { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AuthorHandleVisibility))]
    public partial string AuthorHandle { get; set; } = string.Empty;

    public Visibility AuthorHandleVisibility =>
        !string.IsNullOrWhiteSpace(AuthorHandle) ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    public partial string? AuthorAccountName { get; set; }

    [ObservableProperty]
    public partial Guid? AuthorAccountId { get; set; }

    [ObservableProperty]
    public partial string? PublisherName { get; set; }

    public string Initials => AuthorName.Length > 0 ? AuthorName[..1].ToUpperInvariant() : "?";

    public bool CanOpenAuthorProfile =>
        !string.IsNullOrWhiteSpace(AuthorAccountName) || !string.IsNullOrWhiteSpace(PublisherName);

    /// <summary>Page navigates to UserProfilePage.</summary>
    public event EventHandler<UserProfileNavArgs>? NavigateToUserProfile;

    [ObservableProperty]
    public partial string TimeText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCopyableContent))]
    [NotifyPropertyChangedFor(nameof(CopyableText))]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Visibility TitleVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ContentVisibility))]
    [NotifyPropertyChangedFor(nameof(HasCopyableContent))]
    [NotifyPropertyChangedFor(nameof(CopyableText))]
    public partial string ContentText { get; set; } = string.Empty;

    public Visibility ContentVisibility =>
        !string.IsNullOrWhiteSpace(ContentText) ? Visibility.Visible : Visibility.Collapsed;

    public bool HasCopyableContent =>
        !string.IsNullOrWhiteSpace(Title) || !string.IsNullOrWhiteSpace(ContentText);

    public string CopyableText => string.IsNullOrWhiteSpace(Title)
        ? ContentText
        : string.IsNullOrWhiteSpace(ContentText)
            ? Title
            : $"{Title}\n\n{ContentText}";

    [ObservableProperty]
    public partial string ForwardedAuthor { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ForwardedContentVisibility))]
    public partial string ForwardedContent { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ForwardedText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Visibility ForwardedVisibility { get; set; } = Visibility.Collapsed;

    private bool _isAiConfigured;

    public bool IsTranslatableEnglish { get; private set; }

    public string TranslationSourceText { get; private set; } = string.Empty;

    public bool ShowTranslateRow => IsTranslatableEnglish && _isAiConfigured;

    public Visibility TranslateRowVisibility =>
        ShowTranslateRow ? Visibility.Visible : Visibility.Collapsed;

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

            return "翻译帖子";
        }
    }

    public string TranslationHeaderText =>
        string.IsNullOrWhiteSpace(TranslationModelName) ? "AI 译文" : $"AI 译文 · {TranslationModelName}";

    public string TranslationDisplayBody =>
        HasTranslation ? TranslatedText : (IsTranslating ? "正在翻译…" : string.Empty);

    partial void OnIsTranslatingChanged(bool value)
    {
        NotifyTranslationUi();
        ToggleTranslateCommand.NotifyCanExecuteChanged();
        RetranslateCommand.NotifyCanExecuteChanged();
    }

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

    public void RefreshAiAvailability()
    {
        var configured = _translator.IsConfigured;
        if (_isAiConfigured != configured)
        {
            _isAiConfigured = configured;
            NotifyTranslationUi();
        }

        for (var i = 0; i < Replies.Count; i++)
        {
            Replies[i].RefreshAiAvailability(configured);
        }
    }

    [RelayCommand(CanExecute = nameof(CanClickTranslate), FlowExceptionsToTaskScheduler = true)]
    private Task ToggleTranslateAsync() => TranslateMainPostAsync(forceRefresh: false);

    [RelayCommand(CanExecute = nameof(CanClickTranslate), FlowExceptionsToTaskScheduler = true)]
    private Task RetranslateAsync() => TranslateMainPostAsync(forceRefresh: true);

    public async Task ToggleReplyTranslateAsync(PostItemViewModel? reply, bool forceRefresh = false)
    {
        if (reply is null)
        {
            return;
        }

        try
        {
            await reply.TranslateOrToggleAsync(_translator, forceRefresh, SessionToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!SessionToken.IsCancellationRequested)
            {
                _toast.Error($"翻译失败：{ex.Message}");
            }
        }
    }

    private async Task TranslateMainPostAsync(bool forceRefresh)
    {
        RefreshAiAvailability();
        if (IsTranslating || !ShowTranslateRow || string.IsNullOrWhiteSpace(TranslationSourceText))
        {
            return;
        }

        if (!forceRefresh && HasTranslation && !HasTranslationError)
        {
            IsTranslationExpanded = !IsTranslationExpanded;
            SyncSourceTranslationState();
            return;
        }

        if (!forceRefresh
            && _translator.TryGetCached(TranslationSourceText, out var cached)
            && cached.Ok
            && !string.IsNullOrWhiteSpace(cached.Text))
        {
            TranslatedText = cached.Text;
            TranslationModelName = cached.ModelName;
            TranslationError = null;
            IsTranslationExpanded = true;
            SyncSourceTranslationState();
            return;
        }

        var sourceSnapshot = TranslationSourceText;
        var ct = SessionToken;
        TranslationError = null;
        if (forceRefresh)
        {
            TranslatedText = string.Empty;
        }

        IsTranslating = true;
        IsTranslationExpanded = true;

        try
        {
            var result = await _translator.TranslateAsync(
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
                ct).ConfigureAwait(true);

            if (ct.IsCancellationRequested || !string.Equals(TranslationSourceText, sourceSnapshot, StringComparison.Ordinal))
            {
                return;
            }

            if (result.Ok && !string.IsNullOrWhiteSpace(result.Text))
            {
                TranslatedText = result.Text;
                TranslationModelName = result.ModelName;
                TranslationError = null;
                IsTranslationExpanded = true;
                SyncSourceTranslationState();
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
            if (!ct.IsCancellationRequested)
            {
                TranslationError = ex.Message;
                IsTranslationExpanded = true;
            }
        }
        finally
        {
            IsTranslating = false;
        }
    }

    private void SyncSourceTranslationState()
    {
        if (_sourceItem is not null
            && string.Equals(_sourceItem.TranslationSourceText, TranslationSourceText, StringComparison.Ordinal))
        {
            _sourceItem.SyncTranslationState(TranslatedText, TranslationModelName, IsTranslationExpanded);
        }
    }

    [ObservableProperty]
    public partial string StatsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Visibility ImagesVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial string? VideoSourceKey { get; set; }

    [ObservableProperty]
    public partial string VideoName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string VideoMimeType { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? VideoThumbnailPath { get; set; }

    [ObservableProperty]
    public partial Visibility VideoVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyReplies))]
    [NotifyPropertyChangedFor(nameof(EmptyRepliesVisibility))]
    [NotifyPropertyChangedFor(nameof(ShowReplies))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(ErrorVisibility))]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyReplies))]
    [NotifyPropertyChangedFor(nameof(EmptyRepliesVisibility))]
    [NotifyPropertyChangedFor(nameof(ReplyErrorVisibility))]
    public partial bool IsLoadingReplies { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyReplies))]
    [NotifyPropertyChangedFor(nameof(EmptyRepliesVisibility))]
    [NotifyPropertyChangedFor(nameof(ReplyErrorVisibility))]
    public partial bool HasReplyLoadError { get; set; }

    public Visibility ReplyErrorVisibility =>
        !IsLoadingReplies && HasReplyLoadError ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoadMoreRepliesVisibility))]
    public partial bool HasMoreReplies { get; set; }

    public Visibility LoadMoreRepliesVisibility => HasMoreReplies ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReply))]
    public partial string ReplyContent { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReply))]
    public partial bool IsReplying { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LikedVisibility))]
    [NotifyPropertyChangedFor(nameof(UnlikedVisibility))]
    public partial bool IsLiked { get; set; }

    public Visibility LikedVisibility => IsLiked ? Visibility.Visible : Visibility.Collapsed;

    public Visibility UnlikedVisibility => IsLiked ? Visibility.Collapsed : Visibility.Visible;

    [ObservableProperty]
    public partial bool IsBoosted { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BookmarkedVisibility))]
    [NotifyPropertyChangedFor(nameof(UnbookmarkedVisibility))]
    public partial bool IsBookmarked { get; set; }

    public Visibility BookmarkedVisibility => IsBookmarked ? Visibility.Visible : Visibility.Collapsed;

    public Visibility UnbookmarkedVisibility => IsBookmarked ? Visibility.Collapsed : Visibility.Visible;

    [ObservableProperty]
    public partial int Upvotes { get; set; }

    [ObservableProperty]
    public partial int BoostCount { get; set; }

    [ObservableProperty]
    public partial int RepliesCount { get; set; }

    [ObservableProperty]
    public partial string LikeButtonText { get; set; } = "赞";

    [ObservableProperty]
    public partial string BoostButtonText { get; set; } = "转发";

    [ObservableProperty]
    public partial string BookmarkButtonText { get; set; } = "收藏";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubscribedVisibility))]
    [NotifyPropertyChangedFor(nameof(UnsubscribedVisibility))]
    public partial bool IsPostSubscribed { get; set; }

    public Visibility SubscribedVisibility => IsPostSubscribed ? Visibility.Visible : Visibility.Collapsed;

    public Visibility UnsubscribedVisibility => IsPostSubscribed ? Visibility.Collapsed : Visibility.Visible;

    [ObservableProperty]
    public partial string SubscribeButtonText { get; set; } = "订阅帖";

    [ObservableProperty]
    public partial string AwardAmountText { get; set; } = "1";

    [ObservableProperty]
    public partial string AwardMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SponsorAmountText { get; set; } = "1";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AwardsSummaryVisibility))]
    public partial string AwardsSummary { get; set; } = string.Empty;

    public Visibility AwardsSummaryVisibility =>
        !string.IsNullOrWhiteSpace(AwardsSummary) ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MonetizeStatusVisibility))]
    public partial string MonetizeStatus { get; set; } = string.Empty;

    public Visibility MonetizeStatusVisibility =>
        !string.IsNullOrWhiteSpace(MonetizeStatus) ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    public partial string PostIdText { get; set; } = string.Empty;

    public RangeObservableCollection<SocialListItemViewModel> AwardItems { get; } = [];
    private bool _awardsLoaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyReplies))]
    [NotifyPropertyChangedFor(nameof(EmptyRepliesVisibility))]
    [NotifyPropertyChangedFor(nameof(ShowReplies))]
    public partial string RepliesHeader { get; set; } = "回复";

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public Visibility ErrorVisibility => HasError ? Visibility.Visible : Visibility.Collapsed;

    public bool IsEmptyReplies => !IsBusy && !IsLoadingReplies && !HasReplyLoadError && Replies.Count == 0;

    public Visibility EmptyRepliesVisibility => IsEmptyReplies ? Visibility.Visible : Visibility.Collapsed;

    public bool ShowReplies => Replies.Count > 0;

    public bool CanReply => !IsReplying && !string.IsNullOrWhiteSpace(ReplyContent) && _postId != Guid.Empty;

    /// <summary>
    /// Seed from feed row then refresh full detail + replies from API.
    /// </summary>
    public void Initialize(PostItemViewModel item)
    {
        BeginSession();
        _sourceItem = item;
        _postId = item.Id;
        ApplyHeader(item);
        _ = LoadAsync();
    }

    /// <summary>
    /// Cancel all in-flight detail/reply loads and drop media URL bindings so
    /// <c>GpuImage</c> releases CanvasBitmap leases on leave.
    /// </summary>
    public void Cleanup()
    {
        CancelSession();
        ReleaseMediaBindings();
        _sourceItem = null;
        IsBusy = false;
        IsTranslating = false;
        IsLoadingReplies = false;
        _busyAction = false;
        NotifyReplyUi();
    }

    private void SyncSourceItem()
    {
        _sourceItem?.SyncInteractionState(
            IsLiked,
            Upvotes,
            IsBookmarked,
            IsBoosted,
            BoostCount,
            RepliesCount);
    }

    private void BeginSession()
    {
        CancelSession();
        _sessionCts = new CancellationTokenSource();
    }

    private void CancelSession()
    {
        var cts = Interlocked.Exchange(ref _sessionCts, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    private CancellationToken SessionToken
        => _sessionCts?.Token ?? CancellationToken.None;

    /// <summary>
    /// Clear body images, avatar URL, and replies so bindings tear down GPU leases.
    /// </summary>
    private void ReleaseMediaBindings()
    {
        ImageUrls.Clear();
        ImagesVisibility = Visibility.Collapsed;
        Stickers.Clear();
        ForwardedStickers.Clear();
        OnPropertyChanged(nameof(StickersVisibility));
        OnPropertyChanged(nameof(ForwardedStickersVisibility));
        VideoSourceKey = null;
        VideoThumbnailPath = null;
        VideoVisibility = Visibility.Collapsed;
        AvatarUrl = null;

        foreach (var reply in Replies)
        {
            // Legacy slots (posts path keeps them null; still clear defensively).
            reply.AvatarImage = null;
            reply.FirstImage = null;
        }

        Replies.Clear();
        AwardItems.Clear();
        _awardsLoaded = false;
        _replyOffset = 0;
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadAsync()
    {
        if (IsBusy || IsLoadingReplies) return;
        if (_postId == Guid.Empty)
        {
            return;
        }

        var ct = SessionToken;
        try
        {
            IsBusy = true;
            ErrorMessage = null;
            Replies.Clear();
            _replyOffset = 0;
            ct.ThrowIfCancellationRequested();

            SnPost post;
            try
            {
                post = await _api.GetPostAsync(_postId, ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SolarApiException)
            {
                // Keep the seed media already on screen. Newly-created post
                // responses can be more useful than a failed detail refresh.
                await LoadRepliesInternalAsync(reset: true, ct).ConfigureAwait(true);
                return;
            }

            ct.ThrowIfCancellationRequested();
            ApplyPost(post);
            await Task.WhenAll(
                LoadSubscriptionStateAsync(ct),
                LoadRepliesInternalAsync(reset: true, ct)).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Left the page — do not toast or mutate further.
        }
        catch (SolarApiException ex)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            ErrorMessage = ex.Message;
            _toast.Error("加载帖子失败");
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            ErrorMessage = ex.Message;
            _toast.Error("加载帖子失败");
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsBusy = false;
                NotifyReplyUi();
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(ErrorVisibility));
            }
        }
    }

    [RelayCommand]
    private void OpenAuthorProfile()
    {
        var name = AuthorAccountName;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = PublisherName;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            _toast.Warning("无法打开资料：缺少用户名");
            return;
        }

        NavigateToUserProfile?.Invoke(
            this,
            new UserProfileNavArgs(name.TrimStart('@'), AuthorAccountId, AuthorName));
    }

    [RelayCommand(CanExecute = nameof(CanTogglePostSubscribe), FlowExceptionsToTaskScheduler = true)]
    private async Task TogglePostSubscribeAsync()
    {
        if (_busyAction || _subscriptionQueryInFlight || _postId == Guid.Empty)
        {
            return;
        }

        var ct = SessionToken;
        var writeEpoch = Interlocked.Increment(ref _subscriptionEpoch);
        _subscriptionWriteInFlight = true;
        try
        {
            _busyAction = true;
            NotifySubscribeCommand();
            if (IsPostSubscribed)
            {
                await _api.UnsubscribePostAsync(_postId, ct).ConfigureAwait(true);
                if (ct.IsCancellationRequested || writeEpoch != Volatile.Read(ref _subscriptionEpoch))
                {
                    return;
                }

                IsPostSubscribed = false;
                SubscribeButtonText = "订阅帖";
                _toast.Success("已取消帖子订阅");
            }
            else
            {
                await _api.SubscribePostAsync(_postId, ct).ConfigureAwait(true);
                if (ct.IsCancellationRequested || writeEpoch != Volatile.Read(ref _subscriptionEpoch))
                {
                    return;
                }

                IsPostSubscribed = true;
                SubscribeButtonText = "已订阅帖";
                _toast.Success("已订阅本帖更新");
            }

            Interlocked.Increment(ref _subscriptionEpoch);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error($"订阅失败:{FriendlySphereError(ex)}");
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error($"订阅失败:{ex.Message}");
            }
        }
        finally
        {
            _subscriptionWriteInFlight = false;
            _busyAction = false;
            NotifySubscribeCommand();
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task AwardPostAsync()
    {
        if (_busyAction || _postId == Guid.Empty)
        {
            return;
        }

        if (!SphereAmountParser.TryParsePositiveAmount(AwardAmountText, out var amount))
        {
            _toast.Warning("请填写有效打赏金额");
            return;
        }

        var ct = SessionToken;
        try
        {
            _busyAction = true;
            MonetizeStatus = "打赏中…";
            await _api.AwardPostAsync(_postId, new PostAwardRequest
            {
                Amount = amount,
                Attitude = 0,
                Message = string.IsNullOrWhiteSpace(AwardMessage) ? null : AwardMessage.Trim(),
            }, ct).ConfigureAwait(true);
            MonetizeStatus = $"已打赏 {amount:0.##}";
            _toast.Success("打赏成功");
            AwardMessage = string.Empty;
            await LoadAwardsPreviewAsync(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested)
            {
                MonetizeStatus = FriendlySphereError(ex);
                _toast.Error($"打赏失败:{FriendlySphereError(ex)}");
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                MonetizeStatus = ex.Message;
                _toast.Error($"打赏失败:{ex.Message}");
            }
        }
        finally
        {
            _busyAction = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SponsorPostAsync()
    {
        if (_busyAction || _postId == Guid.Empty)
        {
            return;
        }

        if (!SphereAmountParser.TryParsePositiveAmount(SponsorAmountText, out var amount))
        {
            _toast.Warning("请填写有效赞助金额");
            return;
        }

        var ct = SessionToken;
        try
        {
            _busyAction = true;
            MonetizeStatus = "赞助中…";
            await _api.SponsorPostAsync(_postId, new PostSponsorRequest { Amount = amount }, ct).ConfigureAwait(true);
            MonetizeStatus = $"已赞助 {amount:0.##}";
            _toast.Success("赞助成功");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested)
            {
                MonetizeStatus = FriendlySphereError(ex);
                _toast.Error($"赞助失败:{FriendlySphereError(ex)}");
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                MonetizeStatus = ex.Message;
                _toast.Error($"赞助失败:{ex.Message}");
            }
        }
        finally
        {
            _busyAction = false;
        }
    }

    private async Task LoadSubscriptionStateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var epoch = Volatile.Read(ref _subscriptionEpoch);
        var queryEpoch = Interlocked.Increment(ref _subscriptionQueryEpoch);
        _subscriptionQueryInFlight = true;
        NotifySubscribeCommand();
        try
        {
            var sub = await _api.GetPostSubscriptionAsync(_postId, cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (epoch != _subscriptionEpoch || _subscriptionWriteInFlight)
            {
                return;
            }

            IsPostSubscribed = sub is not null;
            SubscribeButtonText = IsPostSubscribed ? "已订阅帖" : "订阅帖";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SolarApiException)
        {
            if (cancellationToken.IsCancellationRequested || epoch != _subscriptionEpoch || _subscriptionWriteInFlight)
            {
                return;
            }

            IsPostSubscribed = false;
            SubscribeButtonText = "订阅帖";
        }
        finally
        {
            if (queryEpoch == Volatile.Read(ref _subscriptionQueryEpoch))
            {
                _subscriptionQueryInFlight = false;
                NotifySubscribeCommand();
            }
        }
    }

    public void EnsureAwardsLoaded()
    {
        if (_awardsLoaded || _postId == Guid.Empty)
        {
            return;
        }

        _awardsLoaded = true;
        _ = LoadAwardsPreviewSafeAsync(SessionToken);
    }

    private async Task LoadAwardsPreviewSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await LoadAwardsPreviewAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            _awardsLoaded = false;
        }
    }

    private async Task LoadAwardsPreviewAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var list = await _api
                .GetPostAwardsAsync(_postId, take: 10, cancellationToken: cancellationToken)
                .ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            var rows = new List<SocialListItemViewModel>(list.Count);
            foreach (var a in list)
            {
                rows.Add(new SocialListItemViewModel(
                    a.Id.ToString("D"),
                    $"金额 {a.Amount:0.##}",
                    a.Message ?? "",
                    a.CreatedAt?.ToLocalTime().ToString("g") ?? "",
                    a));
            }

            AwardItems.ReplaceAll(rows);
            _awardsLoaded = true;

            AwardsSummary = list.Count == 0
                ? "暂无打赏记录"
                : $"最近打赏 {list.Count} 条";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SolarApiException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                AwardsSummary = "打赏记录未加载";
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task RetryLoadRepliesAsync()
    {
        if (IsBusy || IsLoadingReplies || _postId == Guid.Empty)
        {
            return;
        }

        var ct = SessionToken;
        try
        {
            await LoadRepliesInternalAsync(reset: true, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error($"加载回复失败:{ex.Message}");
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                NotifyReplyUi();
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadMoreRepliesAsync()
    {
        if (IsBusy || IsLoadingReplies || !HasMoreReplies)
        {
            return;
        }

        var ct = SessionToken;
        try
        {
            IsLoadingReplies = true;
            await LoadRepliesInternalAsync(reset: false, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error($"加载回复失败:{ex.Message}");
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error($"加载回复失败:{ex.Message}");
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsLoadingReplies = false;
                NotifyReplyUi();
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SendReplyAsync()
    {
        var content = ReplyContent.Trim();
        if (content.Length == 0 || IsReplying || _postId == Guid.Empty)
        {
            return;
        }

        var ct = SessionToken;
        try
        {
            IsReplying = true;
            var pub = await ResolvePublisherNameAsync().ConfigureAwait(true);
            var request = new CreatePostRequest
            {
                Content = content,
                Visibility = 0,
                Type = 0,
                RepliedPostId = _postId,
            };

            var created = await _api.CreatePostAsync(request, pub, ct).ConfigureAwait(true);
            var createdReply = new PostItemViewModel(
                PostPrepPipeline.PrepareSingle(created),
                _imageLoader,
                bindCachedImages: false,
                isReplyItem: true);
            Replies.Insert(0, createdReply);
            _ = PostStickerHydrator.HydrateSingleAsync(_stickerResolver, createdReply, ct);
            ReplyContent = string.Empty;
            RepliesCount++;
            RepliesHeader = $"回复 ({RepliesCount})";
            RefreshStats();
            SyncSourceItem();
            _toast.Success("已回复");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error($"回复失败:{ex.Message}");
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error($"回复失败:{ex.Message}");
            }
        }
        finally
        {
            IsReplying = false;
            NotifyReplyUi();
            OnPropertyChanged(nameof(CanReply));
        }
    }

    private void NotifyReplyUi()
    {
        OnPropertyChanged(nameof(IsEmptyReplies));
        OnPropertyChanged(nameof(EmptyRepliesVisibility));
        OnPropertyChanged(nameof(ShowReplies));
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ToggleLikeAsync()
    {
        if (_busyAction || _postId == Guid.Empty)
        {
            return;
        }

        var ct = SessionToken;
        try
        {
            _busyAction = true;
            // Same symbol POST toggles: add → 200, remove → 204.
            var reaction = await _api.ReactToPostAsync(
                _postId,
                new PostReactionRequest
                {
                    Symbol = PostItemViewModel.DefaultLikeSymbol,
                    Attitude = (int)PostReactionAttitude.Positive,
                },
                ct).ConfigureAwait(true);

            if (reaction is null)
            {
                IsLiked = false;
                Upvotes = Math.Max(0, Upvotes - 1);
                LikeButtonText = Upvotes > 0 ? $"赞 {Upvotes}" : "赞";
                _toast.Success("已取消点赞");
            }
            else
            {
                IsLiked = true;
                Upvotes++;
                LikeButtonText = $"赞 {Upvotes}";
                _toast.Success("已点赞");
            }

            RefreshStats();
            SyncSourceItem();
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error($"点赞失败:{FriendlySphereError(ex)}");
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error($"点赞失败:{ex.Message}");
            }
        }
        finally
        {
            _busyAction = false;
        }
    }

    /// <summary>
    /// Quote-forward: POST /sphere/posts with <c>forwarded_post_id</c>
    /// (same as Solian "forward", not ActivityPub boost).
    /// </summary>
    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ForwardAsync()
    {
        if (_busyAction || _postId == Guid.Empty)
        {
            return;
        }

        var ct = SessionToken;
        try
        {
            _busyAction = true;

            var pub = await ResolvePublisherNameAsync().ConfigureAwait(true);
            var request = new CreatePostRequest
            {
                // Empty body is allowed when Attachments is omitted (server only rejects empty+[]).
                Content = null,
                Visibility = 0,
                Type = 0,
                ForwardedPostId = _postId,
            };

            await _api.CreatePostAsync(request, pub, ct).ConfigureAwait(true);

            IsBoosted = true;
            BoostCount++;
            BoostButtonText = "已转发";
            RefreshStats();
            SyncSourceItem();
            _toast.Success("已发布引用帖");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            // Some deployments require non-empty content even with a forward target.
            if (IsContentRequiredError(ex))
            {
                try
                {
                    var pub = await ResolvePublisherNameAsync().ConfigureAwait(true);
                    await _api.CreatePostAsync(
                        new CreatePostRequest
                        {
                            Content = "转发",
                            Visibility = 0,
                            Type = 0,
                            ForwardedPostId = _postId,
                        },
                        pub,
                        ct).ConfigureAwait(true);

                    IsBoosted = true;
                    BoostCount++;
                    BoostButtonText = "已转发";
                    RefreshStats();
                    SyncSourceItem();
                    _toast.Success("已发布引用帖");
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (SolarApiException retryEx)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _toast.Error($"转发失败:{FriendlySphereError(retryEx)}");
                    }

                    return;
                }
                catch (Exception retryEx)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _toast.Error($"转发失败:{retryEx.Message}");
                    }

                    return;
                }
            }

            _toast.Error($"转发失败:{FriendlySphereError(ex)}");
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error($"转发失败:{ex.Message}");
            }
        }
        finally
        {
            _busyAction = false;
        }
    }

    private static bool IsContentRequiredError(SolarApiException ex)
    {
        var body = ex.ResponseBody ?? string.Empty;
        var msg = ex.ApiMessage ?? ex.Message ?? string.Empty;
        return body.Contains("POST_CONTENT_REQUIRED", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("Content is required", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Map known Sphere error codes to short Chinese hints.</summary>
    private static string FriendlySphereError(SolarApiException ex)
    {
        var body = ex.ResponseBody ?? string.Empty;
        var code = string.Empty;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    code = c.GetString() ?? string.Empty;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // ignore
            }
        }

        return code switch
        {
            "POST_REACTION_SUBSCRIPTION_REQUIRED" => "自定义反应需要订阅；已改用默认 thumb_up",
            "POST_CONTENT_REQUIRED" => "内容不能为空",
            "POST_FORWARD_TARGET_NOT_FOUND" => "被转发的帖子不存在",
            "POST_FORWARD_BLOCKED" => "无法转发：双方存在屏蔽关系",
            "PUBLISHER_NOT_FOUND" => "需要先创建发布者（Publisher）才能转发",
            "POST_REACTION_BLOCKED" => "无法点赞：双方存在屏蔽关系",
            _ => ex.ApiMessage ?? ex.Message,
        };
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ToggleBookmarkAsync()
    {
        if (_busyAction || _postId == Guid.Empty)
        {
            return;
        }

        var ct = SessionToken;
        try
        {
            _busyAction = true;
            if (IsBookmarked)
            {
                await _api.UnbookmarkPostAsync(_postId, ct).ConfigureAwait(true);
                IsBookmarked = false;
                BookmarkButtonText = "收藏";
                SyncSourceItem();
                _toast.Success("已取消收藏");
            }
            else
            {
                await _api.BookmarkPostAsync(_postId, ct).ConfigureAwait(true);
                IsBookmarked = true;
                BookmarkButtonText = "已收藏";
                SyncSourceItem();
                _toast.Success("已收藏");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error($"收藏失败:{FriendlySphereError(ex)}");
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _toast.Error($"收藏失败:{ex.Message}");
            }
        }
        finally
        {
            _busyAction = false;
        }
    }

    private async Task LoadRepliesInternalAsync(bool reset, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        HasReplyLoadError = false;
        if (reset)
        {
            Replies.Clear();
            _replyOffset = 0;
        }

        // The Sphere replies endpoint currently returns 500 for some empty
        // threads. A known zero count does not need a network request.
        if (reset && RepliesCount <= 0)
        {
            HasMoreReplies = false;
            RepliesHeader = "回复";
            IsLoadingReplies = false;
            return;
        }

        IsLoadingReplies = true;
        try
        {
            var list = await _api
                .GetPostRepliesAsync(_postId, _replyOffset, ReplyPageSize, cancellationToken)
                .ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();

            // The replies route should only return posts belonging to this
            // thread, but some deployments have returned regular timeline
            // posts in the same envelope. Keep only items that carry reply
            // linkage so a top-level post cannot appear as a comment.
            var hasReplyLinkage = list.Any(reply =>
                reply.RepliedPostId is not null || reply.RepliedPost is not null);
            var replies = hasReplyLinkage
                ? list.Where(reply => reply.RepliedPostId is not null || reply.RepliedPost is not null).ToList()
                : list;
            var prepared = await PostPrepPipeline.PrepareFeedBatchAsync(
                replies,
                existingIds: null,
                maxCount: ReplyPageSize,
                topLevelOnly: false,
                requireNonEmptyId: false,
                takeTailWhenOverMax: false,
                priority: WorkPriority.High,
                cancellationToken: cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();

            var built = new List<PostItemViewModel>(prepared.Count);
            foreach (var data in prepared)
            {
                built.Add(new PostItemViewModel(data, isReplyItem: true)
                {
                    Depth = GetReplyDepth(data.Post),
                });
            }

            if (reset && Replies.Count == 0)
            {
                Replies.ReplaceAll(built);
            }
            else if (built.Count > 0)
            {
                Replies.AddRange(built);
            }

            _ = PostStickerHydrator.HydrateAsync(_stickerResolver, built, cancellationToken);

            // Advance by the server page size, including discarded malformed
            // items, so a bad record cannot make pagination loop forever.
            _replyOffset += list.Count;
            HasMoreReplies = list.Count >= ReplyPageSize && Replies.Count < MaxReplies;
            RepliesHeader = RepliesCount > 0 ? $"回复 ({RepliesCount})" : "回复";
        }
        catch (SolarApiException)
        {
            // Reply loading is secondary content. Do not replace a valid post
            // (including its media) with a page-level error.
            HasMoreReplies = false;
            HasReplyLoadError = true;
            RepliesHeader = Replies.Count > 0
                ? $"回复 ({RepliesCount})"
                : "回复（暂时无法加载）";
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                IsLoadingReplies = false;
            }
        }
    }

    private static int GetReplyDepth(SnPost reply)
    {
        var depth = 0;
        var current = reply.RepliedPost;
        while (current is not null && depth < 6)
        {
            depth++;
            current = current.RepliedPost;
        }

        return depth;
    }

    private void ApplyHeader(PostItemViewModel item)
    {
        AuthorName = item.AuthorName;
        OnPropertyChanged(nameof(Initials));
        AuthorHandle = item.AuthorHandle;
        AuthorAccountName = item.AuthorAccountName;
        AuthorAccountId = item.AuthorAccountId;
        PublisherName = item.PublisherName;
        OnPropertyChanged(nameof(CanOpenAuthorProfile));
        AvatarUrl = item.AvatarUrl;
        Title = item.Title;
        TitleVisibility = item.TitleVisibility;
        ContentText = item.ContentText;
        OnPropertyChanged(nameof(HasCopyableContent));
        StatsText = item.StatsText;
        Upvotes = item.Upvotes;
        BoostCount = item.BoostCount;
        RepliesCount = item.RepliesCount;
        IsLiked = item.IsLiked;
        IsBookmarked = item.IsBookmarked;
        IsBoosted = item.IsBoosted;
        LikeButtonText = Upvotes > 0 ? $"赞 {Upvotes}" : "赞";
        BoostButtonText = BoostCount > 0 ? $"转发 {BoostCount}" : "转发";
        BookmarkButtonText = IsBookmarked ? "已收藏" : "收藏";
        RepliesHeader = RepliesCount > 0 ? $"回复 ({RepliesCount})" : "回复";
        PostIdText = item.Id.ToString("D");

        var time = item.Post.PublishedAt ?? item.Post.CreatedAt;
        TimeText = time?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? item.TimeText;

        if (!string.IsNullOrWhiteSpace(item.ForwardedText))
        {
            ForwardedAuthor = item.ForwardedAuthor;
            ForwardedContent = item.ForwardedContent;
            ForwardedText = item.ForwardedText;
            ForwardedVisibility = Visibility.Visible;
        }
        else
        {
            ForwardedAuthor = string.Empty;
            ForwardedContent = string.Empty;
            ForwardedText = string.Empty;
            ForwardedVisibility = Visibility.Collapsed;
        }

        SetImageUrls(PreferDetailUrls(item));
        SetVideo(item.VideoSourceKey, item.VideoName, item.VideoMimeType);
        PopulateDetailStickersFromItem(item);
        _ = ResolveMainPostStickersAsync(SessionToken);

        _isAiConfigured = _translator.IsConfigured;
        IsTranslatableEnglish = item.IsTranslatableEnglish;
        TranslationSourceText = item.TranslationSourceText;
        IsTranslating = false;
        TranslationError = null;
        if (item.HasTranslation)
        {
            TranslatedText = item.TranslatedText;
            TranslationModelName = item.TranslationModelName;
            IsTranslationExpanded = item.IsTranslationExpanded;
        }
        else if (IsTranslatableEnglish
                 && _translator.TryGetCached(TranslationSourceText, out var cached)
                 && cached.Ok
                 && !string.IsNullOrWhiteSpace(cached.Text))
        {
            TranslatedText = cached.Text;
            TranslationModelName = cached.ModelName;
            IsTranslationExpanded = false;
        }
        else
        {
            TranslatedText = string.Empty;
            TranslationModelName = null;
            IsTranslationExpanded = false;
        }

        NotifyTranslationUi();
    }

    private void ApplyPost(SnPost post)
    {
        var publisher = post.Publisher;
        AuthorName = publisher?.Nick ?? publisher?.Name ?? AuthorName;
        OnPropertyChanged(nameof(Initials));
        AuthorHandle = string.IsNullOrWhiteSpace(publisher?.Name) ? AuthorHandle : $"@{publisher.Name}";
        PublisherName = publisher?.Name ?? PublisherName;
        AuthorAccountName = publisher?.Account?.Name ?? AuthorAccountName;
        AuthorAccountId = publisher?.AccountId ?? publisher?.Account?.Id ?? AuthorAccountId;
        OnPropertyChanged(nameof(CanOpenAuthorProfile));
        Title = post.Title?.Trim() ?? string.Empty;
        TitleVisibility = string.IsNullOrWhiteSpace(Title) ? Visibility.Collapsed : Visibility.Visible;
        var rawContent = PostPresentationRules.NormalizeContent(post.Content, post.Description);
        var stickerPlaceholders = MessageTextScanner.ExtractStickerPlaceholders(rawContent);
        ContentText = stickerPlaceholders.Count > 0
            ? MessageTextScanner.StripStickerPlaceholders(rawContent).Trim()
            : rawContent;
        OnPropertyChanged(nameof(HasCopyableContent));

        var time = post.PublishedAt ?? post.CreatedAt;
        TimeText = time?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? TimeText;

        IReadOnlyList<string> forwardedStickerPlaceholders = [];
        if (post.ForwardedPost is { } forwarded)
        {
            var fwdAuthor = forwarded.Publisher?.Nick ?? forwarded.Publisher?.Name ?? "未知";
            var fwdRawContent = PostPresentationRules.NormalizeContent(forwarded.Content, forwarded.Description);
            var fwdStickers = MessageTextScanner.ExtractStickerPlaceholders(fwdRawContent);
            if (fwdStickers.Count > 0)
            {
                forwardedStickerPlaceholders = fwdStickers;
            }

            var fwdContent = fwdStickers.Count > 0
                ? MessageTextScanner.StripStickerPlaceholders(fwdRawContent).Trim()
                : fwdRawContent;
            var fullFwdText = PostTranslationRules.CombineTitleAndBody(forwarded.Title, fwdContent);
            ForwardedAuthor = fwdAuthor;
            ForwardedContent = fwdContent;
            ForwardedText = !string.IsNullOrEmpty(fwdContent)
                ? $"转发自 {fwdAuthor}：{fwdContent}"
                : fwdStickers.Count > 0
                    ? $"转发自 {fwdAuthor}：[贴纸]"
                    : $"转发自 {fwdAuthor}";
            ForwardedVisibility = Visibility.Visible;
            UpdateDetailTranslationSource(post.Language, fullFwdText);
        }
        else
        {
            ForwardedAuthor = string.Empty;
            ForwardedContent = string.Empty;
            ForwardedText = string.Empty;
            ForwardedVisibility = Visibility.Collapsed;
            UpdateDetailTranslationSource(post.Language, string.Empty);
        }

        Upvotes = post.Upvotes;
        BoostCount = post.BoostCount;
        RepliesCount = post.RepliesCount;
        IsBookmarked = post.IsBookmarked;
        IsLiked = post.ReactionsMade is { Count: > 0 } && post.ReactionsMade.Any(kv => kv.Value)
                  || post.ReactionsMade?.GetValueOrDefault(PostItemViewModel.DefaultLikeSymbol) == true;

        LikeButtonText = Upvotes > 0 ? $"赞 {Upvotes}" : "赞";
        BoostButtonText = BoostCount > 0 ? $"转发 {BoostCount}" : "转发";
        BookmarkButtonText = IsBookmarked ? "已收藏" : "收藏";
        RepliesHeader = RepliesCount > 0 ? $"回复 ({RepliesCount})" : "回复";
        PostIdText = post.Id.ToString("D");
        RefreshStats();
        SyncSourceItem();

        AvatarUrl = CloudFileUrlHelper.Resolve(publisher?.Picture)
            ?? CloudFileUrlHelper.Resolve(publisher?.Account?.Profile?.Picture)
            ?? AvatarUrl;

        var imageUrls = (post.Attachments ?? [])
            .Where(CloudFileUrlHelper.IsLikelyImage)
            .Select(CloudFileUrlHelper.Resolve)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Cast<string>()
            .ToList();
        // Preserve seed media if a partially-expanded detail payload only
        // contains opaque attachment references.
        if (imageUrls.Count > 0 || post.Attachments is null or { Count: 0 })
        {
            SetImageUrls(imageUrls);
        }
        var video = (post.Attachments ?? []).FirstOrDefault(CloudFileUrlHelper.IsLikelyVideo);
        SetVideo(
            video is null ? null : CloudFileUrlHelper.ResolveFileId(video) ?? CloudFileUrlHelper.Resolve(video),
            video?.Name,
            video?.MimeType);

        var isStickerOnly = stickerPlaceholders.Count > 0
            && string.IsNullOrWhiteSpace(ContentText)
            && ImageUrls.Count == 0
            && string.IsNullOrWhiteSpace(VideoSourceKey);
        PopulateDetailStickers(stickerPlaceholders, forwardedStickerPlaceholders, isStickerOnly);
        _ = ResolveMainPostStickersAsync(SessionToken);
    }

    private void PopulateDetailStickersFromItem(PostItemViewModel item)
    {
        var primarySide = item.IsStickerOnly && item.StickerPlaceholders.Count <= 1 ? 156.0 : 84.0;
        Stickers.ReplaceAll(CloneOrCreateDetailStickerSlots(item.StickerPlaceholders, item.Stickers, primarySide));
        ForwardedStickers.ReplaceAll(CloneOrCreateDetailStickerSlots(item.ForwardedStickerPlaceholders, item.ForwardedStickers, 60.0));
        OnPropertyChanged(nameof(StickersVisibility));
        OnPropertyChanged(nameof(ForwardedStickersVisibility));
    }

    private void PopulateDetailStickers(
        IReadOnlyList<string> placeholders,
        IReadOnlyList<string> forwardedPlaceholders,
        bool isStickerOnly)
    {
        var primarySide = isStickerOnly && placeholders.Count <= 1 ? 156.0 : 84.0;
        Stickers.ReplaceAll(CloneOrCreateDetailStickerSlots(placeholders, Stickers, primarySide));
        ForwardedStickers.ReplaceAll(CloneOrCreateDetailStickerSlots(forwardedPlaceholders, ForwardedStickers, 60.0));
        OnPropertyChanged(nameof(StickersVisibility));
        OnPropertyChanged(nameof(ForwardedStickersVisibility));
    }

    private static List<MessageStickerViewModel> CloneOrCreateDetailStickerSlots(
        IReadOnlyList<string> placeholders,
        IReadOnlyList<MessageStickerViewModel> existing,
        double maxSide)
    {
        if (placeholders.Count == 0)
        {
            return [];
        }

        var count = Math.Min(placeholders.Count, PostItemViewModel.MaxVisibleStickers);
        var list = new List<MessageStickerViewModel>(count);
        for (var i = 0; i < count; i++)
        {
            var ph = placeholders[i];
            string? fileId = null;
            string? title = null;

            for (var j = 0; j < existing.Count; j++)
            {
                if (string.Equals(existing[j].Placeholder, ph, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(existing[j].FileId))
                {
                    fileId = existing[j].FileId;
                    title = existing[j].Title;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(fileId) && StickerLookupCache.TryGet(ph, out var cached))
            {
                fileId = cached.FileId;
                title = cached.Title;
            }

            list.Add(new MessageStickerViewModel(ph, fileId, maxSide, title));
        }

        return list;
    }

    private async Task ResolveMainPostStickersAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        List<string>? missing = null;
        for (var i = 0; i < Stickers.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(Stickers[i].FileId))
            {
                missing ??= [];
                missing.Add(Stickers[i].Placeholder);
            }
        }

        for (var i = 0; i < ForwardedStickers.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(ForwardedStickers[i].FileId))
            {
                missing ??= [];
                missing.Add(ForwardedStickers[i].Placeholder);
            }
        }

        if (missing is null || missing.Count == 0)
        {
            return;
        }

        try
        {
            var resolved = await _stickerResolver.ResolveAsync(missing, cancellationToken).ConfigureAwait(false);
            if (resolved.Count == 0 || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            void Apply()
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                ApplyResolvedToCollection(Stickers, resolved);
                ApplyResolvedToCollection(ForwardedStickers, resolved);
                _sourceItem?.ApplyResolvedStickers(resolved);
            }

            if (App.DispatcherQueue is { } dq)
            {
                await UiDispatcher.RunAsync(dq, Apply).ConfigureAwait(false);
            }
            else
            {
                Apply();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void ApplyResolvedToCollection(
        IReadOnlyList<MessageStickerViewModel> slots,
        IReadOnlyDictionary<string, ResolvedStickerInfo> resolved)
    {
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

    private void UpdateDetailTranslationSource(string? languageHint, string fullForwardedText)
    {
        _isAiConfigured = _translator.IsConfigured;
        var nextSource = PostTranslationRules.BuildTranslationSourceText(
            Title,
            ContentText,
            ForwardedAuthor,
            fullForwardedText,
            languageHint);
        var sourceChanged = !string.Equals(nextSource, TranslationSourceText, StringComparison.Ordinal);
        TranslationSourceText = nextSource;
        IsTranslatableEnglish = nextSource.Length > 0;

        if (sourceChanged && !IsTranslating)
        {
            TranslationError = null;
            if (IsTranslatableEnglish
                && _translator.TryGetCached(nextSource, out var cached)
                && cached.Ok
                && !string.IsNullOrWhiteSpace(cached.Text))
            {
                TranslatedText = cached.Text;
                TranslationModelName = cached.ModelName;
            }
            else
            {
                TranslatedText = string.Empty;
                TranslationModelName = null;
                IsTranslationExpanded = false;
            }
        }

        NotifyTranslationUi();
    }

    private void RefreshStats()
    {
        StatsText = $"回复 {RepliesCount} · 转发 {BoostCount} · 赞 {Upvotes}";
    }

    private void SetImageUrls(IReadOnlyList<string> urls)
    {
        if (!ImageUrls.SequenceEqual(urls, StringComparer.Ordinal))
        {
            ImageUrls.ReplaceAll(urls);
        }

        ImagesVisibility = ImageUrls.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetVideo(string? source, string? name, string? mimeType)
    {
        VideoSourceKey = source;
        VideoName = string.IsNullOrWhiteSpace(name) ? "视频" : name;
        VideoMimeType = mimeType ?? string.Empty;
        VideoThumbnailPath = null;
        VideoVisibility = string.IsNullOrWhiteSpace(source) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static List<string> PreferDetailUrls(PostItemViewModel item)
    {
        if (item.FullImageUrls.Count > 0)
        {
            return item.FullImageUrls;
        }

        return item.ImageUrls;
    }

    private async Task<string?> ResolvePublisherNameAsync()
    {
        var accountId = _auth.CurrentAccount?.Id ?? Guid.Empty;
        if (accountId == Guid.Empty)
        {
            return null;
        }

        if (_publisherAccountId != accountId)
        {
            _publisherAccountId = accountId;
            _publisherResolved = false;
            _publisherName = null;
        }

        if (_publisherResolved)
        {
            return _publisherName;
        }

        try
        {
            var publishers = await _api.GetAccountPublishersAsync(accountId, SessionToken).ConfigureAwait(true);
            _publisherName = publishers.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Name))?.Name;
            _publisherResolved = true;
        }
        catch (SolarApiException ex)
        {
            if (ex.StatusCode is System.Net.HttpStatusCode.NotFound)
            {
                _publisherName = null;
                _publisherResolved = true;
            }
            // Leave _publisherResolved = false on transient errors so later attempts retry.
        }

        return _publisherName;
    }
}
