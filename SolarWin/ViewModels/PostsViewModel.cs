using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

public partial class PostsViewModel : ObservableObject
{
    /// <summary>Fetch at least 40 posts per page (user request).</summary>
    private const int PageSize = 48;

    /// <summary>In-memory feed window — drop oldest when LoadMore grows past this (memory review #14).</summary>
    private const int MaxFeedItems = 120;
    public const int MaxPendingAttachments = 9;
    private const long MaxPostImageBytes = 25L * 1024 * 1024;
    private const long MaxPostVideoBytes = 512L * 1024 * 1024;

    private readonly ISolarApiClient _api;
    private readonly IToastService _toast;
    private readonly DysonFileImageLoader _imageLoader;
    private readonly IAuthService _auth;
    private readonly IPostTranslationService _translator;
    private readonly IStickerResolverService _stickerResolver;
    private readonly List<(StickerPack Pack, List<SnSticker> Stickers)> _postStickerPackCache = [];

    private int _accountVersion;
    private int _loadGeneration;
    private CancellationTokenSource? _loadCts;
    private int _offset;
    private bool _usingTimeline = true;
    private string? _publisherName;
    private bool _publisherResolved;
    private bool _allowFeedModeReload;
    private bool _postStickerPacksLoaded;
    private readonly AuthSessionGate _session;
    private Guid? _accountId;
    private long _sessionVersion;
    private readonly Dictionary<int, PostFeedWindow> _tabs = [];
    private PostFeedWindow _window = new();
    private string? _cachedQuery;
    private PostFeedWindow? _searchWindow;
    internal Func<PostFeedAnchor>? CaptureViewport { get; set; }
    internal Action<PostFeedAnchor>? RestoreViewport { get; set; }
    internal PostFeedAnchor Anchor { get => _window.Anchor; set => _window.Anchor = value; }
    internal bool NeedsInitialLoad => !IsBusy && !IsLoadingMore && !_window.IsFresh
        && (_window.LoadedAt == 0 || Anchor.Offset < 1 && _window.Offset <= PageSize);

    public PostsViewModel(
        ISolarApiClient api,
        IToastService toast,
        DysonFileImageLoader imageLoader,
        IAuthService auth,
        AuthSessionGate session,
        IPostTranslationService translator,
        IStickerResolverService stickerResolver)
    {
        _api = api;
        _toast = toast;
        _imageLoader = imageLoader;
        _auth = auth;
        _session = session;
        _translator = translator;
        _stickerResolver = stickerResolver;
        AppSettings.AiConfigurationChanged += (_, _) =>
        {
            var dq = App.DispatcherQueue;
            if (dq is not null)
            {
                dq.TryEnqueue(RefreshAiAvailability);
            }
            else
            {
                RefreshAiAvailability();
            }
        };
        _accountId = auth.CurrentAccount?.Id;
        _sessionVersion = session.Version;
        _tabs[0] = _window;
        _auth.AuthenticationStateChanged += (_, _) =>
        {
            var account = _auth.CurrentAccount?.Id;
            if (_auth.IsAuthenticated && _accountId == account && _sessionVersion == _session.Version) return;
            _accountId = account;
            _sessionVersion = _session.Version;
            ++_accountVersion;
            ++_loadGeneration;
            CancelActiveLoad();
            _tabs.Clear();
            _tabs[FeedModeIndex] = _window = new();
            _cachedQuery = null;
            _searchWindow = null;
            _usingTimeline = FeedModeIndex == 0;
            Items.Clear();
            _window.NotifyClearOrReplace();
            PendingAttachments.Clear();
            PostStickerItems.Clear();
            PostStickerPacks.Clear();
            _postStickerPackCache.Clear();
            _postStickerPacksLoaded = false;
            _publisherResolved = false;
            _publisherName = null;
            _offset = 0;
            NewPostTitle = string.Empty;
            NewPostContent = string.Empty;
            SearchQuery = string.Empty;
            ActiveSearchQuery = string.Empty;
            ErrorMessage = null;
            StatusText = string.Empty;
            IsBusy = IsLoadingMore = IsPosting = IsUploadingImage = IsPostStickerLoading = false;
            UploadProgress = 0;
            HasMore = true;
            NotifyComposer();
            NotifyFeedUiState();
        };
    }

