using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

/// <summary>
/// Sphere explore hub: featured content, tags/categories, publishers/collections,
/// stickers, bookmarks/drafts/subscriptions, and creator awards/sponsorship.
/// </summary>
public partial class SphereExploreViewModel : ObservableObject
{
    private readonly ISolarApiClient _api;
    private readonly IToastService _toast;
    private readonly DysonFileImageLoader _imageLoader;
    private readonly IStickerResolverService _stickerResolver;
    private readonly bool[] _tabLoaded = new bool[5];
    private int _activeTabIndex;
    private int _publisherSearchGeneration;
    private CancellationTokenSource? _publisherSearchCts;
    private int _collectionsGeneration;
    private CancellationTokenSource? _collectionsCts;
    private int _stickerSearchGeneration;
    private CancellationTokenSource? _stickerSearchCts;
    private int _openPackGeneration;
    private CancellationTokenSource? _openPackCts;
    private int _awardsGeneration;
    private CancellationTokenSource? _awardsCts;
    internal NavigationRefresh RefreshOnEntry { get; } = new(TimeSpan.FromMinutes(1));

    public SphereExploreViewModel(
        ISolarApiClient api,
        IToastService toast,
        DysonFileImageLoader imageLoader,
        IStickerResolverService stickerResolver)
    {
        _api = api;
        _toast = toast;
        _imageLoader = imageLoader;
        _stickerResolver = stickerResolver;
    }