    public RangeObservableCollection<PostItemViewModel> Items { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowContent))]
    [NotifyPropertyChangedFor(nameof(ShowFullPageLoading))]
    [NotifyPropertyChangedFor(nameof(ShowFullPageError))]
    [NotifyPropertyChangedFor(nameof(ShowInlineError))]
    [NotifyPropertyChangedFor(nameof(ShowToolbarBusy))]
    [NotifyPropertyChangedFor(nameof(CanRefresh))]
    [NotifyPropertyChangedFor(nameof(LoadMoreVisibility))]
    [NotifyPropertyChangedFor(nameof(EndOfFeedVisibility))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(ShowContent))]
    [NotifyPropertyChangedFor(nameof(ShowFullPageError))]
    [NotifyPropertyChangedFor(nameof(ShowInlineError))]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoadMoreVisibility))]
    [NotifyPropertyChangedFor(nameof(EndOfFeedVisibility))]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoadMoreVisibility))]
    [NotifyPropertyChangedFor(nameof(EndOfFeedVisibility))]
    public partial bool HasMore { get; set; } = true;

    public Visibility LoadMoreVisibility => HasMore && Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility EndOfFeedVisibility =>
        !IsBusy && !IsLoadingMore && !HasMore && Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveSearch))]
    [NotifyPropertyChangedFor(nameof(SearchBannerVisibility))]
    [NotifyPropertyChangedFor(nameof(ActiveSearchSummary))]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    public partial string ActiveSearchQuery { get; set; } = string.Empty;

    public bool HasActiveSearch => !string.IsNullOrWhiteSpace(ActiveSearchQuery);

    public Visibility SearchBannerVisibility => HasActiveSearch ? Visibility.Visible : Visibility.Collapsed;

    public string ActiveSearchSummary => HasActiveSearch ? $"搜索 “{ActiveSearchQuery}”" : string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComposerDraft))]
    public partial string NewPostTitle { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPost))]
    [NotifyPropertyChangedFor(nameof(HasComposerDraft))]
    [NotifyPropertyChangedFor(nameof(ComposerCounterText))]
    public partial string NewPostContent { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPost))]
    [NotifyPropertyChangedFor(nameof(IsComposerEnabled))]
    [NotifyPropertyChangedFor(nameof(CanAddAttachments))]
    public partial bool IsPosting { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPost))]
    [NotifyPropertyChangedFor(nameof(IsComposerEnabled))]
    [NotifyPropertyChangedFor(nameof(CanAddAttachments))]
    [NotifyPropertyChangedFor(nameof(UploadProgressVisibility))]
    public partial bool IsUploadingImage { get; set; }

    [ObservableProperty]
    public partial double UploadProgress { get; set; }

    /// <summary>Pending cloud file ids for the compose box (Drive upload → post attachments).</summary>
    public ObservableCollection<PendingPostAttachment> PendingAttachments { get; } = [];

    public ObservableCollection<StickerPackTabItem> PostStickerPacks { get; } = [];

    public ObservableCollection<StickerPickItem> PostStickerItems { get; } = [];

    [ObservableProperty]
    public partial bool IsPostStickerLoading { get; set; }

    [ObservableProperty]
    public partial string PostStickerStatus { get; set; } = "打开贴纸选择器后加载我的贴纸包";

    [ObservableProperty]
    public partial int SelectedPostStickerPackIndex { get; set; } = -1;

    /// <summary>0 = timeline (home), 1 = public posts, 2 = bookmarked posts.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    public partial int FeedModeIndex { get; set; }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool IsEmpty => !IsBusy && !HasError && Items.Count == 0;

    public bool ShowContent => !IsBusy && !HasError && Items.Count > 0;

    public bool ShowFullPageLoading => IsBusy && Items.Count == 0;

    public bool ShowFullPageError => !IsBusy && HasError && Items.Count == 0;

    public bool ShowInlineError => !IsBusy && HasError && Items.Count > 0;

    public bool ShowToolbarBusy => IsBusy && Items.Count > 0;

    public bool CanRefresh => !IsBusy;

    public string EmptyMessage => HasActiveSearch
        ? $"没有找到与 “{ActiveSearchQuery}” 相关的帖子"
        : FeedModeIndex == 2
            ? "还没有收藏任何帖子"
            : "暂无帖子";

    public bool CanPost =>
        !IsPosting
        && !IsUploadingImage
        && (!string.IsNullOrWhiteSpace(NewPostContent) || PendingAttachments.Count > 0);

    public bool HasComposerDraft =>
        !string.IsNullOrWhiteSpace(NewPostTitle)
        || !string.IsNullOrWhiteSpace(NewPostContent)
        || PendingAttachments.Count > 0;

    public string ComposerCounterText => NewPostContent.Length > 0 ? $"{NewPostContent.Length} 字" : string.Empty;

    public string PendingAttachmentSummary =>
        PendingAttachments.Count > 0 ? $"附件 {PendingAttachments.Count}/{MaxPendingAttachments}" : string.Empty;

    public Visibility PendingAttachmentSummaryVisibility =>
        PendingAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public bool IsComposerEnabled => !IsPosting && !IsUploadingImage;

    public bool CanAddAttachments => IsComposerEnabled && PendingAttachments.Count < MaxPendingAttachments;

    partial void OnSelectedPostStickerPackIndexChanged(int value)
    {
        ShowPostStickerPack(value);
    }

    public async Task EnsurePostStickerPickerLoadedAsync()
    {
        var accountVersion = _accountVersion;
        if (_postStickerPacksLoaded || IsPostStickerLoading)
        {
            return;
        }

        try
        {
            IsPostStickerLoading = true;
            PostStickerStatus = "正在加载我的贴纸包…";
            var ownerships = await ForAccountAsync(_api.GetMyStickerPacksAsync(), accountVersion).ConfigureAwait(true);

            _postStickerPackCache.Clear();
            PostStickerPacks.Clear();
            PostStickerItems.Clear();

            foreach (var ownership in ownerships.OrderBy(item => item.Order))
            {
                var pack = ownership.Pack;
                if (pack is null || pack.Id == Guid.Empty)
                {
                    if (ownership.PackId == Guid.Empty)
                    {
                        continue;
                    }

                    pack = new StickerPack { Id = ownership.PackId, Name = "贴纸包" };
                }

                List<SnSticker> stickers;
                if (pack.Stickers is { Count: > 0 })
                {
                    stickers = pack.Stickers;
                }
                else
                {
                    try
                    {
                        stickers = await ForAccountAsync(_api.GetStickerPackContentAsync(pack.Id), accountVersion).ConfigureAwait(true);
                    }
                    catch (SolarApiException) when (accountVersion == _accountVersion)
                    {
                        stickers = [];
                    }
                }

                if (stickers.Count == 0)
                {
                    continue;
                }

                _postStickerPackCache.Add((pack, stickers));
                _stickerResolver.RememberPack(pack, stickers);
                PostStickerPacks.Add(new StickerPackTabItem
                {
                    PackId = pack.Id,
                    Prefix = pack.Prefix ?? string.Empty,
                    Title = pack.Name ?? pack.Prefix ?? "贴纸包",
                });
            }

            _postStickerPacksLoaded = true;
            if (PostStickerPacks.Count == 0)
            {
                SelectedPostStickerPackIndex = -1;
                PostStickerStatus = "暂无可用贴纸包，请先在探索页添加";
                return;
            }

            SelectedPostStickerPackIndex = 0;
            ShowPostStickerPack(0);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex) when (accountVersion == _accountVersion)
        {
            PostStickerStatus = ex.ApiMessage ?? ex.Message;
            _toast.Error("贴纸加载失败：" + (ex.ApiMessage ?? ex.Message));
        }
        catch (Exception ex) when (accountVersion == _accountVersion)
        {
            PostStickerStatus = ex.Message;
            _toast.Error("贴纸加载失败");
        }
        catch (Exception) when (accountVersion != _accountVersion) { }
        finally
        {
            if (accountVersion == _accountVersion)
            {
                IsPostStickerLoading = false;
            }
        }
    }

    private void ShowPostStickerPack(int index)
    {
        if (index < 0 || index >= _postStickerPackCache.Count)
        {
            PostStickerItems.Clear();
            return;
        }

        var (pack, stickers) = _postStickerPackCache[index];
        PostStickerItems.Clear();
        foreach (var sticker in stickers.OrderBy(item => item.Order).ThenBy(item => item.Name))
        {
            var fileId = CloudFileUrlHelper.ResolveFileId(sticker.Image)
                ?? CloudFileUrlHelper.Resolve(sticker.Image);
            if (string.IsNullOrWhiteSpace(fileId))
            {
                continue;
            }

            PostStickerItems.Add(new StickerPickItem
            {
                PackPrefix = pack.Prefix ?? string.Empty,
                Slug = sticker.Slug ?? sticker.Id.ToString("N")[..8],
                Title = sticker.Name ?? sticker.Slug ?? "贴纸",
                Mode = sticker.Mode,
                ImageFileId = fileId,
            });
        }

        PostStickerStatus = PostStickerItems.Count > 0
            ? $"{pack.Name ?? pack.Prefix ?? "贴纸包"} · {PostStickerItems.Count} 张"
            : "该贴纸包没有可用图片";
    }

    public bool AddPostSticker(StickerPickItem? item)
    {
        if (item is null)
        {
            _toast.Warning("贴纸不可用");
            return false;
        }

        var prefix = item.PackPrefix?.Trim() ?? string.Empty;
        var slug = item.Slug?.Trim() ?? string.Empty;
        if (prefix.Length > 0 && slug.Length > 0)
        {
            if (!IsComposerEnabled)
            {
                return false;
            }

            var placeholder = $":{prefix}+{slug}:";
            if (!string.IsNullOrWhiteSpace(item.ImageFileId))
            {
                _stickerResolver.Remember(placeholder, item.ImageFileId, item.Title);
            }

            NewPostContent = string.IsNullOrEmpty(NewPostContent)
                ? placeholder
                : NewPostContent + placeholder;
            NotifyComposer();
            _toast.Success("贴纸已插入");
            return true;
        }

        if (string.IsNullOrWhiteSpace(item.ImageFileId))
        {
            _toast.Warning("贴纸图片不可用");
            return false;
        }

        if (!CanAddAttachments)
        {
            _toast.Warning($"每条帖子最多添加 {MaxPendingAttachments} 个附件");
            return false;
        }

        if (PendingAttachments.Any(attachment =>
                string.Equals(attachment.FileId, item.ImageFileId, StringComparison.OrdinalIgnoreCase)))
        {
            _toast.Show("这张贴纸已经添加");
            return false;
        }

        PendingAttachments.Add(new PendingPostAttachment
        {
            FileId = item.ImageFileId,
            FileName = "贴纸 · " + item.Title,
            MimeType = "image/*",
            IsSticker = true,
        });
        NotifyComposer();
        _toast.Success("贴纸已添加");
        return true;
    }

    public bool HasPendingMedia => PendingAttachments.Count > 0;

    public Microsoft.UI.Xaml.Visibility PendingAttachmentsVisibility =>
        PendingAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility UploadProgressVisibility =>
        IsUploadingImage ? Visibility.Visible : Visibility.Collapsed;

    partial void OnFeedModeIndexChanged(int value)
    {
        if (!_allowFeedModeReload)
        {
            return;
        }

        // Switching feed tabs clears any active search filter so the tab shows its own feed.
        if (HasActiveSearch)
        {
            SearchQuery = string.Empty;
            ActiveSearchQuery = string.Empty;
        }

        _ = LoadCoreAsync(switchFeed: true);
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private Task LoadAsync() => LoadCoreAsync(switchFeed: false);

    [RelayCommand(AllowConcurrentExecutions = true, FlowExceptionsToTaskScheduler = true)]
    private Task SearchAsync()
    {
        var trimmed = SearchQuery?.Trim() ?? string.Empty;
        if (string.Equals(trimmed, ActiveSearchQuery, StringComparison.Ordinal) && Items.Count > 0)
        {
            return Task.CompletedTask;
        }

        ActiveSearchQuery = trimmed;
        return LoadCoreAsync(switchFeed: true);
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private Task ClearSearchAsync()
    {
        if (string.IsNullOrEmpty(SearchQuery) && string.IsNullOrEmpty(ActiveSearchQuery))
        {
            return Task.CompletedTask;
        }

        SearchQuery = string.Empty;
        ActiveSearchQuery = string.Empty;
        return LoadCoreAsync(switchFeed: true);
    }

    private PostFeedWindow ResolveWindow()
    {
        // Keep only the latest keyword, plus the three fixed tabs.
        if (HasActiveSearch)
        {
            if (_cachedQuery != ActiveSearchQuery || _searchWindow is null)
            {
                _cachedQuery = ActiveSearchQuery;
                _searchWindow = new();
            }
            return _searchWindow;
        }
        if (!_tabs.TryGetValue(FeedModeIndex, out var tab))
            _tabs[FeedModeIndex] = tab = new() { Timeline = FeedModeIndex == 0 };
        return tab;
    }

    private void CommitPage(FeedPage page, bool initial)
    {
        _window.Rows = Items.ToArray();
        _window.Offset = _offset = page.Next;
        _window.HasMore = HasMore = page.More;
        _window.Timeline = _usingTimeline = page.Timeline;
        if (initial) _window.LoadedAt = Environment.TickCount64;
        StatusText = FormatStatusText();
    }

    private async Task LoadCoreAsync(bool switchFeed)
    {
        var accountVersion = _accountVersion;
        var generation = ++_loadGeneration;
        var ct = ResetActiveLoadCts().Token;
        _allowFeedModeReload = true;
        try
        {
            ct.ThrowIfCancellationRequested();
            ErrorMessage = null;
            if (switchFeed)
            {
                if (CaptureViewport is not null) Anchor = CaptureViewport();
                if (!IsLoadingMore && !IsBusy) _window.Rows = Items.ToArray();
                _window = ResolveWindow();
                // Bind a different list only on a real change of feed.
                Items.ReplaceAll(_window.Rows);
                _window.NotifyClearOrReplace();
                _offset = _window.Offset;
                _usingTimeline = _window.Timeline;
                HasMore = _window.HasMore;
                StatusText = FormatStatusText();
                RestoreViewport?.Invoke(Anchor);
                IsBusy = IsLoadingMore = false;
                if (!NeedsInitialLoad)
                {
                    _ = PostStickerHydrator.HydrateAsync(_stickerResolver, _window.Rows, ct);
                    return;
                }
            }

            var fetchStartMutationVersion = _window.MutationVersion;
            IsBusy = true;
            IsLoadingMore = false;
            NotifyFeedUiState();
            var page = await ForAccountAsync(FetchPageAsync(reset: true, ct), accountVersion);
            ct.ThrowIfCancellationRequested();
            if (generation != _loadGeneration) return;
            var loaded = page.Rows;

            if (CountTopLevelPosts(loaded) == 0
                && page.Timeline && PostPresentationRules.ShouldFallbackToPublicWhenEmpty(FeedModeIndex, ActiveSearchQuery))
            {
                // Last resort for empty home timeline: try public feed then featured.
                try
                {
                    var publicList = await ForAccountAsync(_api.GetPostsAsync(0, PageSize, ct), accountVersion).ConfigureAwait(true);
                    ct.ThrowIfCancellationRequested();
                    if (generation != _loadGeneration) return;
                    page = new FeedPage(publicList, publicList.Count, publicList.Count >= PageSize, false);
                    loaded = page.Rows;
                }
                catch (SolarApiException) when (accountVersion == _accountVersion && !ct.IsCancellationRequested)
                {
                    // try featured
                }

                if (CountTopLevelPosts(loaded) == 0)
                {
                    try
                    {
                        var featured = await ForAccountAsync(_api.GetFeaturedPostsAsync(ct), accountVersion).ConfigureAwait(true);
                        ct.ThrowIfCancellationRequested();
                        if (generation != _loadGeneration) return;
                        page = new FeedPage(featured, featured.Count, false, false);
                        loaded = page.Rows;
                    }
                    catch (SolarApiException) when (accountVersion == _accountVersion && !ct.IsCancellationRequested)
                    {
                        // leave empty
                    }
                }
            }

            if (generation != _loadGeneration) return;
            var prepared = await ForAccountAsync(
                PostPrepPipeline.PrepareFeedBatchAsync(
                    loaded,
                    existingIds: null,
                    maxCount: MaxFeedItems,
                    topLevelOnly: true,
                    requireNonEmptyId: true,
                    takeTailWhenOverMax: true,
                    priority: WorkPriority.High,
                    cancellationToken: ct),
                accountVersion).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            if (generation != _loadGeneration) return;

            await _window.RefreshAsync(Items, prepared, ct, fetchStartMutationVersion);
            ct.ThrowIfCancellationRequested();
            if (generation != _loadGeneration) return;
            CommitPage(page, initial: true);
            _ = PostStickerHydrator.HydrateAsync(_stickerResolver, _window.Rows, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested || generation != _loadGeneration) { }
        catch (OperationCanceledException)
        {
            // Superseded by a newer tab switch / search / refresh or account change.
        }
        catch (SolarApiException ex) when (accountVersion == _accountVersion && generation == _loadGeneration)
        {
            ErrorMessage = ex.ApiMessage ?? ex.Message;
            if (Items.Count == 0)
            {
                StatusText = "加载失败";
            }

            _toast.Error("帖子加载失败：" + ErrorMessage);
        }
        catch (Exception ex) when (accountVersion == _accountVersion && generation == _loadGeneration)
        {
            ErrorMessage = ex.Message;
            if (Items.Count == 0)
            {
                StatusText = "加载失败";
            }

            _toast.Error("帖子加载失败");
        }
        finally
        {
            if (accountVersion == _accountVersion && generation == _loadGeneration)
            {
                IsBusy = false;
                _allowFeedModeReload = true;
                NotifyFeedUiState();
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadMoreAsync()
    {
        var accountVersion = _accountVersion;
        var generation = _loadGeneration;
        if (IsLoadingMore || IsBusy || !HasMore)
        {
            return;
        }

        var ct = _loadCts?.Token ?? CancellationToken.None;
        try
        {
            IsLoadingMore = true;
            var page = await ForAccountAsync(FetchPageAsync(reset: false, ct), accountVersion).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            if (generation != _loadGeneration) return;

            var existingIds = SnapshotExistingIds();
            var prepared = await ForAccountAsync(
                PostPrepPipeline.PrepareFeedBatchAsync(
                    page.Rows,
                    existingIds: existingIds,
                    maxCount: MaxFeedItems,
                    topLevelOnly: true,
                    requireNonEmptyId: true,
                    takeTailWhenOverMax: false,
                    priority: WorkPriority.Normal,
                    cancellationToken: ct),
                accountVersion).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            if (generation != _loadGeneration) return;

            var added = MaterializeFeedItems(prepared).ToList();
            await Items.AppendWindowAsync(added, MaxFeedItems, ct);
            _window.BumpMutationVersion();
            ct.ThrowIfCancellationRequested();
            if (generation != _loadGeneration) return;
            CommitPage(page, initial: false);
            _ = PostStickerHydrator.HydrateAsync(_stickerResolver, added, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested || generation != _loadGeneration) { }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex) when (accountVersion == _accountVersion && generation == _loadGeneration)
        {
            _toast.Error($"加载更多失败：{ex.ApiMessage ?? ex.Message}");
        }
        catch (Exception ex) when (accountVersion == _accountVersion && generation == _loadGeneration)
        {
            _toast.Error($"加载更多失败：{ex.Message}");
        }
        finally
        {
            if (accountVersion == _accountVersion && generation == _loadGeneration)
            {
                IsLoadingMore = false;
                NotifyFeedUiState();
            }
        }
    }

    public void RefreshAiAvailability()
    {
        var configured = _translator.IsConfigured;
        for (var i = 0; i < Items.Count; i++)
        {
            Items[i].RefreshAiAvailability(configured);
        }

        foreach (var tab in _tabs.Values)
        {
            for (var i = 0; i < tab.Rows.Length; i++)
            {
                tab.Rows[i].RefreshAiAvailability(configured);
            }
        }

        if (_searchWindow is { Rows: { Length: > 0 } searchRows })
        {
            for (var i = 0; i < searchRows.Length; i++)
            {
                searchRows[i].RefreshAiAvailability(configured);
            }
        }
    }

    public async Task ToggleTranslateAsync(PostItemViewModel? item, bool forceRefresh = false)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            using var cts = _session.LinkCancellation(_sessionVersion, CancellationToken.None);
            await item.TranslateOrToggleAsync(_translator, forceRefresh, cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toast.Error($"翻译失败：{ex.Message}");
        }
    }

    public async Task ToggleLikeAsync(PostItemViewModel? item)
    {
        if (item is null || item.IsInteractionBusy || item.Id == Guid.Empty)
        {
            return;
        }

        var accountVersion = _accountVersion;
        try
        {
            item.IsInteractionBusy = true;
            var reaction = await ForAccountAsync(
                _api.ReactToPostAsync(
                    item.Id,
                    new PostReactionRequest
                    {
                        Symbol = PostItemViewModel.DefaultLikeSymbol,
                        Attitude = (int)PostReactionAttitude.Positive,
                    }),
                accountVersion).ConfigureAwait(true);

            if (reaction is null)
            {
                item.IsLiked = false;
                item.Upvotes = Math.Max(0, item.Upvotes - 1);
            }
            else
            {
                item.IsLiked = true;
                item.Upvotes++;
            }
        }
        catch (OperationCanceledException) { }
        catch (SolarApiException ex) when (accountVersion == _accountVersion)
        {
            _toast.Error($"点赞失败：{ex.ApiMessage ?? ex.Message}");
        }
        catch (Exception ex) when (accountVersion == _accountVersion)
        {
            _toast.Error($"点赞失败：{ex.Message}");
        }
        finally
        {
            item.IsInteractionBusy = false;
        }
    }

    public async Task ToggleBookmarkAsync(PostItemViewModel? item)
    {
        if (item is null || item.IsInteractionBusy || item.Id == Guid.Empty)
        {
            return;
        }

        var accountVersion = _accountVersion;
        try
        {
            item.IsInteractionBusy = true;
            if (item.IsBookmarked)
            {
                await ForAccountAsync(
                    ExecuteUnitAsync(_api.UnbookmarkPostAsync(item.Id)),
                    accountVersion).ConfigureAwait(true);
                item.IsBookmarked = false;
                _toast.Success("已取消收藏");
                if (FeedModeIndex == 2 && !HasActiveSearch)
                {
                    Items.Remove(item);
                    _window.NotifyItemRemoved(item.Id);
                    _window.Rows = Items.ToArray();
                    StatusText = FormatStatusText();
                    NotifyFeedUiState();
                }
            }
            else
            {
                await ForAccountAsync(_api.BookmarkPostAsync(item.Id), accountVersion).ConfigureAwait(true);
                item.IsBookmarked = true;
                _toast.Success("已收藏");
            }
        }
        catch (OperationCanceledException) { }
        catch (SolarApiException ex) when (accountVersion == _accountVersion)
        {
            _toast.Error($"收藏操作失败：{ex.ApiMessage ?? ex.Message}");
        }
        catch (Exception ex) when (accountVersion == _accountVersion)
        {
            _toast.Error($"收藏操作失败：{ex.Message}");
        }
        finally
        {
            item.IsInteractionBusy = false;
        }
    }

    private static async Task<bool> ExecuteUnitAsync(Task task)
    {
        await task.ConfigureAwait(true);
        return true;
    }

    private static int CountTopLevelPosts(IReadOnlyList<SnPost> posts)
    {
        var count = 0;
        for (var i = 0; i < posts.Count; i++)
        {
            var p = posts[i];
            if (p.Id != Guid.Empty && p.RepliedPostId is null && p.RepliedPost is null)
            {
                count++;
            }
        }

        return count;
    }

    private string FormatStatusText()
    {
        if (Items.Count == 0)
        {
            return string.Empty;
        }

        if (HasActiveSearch)
        {
            return $"搜索结果 · {Items.Count} 条";
        }

        if (FeedModeIndex == 2)
        {
            return $"我的收藏 · {Items.Count} 条";
        }

        return $"{(_usingTimeline ? "时间线" : "公共广场")} · {Items.Count} 条";
    }

    private CancellationTokenSource ResetActiveLoadCts()
    {
        CancelActiveLoad();
        var next = _session.LinkCancellation(_sessionVersion, CancellationToken.None);
        _loadCts = next;
        return next;
    }

    private void CancelActiveLoad()
    {
        var previous = Interlocked.Exchange(ref _loadCts, null);
        if (previous is null)
        {
            return;
        }

        try
        {
            previous.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        previous.Dispose();
    }

    private void NotifyFeedUiState()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowContent));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(ShowFullPageLoading));
        OnPropertyChanged(nameof(ShowFullPageError));
        OnPropertyChanged(nameof(ShowInlineError));
        OnPropertyChanged(nameof(ShowToolbarBusy));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(LoadMoreVisibility));
        OnPropertyChanged(nameof(EndOfFeedVisibility));
        OnPropertyChanged(nameof(EmptyMessage));
    }

    private HashSet<Guid> SnapshotExistingIds()
    {
        var seen = new HashSet<Guid>(Items.Count);
        for (var i = 0; i < Items.Count; i++)
        {
            var id = Items[i].Post.Id;
            if (id != Guid.Empty)
            {
                seen.Add(id);
            }
        }

        return seen;
    }

    private IEnumerable<PostItemViewModel> MaterializeFeedItems(IReadOnlyList<PreparedPostData> prepared)
    {
        for (var i = 0; i < prepared.Count; i++)
        {
            PostItemViewModel card;
            try
            {
                card = new PostItemViewModel(prepared[i], _imageLoader);
            }
            catch
            {
                // One bad card must not wipe the whole feed.
                continue;
            }

            yield return card;
        }
    }

    public readonly record struct LocalImageUploadItem(
        string FileName,
        string ContentType,
        Func<Task<(Stream Stream, long Size)>> OpenAsync);

    /// <summary>
    /// Reads and uploads multiple local images with bounded concurrency without stalling the UI thread.
    /// </summary>
    public async Task AttachLocalImagesBatchAsync(
        IReadOnlyList<LocalImageUploadItem> items,
        int maxConcurrency = 3)
    {
        if (items is null || items.Count == 0 || IsPosting || IsUploadingImage)
        {
            return;
        }

        var accountVersion = _accountVersion;
        var availableSlots = MaxPendingAttachments - PendingAttachments.Count;
        if (availableSlots <= 0)
        {
            _toast.Warning($"每条帖子最多添加 {MaxPendingAttachments} 个附件");
            return;
        }

        var count = Math.Min(items.Count, availableSlots);
        var perFileProgress = new double[count];
        var uploaded = new PendingPostAttachment?[count];
        var progressGate = new object();
        using var cts = _session.LinkCancellation(_sessionVersion, CancellationToken.None);
        var ct = cts.Token;

        try
        {
            IsUploadingImage = true;
            UploadProgress = 0;
            ErrorMessage = null;

            var operations = new Func<Task>[count];
            for (var index = 0; index < count; index++)
            {
                var slot = index;
                var entry = items[slot];
                operations[slot] = async () =>
                {
                    ct.ThrowIfCancellationRequested();
                    EnsureAccount(accountVersion);

                    Stream? stream = null;
                    try
                    {
                        var opened = await entry.OpenAsync().ConfigureAwait(false);
                        stream = opened.Stream;
                        var size = opened.Size;
                        if (size > MaxPostImageBytes)
                        {
                            await RunOnUiAsync(() =>
                            {
                                if (accountVersion == _accountVersion)
                                {
                                    _toast.Warning($"{entry.FileName} 超过 25 MB，已跳过");
                                }
                            }).ConfigureAwait(false);
                            return;
                        }

                        var fileProgress = new Progress<double>(p =>
                        {
                            if (accountVersion != _accountVersion)
                            {
                                return;
                            }

                            double total;
                            lock (progressGate)
                            {
                                perFileProgress[slot] = Math.Clamp(p, 0, 1);
                                total = 0;
                                for (var i = 0; i < count; i++)
                                {
                                    total += perFileProgress[i];
                                }
                            }

                            UploadProgress = total / count;
                        });

                        const long chunkedUploadThreshold = 5L * 1024 * 1024;
                        var file = size >= chunkedUploadThreshold
                            ? await _api.UploadFileChunkedAsync(
                                stream, entry.FileName, entry.ContentType, size, parentId: null, fileProgress, ct)
                                .ConfigureAwait(false)
                            : await _api.UploadFileDirectAsync(
                                stream, entry.FileName, entry.ContentType, size, parentId: null, fileProgress, ct)
                                .ConfigureAwait(false);

                        var id = file.Id ?? CloudFileUrlHelper.ResolveFileId(file);
                        if (string.IsNullOrWhiteSpace(id))
                        {
                            throw new SolarApiException("上传成功但未返回文件 id。");
                        }

                        uploaded[slot] = new PendingPostAttachment
                        {
                            FileId = id,
                            FileName = file.Name ?? entry.FileName,
                            MimeType = file.MimeType ?? entry.ContentType,
                            IsVideo = false,
                        };

                        lock (progressGate)
                        {
                            perFileProgress[slot] = 1;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (SolarApiException ex)
                    {
                        await RunOnUiAsync(() =>
                        {
                            if (accountVersion == _accountVersion)
                            {
                                ErrorMessage = ex.Message;
                                _toast.Error($"图片上传失败（{entry.FileName}）：{ex.ApiMessage ?? ex.Message}");
                            }
                        }).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        await RunOnUiAsync(() =>
                        {
                            if (accountVersion == _accountVersion)
                            {
                                ErrorMessage = ex.Message;
                                _toast.Error($"添加失败（{entry.FileName}）：{ex.Message}");
                            }
                        }).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (stream is not null)
                        {
                            await stream.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                };
            }

            await AsyncConcurrencyHelper.RunAsync(Math.Clamp(maxConcurrency, 1, 4), operations).ConfigureAwait(true);
            EnsureAccount(accountVersion);

            var addedCount = 0;
            for (var i = 0; i < count; i++)
            {
                if (uploaded[i] is { } attachment && PendingAttachments.Count < MaxPendingAttachments)
                {
                    PendingAttachments.Add(attachment);
                    addedCount++;
                }
            }

            if (addedCount > 0)
            {
                UploadProgress = 1;
                NotifyComposer();
                _toast.Success(addedCount == 1 ? "图片已添加" : $"已添加 {addedCount} 张图片");
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (accountVersion == _accountVersion)
            {
                IsUploadingImage = false;
                NotifyComposer();
            }
        }
    }

    private static Task RunOnUiAsync(Action action)
    {
        if (App.DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            return UiDispatcher.RunAsync(dq, action);
        }

        action();
        return Task.CompletedTask;
    }

    /// <summary>Upload a local image to Drive and queue it as a post attachment.</summary>
    public async Task AttachLocalImageAsync(Stream stream, string fileName, string contentType, long size)
        => await AttachLocalMediaAsync(stream, fileName, contentType, size, isVideo: false).ConfigureAwait(true);

    public async Task AttachLocalVideoAsync(Stream stream, string fileName, string contentType, long size)
        => await AttachLocalMediaAsync(stream, fileName, contentType, size, isVideo: true).ConfigureAwait(true);

    private async Task AttachLocalMediaAsync(
        Stream stream,
        string fileName,
        string contentType,
        long size,
        bool isVideo)
    {
        var accountVersion = _accountVersion;
        if (PendingAttachments.Count >= MaxPendingAttachments)
        {
            _toast.Warning($"每条帖子最多添加 {MaxPendingAttachments} 个附件");
            return;
        }

        var maxBytes = isVideo ? MaxPostVideoBytes : MaxPostImageBytes;
        if (size > maxBytes)
        {
            _toast.Warning(isVideo ? "单个视频不能超过 512 MB" : "单张图片不能超过 25 MB");
            return;
        }

        if (IsPosting || IsUploadingImage)
        {
            return;
        }

        try
        {
            IsUploadingImage = true;
            UploadProgress = 0;
            ErrorMessage = null;

            var progress = new Progress<double>(p => { if (accountVersion == _accountVersion) UploadProgress = p; });
            const long chunkedUploadThreshold = 5L * 1024 * 1024;
            var file = size >= chunkedUploadThreshold
                ? await ForAccountAsync(_api.UploadFileChunkedAsync(
                    stream, fileName, contentType, size, parentId: null, progress, CancellationToken.None), accountVersion).ConfigureAwait(true)
                : await ForAccountAsync(_api.UploadFileDirectAsync(
                    stream, fileName, contentType, size, parentId: null, progress, CancellationToken.None), accountVersion).ConfigureAwait(true);

            var id = file.Id ?? CloudFileUrlHelper.ResolveFileId(file);
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new SolarApiException("上传成功但未返回文件 id。");
            }

            PendingAttachments.Add(new PendingPostAttachment
            {
                FileId = id,
                FileName = file.Name ?? fileName,
                MimeType = file.MimeType ?? contentType,
                IsVideo = isVideo,
            });
            UploadProgress = 1;
            NotifyComposer();
            _toast.Success(isVideo ? "视频已添加" : "图片已添加");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex) when (accountVersion == _accountVersion)
        {
            ErrorMessage = ex.Message;
            _toast.Error((isVideo ? "视频" : "图片") + "上传失败：" + (ex.ApiMessage ?? ex.Message));
        }
        catch (Exception ex) when (accountVersion == _accountVersion)
        {
            ErrorMessage = ex.Message;
            _toast.Error((isVideo ? "视频" : "图片") + "上传失败");
        }
        finally
        {
            if (accountVersion == _accountVersion)
            {
                IsUploadingImage = false;
                NotifyComposer();
            }
        }
    }

    [RelayCommand]
    private void RemovePendingAttachment(PendingPostAttachment? item)
    {
        if (item is null)
        {
            return;
        }

        PendingAttachments.Remove(item);
        NotifyComposer();
    }

    [RelayCommand]
    private void ClearPendingAttachments()
    {
        PendingAttachments.Clear();
        NotifyComposer();
    }

    private void NotifyComposer()
    {
        OnPropertyChanged(nameof(CanPost));
        OnPropertyChanged(nameof(HasComposerDraft));
        OnPropertyChanged(nameof(ComposerCounterText));
        OnPropertyChanged(nameof(IsComposerEnabled));
        OnPropertyChanged(nameof(CanAddAttachments));
        OnPropertyChanged(nameof(HasPendingMedia));
        OnPropertyChanged(nameof(PendingAttachmentsVisibility));
        OnPropertyChanged(nameof(PendingAttachmentSummary));
        OnPropertyChanged(nameof(PendingAttachmentSummaryVisibility));
        OnPropertyChanged(nameof(UploadProgressVisibility));
        CreatePostCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task CreatePostAsync()
    {
        var accountVersion = _accountVersion;
        var title = string.IsNullOrWhiteSpace(NewPostTitle) ? null : NewPostTitle.Trim();
        var content = NewPostContent?.Trim() ?? string.Empty;
        // Keep the local metadata until the create response has been turned into a
        // feed item. Sphere may return attachment ids without expanding file data.
        var pendingAttachments = PendingAttachments.ToList();
        var attachmentIds = pendingAttachments
            .Select(a => a.FileId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if ((content.Length == 0 && attachmentIds.Count == 0) || IsPosting || IsUploadingImage)
        {
            return;
        }

        try
        {
            IsPosting = true;
            ErrorMessage = null;

            var pub = await ForAccountAsync(ResolvePublisherNameAsync(), accountVersion).ConfigureAwait(true);
            var request = new CreatePostRequest
            {
                Title = title,
                // Server rejects empty content only when attachments are also empty.
                Content = content.Length > 0 ? content : (attachmentIds.Count > 0 ? null : content),
                Visibility = 0,
                Type = 0,
                Attachments = attachmentIds.Count > 0 ? attachmentIds : null,
            };

            // Some gateways still require non-empty content even with attachments.
            if (string.IsNullOrWhiteSpace(request.Content) && attachmentIds.Count > 0)
            {
                request.Content = " ";
            }

            var created = await ForAccountAsync(_api.CreatePostAsync(request, pub), accountVersion).ConfigureAwait(true);
            HydrateCreatedAttachments(created, pendingAttachments);
            if (!HasActiveSearch && FeedModeIndex != 2)
            {
                try
                {
                    var createdCard = new PostItemViewModel(created, _imageLoader, bindCachedImages: false);
                    Items.Insert(0, createdCard);
                    _window.NotifyItemPrepended(createdCard);
                    _window.Rows = Items.ToArray();
                    _ = PostStickerHydrator.HydrateSingleAsync(_stickerResolver, createdCard);
                }
                catch
                {
                    // still clear composer; refresh will show the post
                }
            }

            NewPostTitle = string.Empty;
            NewPostContent = string.Empty;
            PendingAttachments.Clear();
            NotifyComposer();
            StatusText = FormatStatusText();
            _toast.Success(attachmentIds.Count > 0 ? "已发布（含媒体）" : "已发布");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex) when (accountVersion == _accountVersion)
        {
            // Retry with explicit caption if content-required.
            if (IsContentRequiredError(ex) && attachmentIds.Count > 0)
            {
                try
                {
                    var pub = await ForAccountAsync(ResolvePublisherNameAsync(), accountVersion).ConfigureAwait(true);
                    var created = await ForAccountAsync(_api.CreatePostAsync(new CreatePostRequest
                    {
                        Title = title,
                        Content = string.IsNullOrWhiteSpace(content) ? "分享图片" : content,
                        Visibility = 0,
                        Type = 0,
                        Attachments = attachmentIds,
                    }, pub), accountVersion).ConfigureAwait(true);

                    HydrateCreatedAttachments(created, pendingAttachments);
                    if (!HasActiveSearch && FeedModeIndex != 2)
                    {
                        var createdCard = new PostItemViewModel(created, _imageLoader, bindCachedImages: false);
                        Items.Insert(0, createdCard);
                        _window.NotifyItemPrepended(createdCard);
                        _window.Rows = Items.ToArray();
                        _ = PostStickerHydrator.HydrateSingleAsync(_stickerResolver, createdCard);
                    }

                    NewPostTitle = string.Empty;
                    NewPostContent = string.Empty;
                    PendingAttachments.Clear();
                    NotifyComposer();
                    StatusText = FormatStatusText();
                    _toast.Success("已发布（含图片）");
                    return;
                }
                catch (OperationCanceledException) { return; }
                catch (SolarApiException retryEx) when (accountVersion == _accountVersion)
                {
                    ErrorMessage = retryEx.Message;
                    _toast.Error("发布失败：" + (retryEx.ApiMessage ?? retryEx.Message));
                    return;
                }
                catch (Exception retryEx) when (accountVersion == _accountVersion)
                {
                    ErrorMessage = retryEx.Message;
                    _toast.Error("发布失败：" + retryEx.Message);
                    return;
                }
            }

            ErrorMessage = ex.Message;
            _toast.Error("发布失败：" + (ex.ApiMessage ?? ex.Message));
        }
        catch (Exception ex) when (accountVersion == _accountVersion)
        {
            ErrorMessage = ex.Message;
            _toast.Error("发布失败：" + ex.Message);
        }
        finally
        {
            if (accountVersion == _accountVersion)
            {
                IsPosting = false;
                NotifyComposer();
                NotifyFeedUiState();
            }
        }
    }

    private static void HydrateCreatedAttachments(
        SnPost post,
        IReadOnlyList<PendingPostAttachment> pendingAttachments)
    {
        if (pendingAttachments.Count == 0)
        {
            return;
        }

        post.Attachments ??= [];
        foreach (var pending in pendingAttachments)
        {
            var attachment = post.Attachments.FirstOrDefault(file =>
                string.Equals(
                    CloudFileUrlHelper.ResolveFileId(file),
                    pending.FileId,
                    StringComparison.OrdinalIgnoreCase));

            if (attachment is null)
            {
                post.Attachments.Add(new SnCloudFile
                {
                    Id = pending.FileId,
                    Name = pending.FileName,
                    MimeType = pending.MimeType,
                });
                continue;
            }

            attachment.Name ??= pending.FileName;
            attachment.MimeType ??= pending.MimeType;
        }
    }

    private static bool IsContentRequiredError(SolarApiException ex)
    {
        var body = ex.ResponseBody ?? string.Empty;
        var msg = ex.ApiMessage ?? ex.Message ?? string.Empty;
        return body.Contains("POST_CONTENT_REQUIRED", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("Content is required", StringComparison.OrdinalIgnoreCase);
    }

    private void EnsureAccount(int version)
    {
        if (version != _accountVersion) throw new OperationCanceledException("Account changed.");
    }

    private async Task<T> ForAccountAsync<T>(Task<T> task, int version)
    {
        try
        {
            var result = await task.ConfigureAwait(true);
            EnsureAccount(version);
            return result;
        }
        catch (Exception) when (version != _accountVersion)
        {
            throw new OperationCanceledException("Account changed.");
        }
    }

    private readonly record struct FeedPage(List<SnPost> Rows, int Next, bool More, bool Timeline);

    // Keep pagination local to the request. A superseded response or failed prep
    // cannot advance the next query's cursor or skip rows on retry.
    private async Task<FeedPage> FetchPageAsync(bool reset, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var offset = reset ? 0 : _offset;
        List<SnPost> list;
        if (HasActiveSearch)
            list = await _api.GetPostsAsync(offset, PageSize, cancellationToken, query: ActiveSearchQuery);
        else if (FeedModeIndex == 2)
            list = await _api.GetBookmarkedPostsAsync(offset, PageSize, cancellationToken);
        else if (FeedModeIndex == 1 || !reset && !_usingTimeline)
            list = await _api.GetPostsAsync(offset, PageSize, cancellationToken);
        else
        {
            try
            {
                list = await _api.GetHomeTimelineAsync(offset, PageSize, cancellationToken);
                return new(list, offset + list.Count, list.Count >= Math.Min(PageSize, 20), true);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) when (reset && !cancellationToken.IsCancellationRequested)
            {
                list = await _api.GetPostsAsync(0, PageSize, cancellationToken);
            }
        }
        return new(list, offset + list.Count, list.Count >= PageSize, false);
    }

    /// <summary>
    /// Resolve the account's own publisher name for the pub= query param.
    /// Falls back to null (server uses the default publisher) when lookup fails.
    /// </summary>
    private async Task<string?> ResolvePublisherNameAsync()
    {
        var accountVersion = _accountVersion;
        if (_publisherResolved)
        {
            return _publisherName;
        }

        var accountId = _auth.CurrentAccount?.Id ?? Guid.Empty;
        if (accountId == Guid.Empty)
        {
            return null;
        }

        try
        {
            var publishers = await ForAccountAsync(_api.GetAccountPublishersAsync(accountId), accountVersion).ConfigureAwait(true);
            _publisherName = publishers.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Name))?.Name;
            _publisherResolved = true;
        }
        catch (SolarApiException ex) when (accountVersion == _accountVersion)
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

/// <summary>Local compose attachment after Drive upload.</summary>
public sealed class PendingPostAttachment
{
    public required string FileId { get; init; }

    public required string FileName { get; init; }

    public string MimeType { get; init; } = string.Empty;

    public bool IsVideo { get; init; }

    public bool IsSticker { get; init; }

    public bool HasImagePreview => !IsVideo;

    public Visibility ImageVisibility => IsVideo ? Visibility.Collapsed : Visibility.Visible;

    public Visibility VideoVisibility => IsVideo ? Visibility.Visible : Visibility.Collapsed;

    public Stretch PreviewStretch => IsSticker ? Stretch.Uniform : Stretch.UniformToFill;

    /// <summary>FastWin2DImage resolves this id and releases its GPU lease offscreen.</summary>
    public string? PreviewSource => IsVideo ? null : FileId;
}