    public RangeObservableCollection<SocialListItemViewModel> MyPublishers { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> SearchPublishers { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> PublisherInvites { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> PublisherSubscriptions { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> PostSubscriptions { get; } = [];
    public RangeObservableCollection<PostItemViewModel> Bookmarks { get; } = [];
    public RangeObservableCollection<PostItemViewModel> Drafts { get; } = [];
    public RangeObservableCollection<PostItemViewModel> Featured { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> Tags { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> Categories { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> Collections { get; } = [];
    public RangeObservableCollection<StickerPackItemViewModel> StickerPacks { get; } = [];
    public RangeObservableCollection<StickerPackItemViewModel> StickerSearch { get; } = [];
    public RangeObservableCollection<StickerItemViewModel> StickerSearchHits { get; } = [];
    public RangeObservableCollection<StickerItemViewModel> OpenPackStickers { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> Awards { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRefresh))]
    public partial bool IsBusy { get; set; }

    public bool CanRefresh => !IsBusy;

    [ObservableProperty]
    public partial bool IsSearchingPublishers { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingCollections { get; set; }

    [ObservableProperty]
    public partial bool IsSearchingStickers { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingPack { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingAwards { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(ErrorVisibility))]
    public partial string? ErrorMessage { get; set; }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public Visibility ErrorVisibility => HasError ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusVisibility))]
    public partial string StatusText { get; set; } = string.Empty;

    public Visibility StatusVisibility =>
        string.IsNullOrWhiteSpace(StatusText) ? Visibility.Collapsed : Visibility.Visible;

    [ObservableProperty]
    public partial string PublisherSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewPublisherName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewPublisherNick { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CollectionPublisherName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StickerSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string OpenPackTitle { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OpenPackVisibility))]
    public partial bool HasOpenPack { get; set; }

    public Visibility OpenPackVisibility =>
        HasOpenPack ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    public partial string AwardPostIdText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial PostItemViewModel? SelectedAwardPost { get; set; }

    [ObservableProperty]
    public partial string AwardAmountText { get; set; } = "1";

    [ObservableProperty]
    public partial string AwardMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SponsorAmountText { get; set; } = "5";

    [ObservableProperty]
    public partial string MonetizeStatus { get; set; } = "从下方选择一篇精选帖子，或直接粘贴帖子 ID";

    // Section state flags & derived visibilities (eliminates empty bordered boxes)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SearchPublishersSectionVisibility))]
    [NotifyPropertyChangedFor(nameof(SearchPublishersEmptyVisibility))]
    public partial bool HasSearchedPublishers { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CollectionsSectionVisibility))]
    [NotifyPropertyChangedFor(nameof(CollectionsEmptyVisibility))]
    public partial bool HasLoadedCollections { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StickerSearchResultsVisibility))]
    [NotifyPropertyChangedFor(nameof(StickerSearchEmptyVisibility))]
    public partial bool HasSearchedStickers { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AwardsEmptyVisibility))]
    public partial bool HasLoadedAwards { get; set; }

    public Visibility FeaturedVisibility => Featured.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FeaturedEmptyVisibility => Featured.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string FeaturedCountText => Featured.Count > 0 ? $"{Featured.Count} 篇" : string.Empty;

    public Visibility TagsVisibility => Tags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TagsEmptyVisibility => Tags.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string TagsCountText => Tags.Count > 0 ? $"{Tags.Count}" : string.Empty;

    public Visibility CategoriesVisibility => Categories.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CategoriesEmptyVisibility => Categories.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string CategoriesCountText => Categories.Count > 0 ? $"{Categories.Count}" : string.Empty;

    public Visibility MyPublishersVisibility => MyPublishers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MyPublishersEmptyVisibility => MyPublishers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string MyPublishersCountText => MyPublishers.Count > 0 ? $"{MyPublishers.Count}" : string.Empty;

    public Visibility SearchPublishersSectionVisibility => HasSearchedPublishers ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SearchPublishersVisibility => SearchPublishers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SearchPublishersEmptyVisibility =>
        HasSearchedPublishers && SearchPublishers.Count == 0 && !IsSearchingPublishers
            ? Visibility.Visible
            : Visibility.Collapsed;

    public Visibility PublisherInvitesSectionVisibility =>
        PublisherInvites.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility CollectionsSectionVisibility => HasLoadedCollections ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CollectionsVisibility => Collections.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CollectionsEmptyVisibility =>
        HasLoadedCollections && Collections.Count == 0 && !IsLoadingCollections
            ? Visibility.Visible
            : Visibility.Collapsed;

    public Visibility PublisherSubscriptionsVisibility =>
        PublisherSubscriptions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PublisherSubscriptionsEmptyVisibility =>
        PublisherSubscriptions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility PostSubscriptionsVisibility =>
        PostSubscriptions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PostSubscriptionsEmptyVisibility =>
        PostSubscriptions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility BookmarksVisibility => Bookmarks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BookmarksEmptyVisibility => Bookmarks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string BookmarksCountText => Bookmarks.Count > 0 ? $"{Bookmarks.Count}" : string.Empty;

    public Visibility DraftsVisibility => Drafts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DraftsEmptyVisibility => Drafts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string DraftsCountText => Drafts.Count > 0 ? $"{Drafts.Count}" : string.Empty;

    public Visibility StickerPacksVisibility => StickerPacks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StickerPacksEmptyVisibility => StickerPacks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string StickerPacksCountText => StickerPacks.Count > 0 ? $"{StickerPacks.Count} 套" : string.Empty;

    public Visibility StickerSearchResultsVisibility => HasSearchedStickers ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StickerSearchVisibility => StickerSearch.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StickerSearchHitsVisibility => StickerSearchHits.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StickerSearchEmptyVisibility =>
        HasSearchedStickers && StickerSearch.Count == 0 && StickerSearchHits.Count == 0 && !IsSearchingStickers
            ? Visibility.Visible
            : Visibility.Collapsed;

    public Visibility OpenPackStickersVisibility => OpenPackStickers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OpenPackEmptyVisibility =>
        HasOpenPack && OpenPackStickers.Count == 0 && !IsLoadingPack
            ? Visibility.Visible
            : Visibility.Collapsed;

    public Visibility AwardsVisibility => Awards.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AwardsEmptyVisibility =>
        Awards.Count == 0 && !IsLoadingAwards ? Visibility.Visible : Visibility.Collapsed;

    public string AwardsEmptyHint =>
        HasLoadedAwards ? "该帖子暂时还没有打赏记录" : "选择帖子后点击“查询记录”即可查看近期打赏";

    public event EventHandler<PublisherNavArgs>? NavigateToPublisher;
    public event EventHandler<PostItemViewModel>? NavigateToPost;
    public event EventHandler<PostFeedNavArgs>? NavigateToFeed;

    partial void OnSelectedAwardPostChanged(PostItemViewModel? value)
    {
        if (value is null || value.Id == Guid.Empty)
        {
            return;
        }

        AwardPostIdText = value.Id.ToString("D");
        MonetizeStatus = $"已选择：{value.DisplayHeadline}";
        _ = LoadAwardsAsync();
    }

    partial void OnIsSearchingPublishersChanged(bool value) => OnPropertyChanged(nameof(SearchPublishersEmptyVisibility));
    partial void OnIsLoadingCollectionsChanged(bool value) => OnPropertyChanged(nameof(CollectionsEmptyVisibility));
    partial void OnIsSearchingStickersChanged(bool value) => OnPropertyChanged(nameof(StickerSearchEmptyVisibility));
    partial void OnIsLoadingPackChanged(bool value) => OnPropertyChanged(nameof(OpenPackEmptyVisibility));
    partial void OnIsLoadingAwardsChanged(bool value) => OnPropertyChanged(nameof(AwardsEmptyVisibility));

    public Task EnsureTabLoadedAsync(int tabIndex)
    {
        _activeTabIndex = Math.Clamp(tabIndex, 0, _tabLoaded.Length - 1);
        if (_tabLoaded[_activeTabIndex])
        {
            return Task.CompletedTask;
        }

        return LoadTabCoreAsync(_activeTabIndex, forceRefresh: false);
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private Task LoadAsync()
    {
        Array.Clear(_tabLoaded);
        return LoadTabCoreAsync(_activeTabIndex, forceRefresh: true);
    }

    private static CancellationTokenSource ResetCts(ref CancellationTokenSource? slot)
    {
        var next = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref slot, next);
        if (prev is not null)
        {
            try
            {
                prev.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            prev.Dispose();
        }

        return next;
    }

    private static void CancelCts(ref CancellationTokenSource? slot)
    {
        var prev = Interlocked.Exchange(ref slot, null);
        if (prev is null)
        {
            return;
        }

        try
        {
            prev.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        prev.Dispose();
    }

    private async Task LoadTabCoreAsync(int tabIndex, bool forceRefresh)
    {
        if (IsBusy && forceRefresh)
        {
            return;
        }

        try
        {
            IsBusy = true;
            ErrorMessage = null;
            var failures = new List<string>();

            Func<Task>[] sections = tabIndex switch
            {
                1 => [() => SafeCollectAsync(LoadPublishersAsync, failures)],
                2 => [() => SafeCollectAsync(LoadStickersAsync, failures)],
                3 =>
                [
                    () => SafeCollectAsync(LoadBookmarksAsync, failures),
                    () => SafeCollectAsync(LoadDraftsAsync, failures),
                    () => SafeCollectAsync(LoadSubscriptionsAsync, failures),
                ],
                4 => Featured.Count == 0 || forceRefresh
                    ? [() => SafeCollectAsync(LoadFeaturedAsync, failures)]
                    : [],
                _ =>
                [
                    () => SafeCollectAsync(LoadFeaturedAsync, failures),
                    () => SafeCollectAsync(LoadTagsCategoriesAsync, failures),
                ],
            };

            if (sections.Length > 0)
            {
                await AsyncConcurrencyHelper.RunAsync(3, sections).ConfigureAwait(true);
            }

            if (failures.Count > 0)
            {
                ErrorMessage = $"部分内容加载失败（{failures.Count} 项）：{failures[0]}";
            }

            if (sections.Length == 0 || failures.Count < sections.Length)
            {
                _tabLoaded[tabIndex] = true;
                if (tabIndex == 0)
                {
                    RefreshOnEntry.MarkLoaded();
                }
            }

            StatusText = $"更新于 {DateTime.Now:HH:mm}";
        }
        catch (OperationCanceledException) { /* Account changed while loading. */ }
        catch (SolarApiException ex)
        {
            ErrorMessage = ex.ApiMessage ?? ex.Message;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void DismissError()
    {
        ErrorMessage = null;
    }

    private async Task LoadPublishersAsync()
    {
        var mineTask = FetchSectionAsync(() => _api.GetMyPublishersAsync());
        var invitesTask = FetchSectionAsync(() => _api.GetPublisherInvitesAsync());
        await Task.WhenAll(mineTask, invitesTask).ConfigureAwait(true);

        var (mine, mineError) = await mineTask.ConfigureAwait(true);
        if (mine is not null)
        {
            ReplaceAll(MyPublishers, mine.Select(ToPublisherItem));
            NotifyPublisherProperties();
        }

        var (invites, inviteError) = await invitesTask.ConfigureAwait(true);
        if (invites is not null)
        {
            ReplaceAll(PublisherInvites, invites.Select(m =>
            {
                var name = m.Publisher?.Name ?? m.PublisherId.ToString("D")[..8];
                return new SocialListItemViewModel(
                    name,
                    m.Publisher?.Nick ?? name,
                    $"受邀角色：{m.Role}",
                    "待处理邀请",
                    m)
                {
                    Slug = m.Publisher?.Name,
                };
            }));
            NotifyPublisherProperties();
        }

        var err = mineError ?? inviteError;
        if (err is not null)
        {
            throw err;
        }
    }

    private async Task LoadSubscriptionsAsync()
    {
        var pubsTask = FetchSectionAsync(() => _api.GetMyPublisherSubscriptionsAsync());
        var postsTask = FetchSectionAsync(() => _api.GetMyPostSubscriptionsAsync());
        await Task.WhenAll(pubsTask, postsTask).ConfigureAwait(true);

        var (pubs, pubsError) = await pubsTask.ConfigureAwait(true);
        if (pubs is not null)
        {
            ReplaceAll(PublisherSubscriptions, pubs.Select(s =>
            {
                var p = s.Publisher;
                return new SocialListItemViewModel(
                    s.Id.ToString("D"),
                    p?.Nick ?? p?.Name ?? s.PublisherId.ToString("D")[..8],
                    p?.Name is { } n ? $"@{n}" : string.Empty,
                    s.IsActive ? "订阅中" : "已结束",
                    s)
                {
                    Slug = p?.Name,
                };
            }));
            NotifySubscriptionProperties();
        }

        var (posts, postsError) = await postsTask.ConfigureAwait(true);
        if (posts is not null)
        {
            ReplaceAll(PostSubscriptions, posts.Select(s =>
            {
                var flags = new List<string>();
                if (s.NotifyReactions) flags.Add("互动");
                if (s.NotifyForwards) flags.Add("转发");
                if (s.NotifyEdits) flags.Add("编辑");
                var subtitle = flags.Count > 0 ? "提醒：" + string.Join(" · ", flags) : "已订阅更新";
                return new SocialListItemViewModel(
                    s.PostId.ToString("D"),
                    $"帖子 #{s.PostId.ToString("D")[..8]}",
                    subtitle,
                    s.CreatedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? string.Empty,
                    s);
            }));
            NotifySubscriptionProperties();
        }

        var effectivePostsError = postsError is { StatusCode: System.Net.HttpStatusCode.NotFound } ? null : postsError;
        var err = pubsError ?? effectivePostsError;
        if (err is not null)
        {
            throw err;
        }
    }

    private async Task LoadBookmarksAsync()
    {
        var list = await _api.GetBookmarkedPostsAsync(take: 40).ConfigureAwait(true);
        var prepared = await PostPrepPipeline.PrepareFeedBatchAsync(
            list,
            topLevelOnly: false,
            requireNonEmptyId: false,
            takeTailWhenOverMax: false,
            priority: WorkPriority.Normal).ConfigureAwait(true);
        ReplaceAll(Bookmarks, MaterializePostItems(prepared));
        NotifyBookmarkProperties();
    }

    private async Task LoadDraftsAsync()
    {
        var drafts = await _api.GetDraftPostsAsync(take: 30).ConfigureAwait(true);
        var prepared = await PostPrepPipeline.PrepareFeedBatchAsync(
            drafts,
            topLevelOnly: false,
            requireNonEmptyId: false,
            takeTailWhenOverMax: false,
            priority: WorkPriority.Normal).ConfigureAwait(true);
        ReplaceAll(Drafts, MaterializePostItems(prepared));
        NotifyDraftAndFeaturedProperties();
    }

    private async Task LoadFeaturedAsync()
    {
        var featured = await _api.GetFeaturedPostsAsync().ConfigureAwait(true);
        var prepared = await PostPrepPipeline.PrepareFeedBatchAsync(
            featured,
            topLevelOnly: false,
            requireNonEmptyId: false,
            takeTailWhenOverMax: false,
            priority: WorkPriority.High).ConfigureAwait(true);
        var prevSelectedId = SelectedAwardPost?.Id;
        ReplaceAll(Featured, MaterializePostItems(prepared));
        if (prevSelectedId is { } id && id != Guid.Empty)
        {
            SelectedAwardPost = Featured.FirstOrDefault(p => p.Id == id);
        }
        NotifyDraftAndFeaturedProperties();
    }

    private PostItemViewModel[] MaterializePostItems(IReadOnlyList<PreparedPostData> prepared)
    {
        var items = new PostItemViewModel[prepared.Count];
        for (var i = 0; i < prepared.Count; i++)
        {
            items[i] = new PostItemViewModel(prepared[i], _imageLoader);
        }

        _ = PostStickerHydrator.HydrateAsync(_stickerResolver, items);
        return items;
    }

    private async Task LoadTagsCategoriesAsync()
    {
        var tagsTask = FetchSectionAsync(() => _api.GetPostTagsAsync());
        var categoriesTask = FetchSectionAsync(() => _api.GetPostCategoriesAsync());
        await Task.WhenAll(tagsTask, categoriesTask).ConfigureAwait(true);

        var (tags, tagsError) = await tagsTask.ConfigureAwait(true);
        if (tags is not null)
        {
            ReplaceAll(Tags, tags.Take(80).Select(t => new SocialListItemViewModel(
                t.Slug ?? t.Id.ToString("D"),
                t.Name ?? t.Slug ?? "标签",
                t.Description ?? string.Empty,
                $"{t.Usage} 篇帖子" + (t.IsProtected ? " · 受保护" : string.Empty),
                t)
            {
                Slug = t.Slug,
            }));
            NotifyTagCategoryProperties();
        }

        var (cats, catsError) = await categoriesTask.ConfigureAwait(true);
        if (cats is not null)
        {
            ReplaceAll(Categories, cats.Take(80).Select(c => new SocialListItemViewModel(
                c.Slug ?? c.Id.ToString("D"),
                c.Name ?? c.Slug ?? "分类",
                c.Slug is { } slug ? $"/{slug}" : string.Empty,
                $"{c.Usage} 篇帖子",
                c)
            {
                Slug = c.Slug,
            }));
            NotifyTagCategoryProperties();
        }

        var err = tagsError ?? catsError;
        if (err is not null)
        {
            throw err;
        }
    }

    private async Task LoadStickersAsync()
    {
        var packs = await _api.GetMyStickerPacksAsync().ConfigureAwait(true);
        foreach (var ownership in packs)
        {
            _stickerResolver.RememberPack(ownership.Pack, ownership.Pack?.Stickers);
        }

        ReplaceAll(StickerPacks, packs.Select(o => new StickerPackItemViewModel(o, _imageLoader)));
        NotifyStickerProperties();
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SearchPublishersAsync()
    {
        var query = PublisherSearchQuery.Trim();
        var generation = Interlocked.Increment(ref _publisherSearchGeneration);
        if (string.IsNullOrWhiteSpace(query))
        {
            CancelCts(ref _publisherSearchCts);
            IsSearchingPublishers = false;
            SearchPublishers.Clear();
            HasSearchedPublishers = false;
            NotifySearchPublisherProperties();
            return;
        }

        var ct = ResetCts(ref _publisherSearchCts).Token;
        try
        {
            IsSearchingPublishers = true;
            HasSearchedPublishers = true;
            var list = await _api.SearchPublishersAsync(query, cancellationToken: ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _publisherSearchGeneration))
            {
                return;
            }

            ReplaceAll(SearchPublishers, list.Select(ToPublisherItem));
            NotifySearchPublisherProperties();
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _publisherSearchGeneration))
            {
                _toast.Error(ex.ApiMessage ?? ex.Message);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _publisherSearchGeneration))
            {
                _toast.Error(ex.Message);
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref _publisherSearchGeneration))
            {
                IsSearchingPublishers = false;
            }
        }
    }

    [RelayCommand]
    private void OpenPublisher(SocialListItemViewModel? item)
    {
        var name = item?.Slug ?? (item?.Payload as SnPublisher)?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            _toast.Warning("缺少发布者标识");
            return;
        }

        NavigateToPublisher?.Invoke(this, new PublisherNavArgs(name, item?.Title));
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task CreatePublisherAsync()
    {
        var handle = NewPublisherName.Trim();
        if (string.IsNullOrWhiteSpace(handle))
        {
            _toast.Warning("请填写发布者标识");
            return;
        }

        try
        {
            await _api.CreateIndividualPublisherAsync(new PublisherRequest
            {
                Name = handle,
                Nick = string.IsNullOrWhiteSpace(NewPublisherNick) ? handle : NewPublisherNick.Trim(),
            }).ConfigureAwait(true);
            _toast.Success("已创建发布者");
            NewPublisherName = string.Empty;
            NewPublisherNick = string.Empty;
            await SafeCollectAsync(LoadPublishersAsync, null).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task AcceptPublisherInviteAsync(SocialListItemViewModel? item)
    {
        var name = item?.Slug;
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        try
        {
            await _api.AcceptPublisherInviteAsync(name).ConfigureAwait(true);
            _toast.Success("已接受邀请");
            await SafeCollectAsync(LoadPublishersAsync, null).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task DeclinePublisherInviteAsync(SocialListItemViewModel? item)
    {
        var name = item?.Slug;
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        try
        {
            await _api.DeclinePublisherInviteAsync(name).ConfigureAwait(true);
            _toast.Success("已拒绝邀请");
            await SafeCollectAsync(LoadPublishersAsync, null).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task UnsubscribePublisherAsync(SocialListItemViewModel? item)
    {
        var name = item?.Slug;
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        try
        {
            await _api.UnsubscribePublisherAsync(name).ConfigureAwait(true);
            _toast.Success("已取消订阅");
            await SafeCollectAsync(LoadSubscriptionsAsync, null).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand]
    private void OpenPost(PostItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        NavigateToPost?.Invoke(this, item);
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task OpenSubscribedPostAsync(SocialListItemViewModel? item)
    {
        if (item?.Payload is not SnPostSubscription sub || sub.PostId == Guid.Empty)
        {
            return;
        }

        try
        {
            var post = await _api.GetPostAsync(sub.PostId).ConfigureAwait(true);
            NavigateToPost?.Invoke(this, new PostItemViewModel(post, _imageLoader));
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error("无法打开帖子：" + (ex.ApiMessage ?? ex.Message));
        }
        catch (Exception ex)
        {
            _toast.Error("无法打开帖子：" + ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task UnbookmarkPostAsync(PostItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            await _api.UnbookmarkPostAsync(item.Post.Id).ConfigureAwait(true);
            Bookmarks.Remove(item);
            NotifyBookmarkProperties();
            _toast.Success("已取消收藏");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand]
    private void OpenTagFeed(SocialListItemViewModel? item)
    {
        var slug = item?.Slug;
        if (string.IsNullOrWhiteSpace(slug))
        {
            return;
        }

        NavigateToFeed?.Invoke(
            this,
            new PostFeedNavArgs(PostFeedKind.Tag, slug, item?.Title ?? slug));
    }

    [RelayCommand]
    private void OpenCategoryFeed(SocialListItemViewModel? item)
    {
        var slug = item?.Slug;
        if (string.IsNullOrWhiteSpace(slug))
        {
            return;
        }

        NavigateToFeed?.Invoke(
            this,
            new PostFeedNavArgs(PostFeedKind.Category, slug, item?.Title ?? slug));
    }

    [RelayCommand]
    private void OpenCollectionFeed(SocialListItemViewModel? item)
    {
        var slug = item?.Slug;
        var pub = CollectionPublisherName?.Trim();
        if (string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(pub))
        {
            _toast.Warning("请先指定发布者标识与合集");
            return;
        }

        NavigateToFeed?.Invoke(
            this,
            new PostFeedNavArgs(PostFeedKind.Collection, slug, item?.Title, pub));
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SubscribeTagAsync(SocialListItemViewModel? item)
    {
        var slug = item?.Slug;
        if (string.IsNullOrWhiteSpace(slug))
        {
            return;
        }

        try
        {
            await _api.SubscribeTagAsync(slug).ConfigureAwait(true);
            _toast.Success($"已订阅标签 #{item?.Title ?? slug}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task UnsubscribeTagAsync(SocialListItemViewModel? item)
    {
        var slug = item?.Slug;
        if (string.IsNullOrWhiteSpace(slug))
        {
            return;
        }

        try
        {
            await _api.UnsubscribeTagAsync(slug).ConfigureAwait(true);
            _toast.Success($"已取消订阅标签 #{item?.Title ?? slug}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SubscribeCategoryAsync(SocialListItemViewModel? item)
    {
        var slug = item?.Slug;
        if (string.IsNullOrWhiteSpace(slug))
        {
            return;
        }

        try
        {
            await _api.SubscribeCategoryAsync(slug).ConfigureAwait(true);
            _toast.Success($"已订阅分类 {item?.Title ?? slug}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task UnsubscribeCategoryAsync(SocialListItemViewModel? item)
    {
        var slug = item?.Slug;
        if (string.IsNullOrWhiteSpace(slug))
        {
            return;
        }

        try
        {
            await _api.UnsubscribeCategoryAsync(slug).ConfigureAwait(true);
            _toast.Success($"已取消订阅分类 {item?.Title ?? slug}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadCollectionsAsync()
    {
        var pub = CollectionPublisherName.Trim();
        var generation = Interlocked.Increment(ref _collectionsGeneration);
        if (string.IsNullOrWhiteSpace(pub))
        {
            CancelCts(ref _collectionsCts);
            IsLoadingCollections = false;
            Collections.Clear();
            HasLoadedCollections = false;
            NotifyCollectionProperties();
            _toast.Warning("请先输入发布者标识");
            return;
        }

        var ct = ResetCts(ref _collectionsCts).Token;
        try
        {
            IsLoadingCollections = true;
            HasLoadedCollections = true;
            var list = await _api.GetPublisherCollectionsAsync(pub, ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _collectionsGeneration))
            {
                return;
            }

            ReplaceAll(Collections, list.Select(c => new SocialListItemViewModel(
                c.Slug ?? c.Id.ToString("D"),
                c.Name ?? c.Slug ?? "合集",
                c.Description ?? string.Empty,
                $"{c.ItemCount} 篇内容",
                c)
            {
                Slug = c.Slug,
            }));
            NotifyCollectionProperties();
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _collectionsGeneration))
            {
                _toast.Error(ex.ApiMessage ?? ex.Message);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _collectionsGeneration))
            {
                _toast.Error(ex.Message);
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref _collectionsGeneration))
            {
                IsLoadingCollections = false;
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SubscribeCollectionAsync(SocialListItemViewModel? item)
    {
        var pub = CollectionPublisherName.Trim();
        var slug = item?.Slug;
        if (string.IsNullOrWhiteSpace(pub) || string.IsNullOrWhiteSpace(slug))
        {
            return;
        }

        try
        {
            await _api.SubscribeCollectionAsync(pub, slug).ConfigureAwait(true);
            _toast.Success("已订阅合集");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SearchStickersAsync()
    {
        var query = (StickerSearchQuery ?? string.Empty).Trim();
        var generation = Interlocked.Increment(ref _stickerSearchGeneration);
        var ct = ResetCts(ref _stickerSearchCts).Token;
        try
        {
            IsSearchingStickers = true;
            HasSearchedStickers = true;

            var packsTask = FetchSectionAsync(() => _api.SearchStickerPacksAsync(query, cancellationToken: ct));
            var stickersTask = FetchSectionAsync(() => _api.SearchStickersAsync(query, cancellationToken: ct));
            await Task.WhenAll(packsTask, stickersTask).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _stickerSearchGeneration))
            {
                return;
            }

            var (packs, packsError) = await packsTask.ConfigureAwait(true);
            var (stickers, stickersError) = await stickersTask.ConfigureAwait(true);

            ReplaceAll(StickerSearch, packs is null
                ? []
                : packs.Select(pack => new StickerPackItemViewModel(pack, _imageLoader)));

            ReplaceAll(StickerSearchHits, stickers is null
                ? []
                : stickers
                    .OrderBy(x => x.Order)
                    .ThenBy(x => x.Name)
                    .Select(s => new StickerItemViewModel(s, _imageLoader)));

            NotifyStickerSearchProperties();

            if (packsError is not null || stickersError is not null)
            {
                var message = packsError?.ApiMessage ?? packsError?.Message
                    ?? stickersError?.ApiMessage ?? stickersError?.Message;
                _toast.Error(message ?? "贴纸搜索有部分失败");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _stickerSearchGeneration))
            {
                _toast.Error(ex.ApiMessage ?? ex.Message);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _stickerSearchGeneration))
            {
                _toast.Error(ex.Message);
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref _stickerSearchGeneration))
            {
                IsSearchingStickers = false;
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task OpenStickerPackAsync(StickerPackItemViewModel? item)
    {
        if (item is null || item.PackId == Guid.Empty)
        {
            return;
        }

        await LoadPackContentAsync(item.PackId, item.Title, item.Pack).ConfigureAwait(true);
    }

    public void OpenPackFromStickerHit(StickerItemViewModel? sticker)
    {
        if (sticker is null || sticker.PackId == Guid.Empty)
        {
            return;
        }

        _ = LoadPackContentAsync(sticker.PackId, sticker.Title, pack: null);
    }

    private async Task LoadPackContentAsync(Guid packId, string? title, StickerPack? pack = null)
    {
        if (packId == Guid.Empty)
        {
            return;
        }

        var generation = Interlocked.Increment(ref _openPackGeneration);
        var ct = ResetCts(ref _openPackCts).Token;
        try
        {
            IsLoadingPack = true;
            OpenPackStickers.Clear();
            OpenPackTitle = string.IsNullOrWhiteSpace(title) ? "贴纸包内容" : title;
            HasOpenPack = true;
            NotifyOpenPackProperties();

            var stickers = await _api.GetStickerPackContentAsync(packId, ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _openPackGeneration))
            {
                return;
            }

            _stickerResolver.RememberPack(pack, stickers);
            ReplaceAll(
                OpenPackStickers,
                stickers.OrderBy(x => x.Order).ThenBy(x => x.Name)
                    .Select(s => new StickerItemViewModel(s, _imageLoader)));
            NotifyOpenPackProperties();
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _openPackGeneration))
            {
                _toast.Error(ex.ApiMessage ?? ex.Message);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _openPackGeneration))
            {
                _toast.Error(ex.Message);
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref _openPackGeneration))
            {
                IsLoadingPack = false;
            }
        }
    }

    [RelayCommand]
    private void CloseOpenPack()
    {
        Interlocked.Increment(ref _openPackGeneration);
        CancelCts(ref _openPackCts);
        IsLoadingPack = false;
        HasOpenPack = false;
        OpenPackStickers.Clear();
        OpenPackTitle = string.Empty;
        NotifyOpenPackProperties();
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task OwnStickerPackAsync(StickerPackItemViewModel? item)
    {
        var packId = item?.PackId ?? Guid.Empty;
        if (packId == Guid.Empty)
        {
            return;
        }

        try
        {
            await _api.OwnStickerPackAsync(packId).ConfigureAwait(true);
            _toast.Success("已添加到我的贴纸包");
            await SafeCollectAsync(LoadStickersAsync, null).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadAwardsAsync()
    {
        var generation = Interlocked.Increment(ref _awardsGeneration);
        if (!Guid.TryParse(AwardPostIdText.Trim(), out var postId))
        {
            CancelCts(ref _awardsCts);
            IsLoadingAwards = false;
            Awards.Clear();
            HasLoadedAwards = false;
            NotifyAwardProperties();
            _toast.Warning("请先选择一篇帖子，或输入有效的帖子 ID");
            return;
        }

        var ct = ResetCts(ref _awardsCts).Token;
        try
        {
            IsLoadingAwards = true;
            var list = await _api.GetPostAwardsAsync(postId, cancellationToken: ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _awardsGeneration))
            {
                return;
            }

            ReplaceAll(Awards, list.Select(a => new SocialListItemViewModel(
                a.Id.ToString("D"),
                $"打赏 {a.Amount:0.##}",
                string.IsNullOrWhiteSpace(a.Message) ? "无留言" : a.Message!,
                a.CreatedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? string.Empty,
                a)));
            HasLoadedAwards = true;
            NotifyAwardProperties();
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _awardsGeneration))
            {
                _toast.Error(ex.ApiMessage ?? ex.Message);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _awardsGeneration))
            {
                _toast.Error(ex.Message);
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref _awardsGeneration))
            {
                IsLoadingAwards = false;
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task AwardPostAsync()
    {
        if (!Guid.TryParse(AwardPostIdText.Trim(), out var postId))
        {
            _toast.Warning("请先选择一篇帖子，或输入有效的帖子 ID");
            return;
        }

        if (!SphereAmountParser.TryParsePositiveAmount(AwardAmountText, out var amount))
        {
            _toast.Warning("请填写有效的打赏金额");
            return;
        }

        try
        {
            IsLoadingAwards = true;
            var result = await _api.AwardPostAsync(postId, new PostAwardRequest
            {
                Amount = amount,
                Attitude = 0,
                Message = string.IsNullOrWhiteSpace(AwardMessage) ? null : AwardMessage.Trim(),
            }).ConfigureAwait(true);
            MonetizeStatus = result.OrderId == Guid.Empty
                ? $"已打赏 {amount:0.##}"
                : $"打赏成功 · 订单号 {result.OrderId.ToString("D")[..8]}";
            _toast.Success("打赏成功");
            AwardMessage = string.Empty;
            await LoadAwardsAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            MonetizeStatus = $"打赏失败：{ex.ApiMessage ?? ex.Message}";
            _toast.Error(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            MonetizeStatus = $"打赏失败：{ex.Message}";
            _toast.Error(ex.Message);
        }
        finally
        {
            IsLoadingAwards = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SponsorPostAsync()
    {
        if (!Guid.TryParse(AwardPostIdText.Trim(), out var postId))
        {
            _toast.Warning("请先选择一篇帖子，或输入有效的帖子 ID");
            return;
        }

        if (!SphereAmountParser.TryParsePositiveAmount(SponsorAmountText, out var amount))
        {
            _toast.Warning("请填写有效的赞助金额");
            return;
        }

        try
        {
            IsLoadingAwards = true;
            var result = await _api.SponsorPostAsync(postId, new PostSponsorRequest { Amount = amount }).ConfigureAwait(true);
            var confirmedAmount = result.Amount > 0 ? result.Amount : amount;
            MonetizeStatus = result.OrderId == Guid.Empty
                ? $"已赞助 {confirmedAmount:0.##}"
                : $"赞助成功 · {confirmedAmount:0.##} · 订单号 {result.OrderId.ToString("D")[..8]}";
            _toast.Success("赞助成功");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            MonetizeStatus = $"赞助失败：{ex.ApiMessage ?? ex.Message}";
            _toast.Error(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            MonetizeStatus = $"赞助失败：{ex.Message}";
            _toast.Error(ex.Message);
        }
        finally
        {
            IsLoadingAwards = false;
        }
    }

    private void NotifyPublisherProperties()
    {
        OnPropertyChanged(nameof(MyPublishersVisibility));
        OnPropertyChanged(nameof(MyPublishersEmptyVisibility));
        OnPropertyChanged(nameof(MyPublishersCountText));
        OnPropertyChanged(nameof(PublisherInvitesSectionVisibility));
    }

    private void NotifySearchPublisherProperties()
    {
        OnPropertyChanged(nameof(SearchPublishersSectionVisibility));
        OnPropertyChanged(nameof(SearchPublishersVisibility));
        OnPropertyChanged(nameof(SearchPublishersEmptyVisibility));
    }

    private void NotifyCollectionProperties()
    {
        OnPropertyChanged(nameof(CollectionsSectionVisibility));
        OnPropertyChanged(nameof(CollectionsVisibility));
        OnPropertyChanged(nameof(CollectionsEmptyVisibility));
    }

    private void NotifySubscriptionProperties()
    {
        OnPropertyChanged(nameof(PublisherSubscriptionsVisibility));
        OnPropertyChanged(nameof(PublisherSubscriptionsEmptyVisibility));
        OnPropertyChanged(nameof(PostSubscriptionsVisibility));
        OnPropertyChanged(nameof(PostSubscriptionsEmptyVisibility));
    }

    private void NotifyBookmarkProperties()
    {
        OnPropertyChanged(nameof(BookmarksVisibility));
        OnPropertyChanged(nameof(BookmarksEmptyVisibility));
        OnPropertyChanged(nameof(BookmarksCountText));
    }

    private void NotifyDraftAndFeaturedProperties()
    {
        OnPropertyChanged(nameof(DraftsVisibility));
        OnPropertyChanged(nameof(DraftsEmptyVisibility));
        OnPropertyChanged(nameof(DraftsCountText));
        OnPropertyChanged(nameof(FeaturedVisibility));
        OnPropertyChanged(nameof(FeaturedEmptyVisibility));
        OnPropertyChanged(nameof(FeaturedCountText));
    }

    private void NotifyTagCategoryProperties()
    {
        OnPropertyChanged(nameof(TagsVisibility));
        OnPropertyChanged(nameof(TagsEmptyVisibility));
        OnPropertyChanged(nameof(TagsCountText));
        OnPropertyChanged(nameof(CategoriesVisibility));
        OnPropertyChanged(nameof(CategoriesEmptyVisibility));
        OnPropertyChanged(nameof(CategoriesCountText));
    }

    private void NotifyStickerProperties()
    {
        OnPropertyChanged(nameof(StickerPacksVisibility));
        OnPropertyChanged(nameof(StickerPacksEmptyVisibility));
        OnPropertyChanged(nameof(StickerPacksCountText));
    }

    private void NotifyStickerSearchProperties()
    {
        OnPropertyChanged(nameof(StickerSearchResultsVisibility));
        OnPropertyChanged(nameof(StickerSearchVisibility));
        OnPropertyChanged(nameof(StickerSearchHitsVisibility));
        OnPropertyChanged(nameof(StickerSearchEmptyVisibility));
    }

    private void NotifyOpenPackProperties()
    {
        OnPropertyChanged(nameof(OpenPackStickersVisibility));
        OnPropertyChanged(nameof(OpenPackEmptyVisibility));
    }

    private void NotifyAwardProperties()
    {
        OnPropertyChanged(nameof(AwardsVisibility));
        OnPropertyChanged(nameof(AwardsEmptyVisibility));
        OnPropertyChanged(nameof(AwardsEmptyHint));
    }

    private static void ReplaceAll<T>(RangeObservableCollection<T> target, IEnumerable<T> items)
        => target.ReplaceAll(items);

    private static SocialListItemViewModel ToPublisherItem(SnPublisher p)
    {
        var typeLabel = p.Type switch
        {
            PublisherType.Individual => "个人发布者",
            PublisherType.Organization => "组织发布者",
            _ => "发布者",
        };

        var meta = p.Rating > 0 ? $"{typeLabel} · 评分 {p.Rating:0.#}" : typeLabel;
        return new SocialListItemViewModel(
            p.Id.ToString("D"),
            p.Nick ?? p.Name ?? "发布者",
            p.Name is { } n ? $"@{n}" : string.Empty,
            meta,
            p)
        {
            Slug = p.Name,
        };
    }

    private static async Task<(T? Value, SolarApiException? Error)> FetchSectionAsync<T>(Func<Task<T>> fetch)
        where T : class
    {
        try
        {
            return (await fetch().ConfigureAwait(false), null);
        }
        catch (SolarApiException ex)
        {
            return (null, ex);
        }
    }

    private static async Task SafeCollectAsync(Func<Task> action, List<string>? failures)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SolarApiException ex)
        {
            failures?.Add(ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            failures?.Add(ex.Message);
        }
    }
}
