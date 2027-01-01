using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

/// <summary>
/// Home hub: personal growth + social (Passport).
/// Sections: overview, people, friends, realms, growth, calendar, tickets.
/// </summary>
public partial class HomeViewModel : ObservableObject
{
    private readonly ISolarApiClient _api;
    private readonly IAuthService _authService;
    private readonly AuthSessionGate _authSession;
    private readonly IToastService _toast;
    private readonly IStickerResolverService _stickerResolver;
    private readonly ChatViewModel _chat;
    private readonly HashSet<int> _loadedSections = [];
    private readonly NavigationRefresh _overviewRefresh = new(TimeSpan.FromMinutes(5));
    private readonly HashSet<int> _failedSections = [];
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    private SnAccount? _me;
    private SnAccountProfile? _profile;
    private Guid? _viewingAccountId;

    public HomeViewModel(
        ISolarApiClient api,
        IAuthService authService,
        AuthSessionGate authSession,
        IToastService toast,
        ChatViewModel chat,
        WeatherViewModel weather,
        DysonFileImageLoader imageLoader,
        IChatDataCache chatCache,
        IStickerResolverService stickerResolver)
    {
        _api = api;
        _authService = authService;
        _authSession = authSession;
        _toast = toast;
        _chat = chat;
        Weather = weather;
        _dashboardImageLoader = imageLoader;
        _chatCache = chatCache;
        _stickerResolver = stickerResolver;
    }

    /// <summary>Page navigates to UserProfilePage.</summary>
    public event EventHandler<UserProfileNavArgs>? NavigateToUserProfile;

    /// <summary>Page navigates to RealmDetailPage.</summary>
    public event EventHandler<RealmDetailNavArgs>? NavigateToRealmDetail;

    /// <summary>Page navigates to ChatDetailPage after DM is ready.</summary>
    public event EventHandler<ChatRoomListItem>? NavigateToChatDetail;

    [ObservableProperty]
    public partial string Title { get; set; } = "首页 · 个人与社交";

    [ObservableProperty]
    public partial string WelcomeText { get; set; } = "正在加载…";

    [ObservableProperty]
    public partial string LevelText { get; set; } = "-";

    [ObservableProperty]
    public partial string CreditsText { get; set; } = "-";

    [ObservableProperty]
    public partial string ProgressText { get; set; } = "-";

    [ObservableProperty]
    public partial double LevelProgress { get; set; }

    [ObservableProperty]
    public partial string AchievementStatsText { get; set; } = "-";

    [ObservableProperty]
    public partial string OverviewMeta { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial string? InfoMessage { get; set; }

    [ObservableProperty]
    public partial int SelectedSectionIndex { get; set; }

    // Latch non-default Pivot tabs on first visit so initial HomePage load skips ~600 lines of XAML.
    [ObservableProperty]
    public partial bool IsPeopleSectionLoaded { get; set; }

    [ObservableProperty]
    public partial bool IsFriendsSectionLoaded { get; set; }

    [ObservableProperty]
    public partial bool IsRealmsSectionLoaded { get; set; }

    [ObservableProperty]
    public partial bool IsGrowthSectionLoaded { get; set; }

    [ObservableProperty]
    public partial bool IsCalendarSectionLoaded { get; set; }

    [ObservableProperty]
    public partial bool IsTicketsSectionLoaded { get; set; }

    partial void OnSelectedSectionIndexChanged(int value)
    {
        switch (value)
        {
            case 1: IsPeopleSectionLoaded = true; break;
            case 2: IsFriendsSectionLoaded = true; break;
            case 3: IsRealmsSectionLoaded = true; break;
            case 4: IsGrowthSectionLoaded = true; break;
            case 5: IsCalendarSectionLoaded = true; break;
            case 6: IsTicketsSectionLoaded = true; break;
        }
    }

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProfileLookupName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ViewedProfileTitle { get; set; } = "选择用户查看资料";

    [ObservableProperty]
    public partial string ViewedProfileBody { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ViewedProfileMeta { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RelationshipActionHint { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProfileDataVisibility))]
    [NotifyPropertyChangedFor(nameof(ProfilePromptVisibility))]
    public partial bool HasViewedProfile { get; set; }

    public Visibility ProfileDataVisibility =>
        HasViewedProfile ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ProfilePromptVisibility =>
        HasViewedProfile ? Visibility.Collapsed : Visibility.Visible;

    public ObservableCollection<UserSearchResultItem> SearchResults { get; } = [];
    public ObservableCollection<SocialListItemViewModel> ViewedBadges { get; } = [];
    public ObservableCollection<SocialListItemViewModel> ViewedBoard { get; } = [];
    public ObservableCollection<SocialListItemViewModel> ViewedConnections { get; } = [];

    public RangeObservableCollection<SocialListItemViewModel> FriendRequests { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> Friends { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> CloseFriends { get; } = [];

    [ObservableProperty]
    public partial string FriendsSummary { get; set; } = string.Empty;

    public RangeObservableCollection<SocialListItemViewModel> MyRealms { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> PublicRealms { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> RealmInvites { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> SelectedRealmMembers { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> SelectedRealmPermissions { get; } = [];

    [ObservableProperty]
    public partial string RealmQuotaText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedRealmSlug { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewRealmSlug { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewRealmName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string InviteUserId { get; set; } = string.Empty;

    public RangeObservableCollection<SocialListItemViewModel> Badges { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> BoardItems { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> LevelingRecords { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> CreditRecords { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> Achievements { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> Quests { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> Grants { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> ActionLogs { get; } = [];

    public RangeObservableCollection<SocialListItemViewModel> CalendarEvents { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> CountdownItems { get; } = [];
    public RangeObservableCollection<SocialListItemViewModel> NotableDays { get; } = [];

    [ObservableProperty]
    public partial string CalendarDayText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewEventTitle { get; set; } = string.Empty;

    public RangeObservableCollection<SocialListItemViewModel> Tickets { get; } = [];

    [ObservableProperty]
    public partial string TicketCountText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewTicketTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewTicketContent { get; set; } = string.Empty;

    // —— 趣味 extras: fortune / IP / notable-days / rewind / spells ——

    public ObservableCollection<SocialListItemViewModel> FortuneItems { get; } = [];
    public ObservableCollection<SocialListItemViewModel> UserNotableDays { get; } = [];

    [ObservableProperty]
    public partial string FortuneText { get; set; } = "点击抽签获取运势…";

    [ObservableProperty]
    public partial string FortuneSourceText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string IpCheckText { get; set; } = "尚未检测";

    [ObservableProperty]
    public partial string IpGeoText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RewindSummary { get; set; } = "尚未加载年度回顾";

    [ObservableProperty]
    public partial string RewindCodeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RewindLookupCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double RewindYear { get; set; } = DateTime.Now.Year;

    [ObservableProperty]
    public partial string NewNotableName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewNotableDescription { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SpellWord { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SpellPassword { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SpellResultText { get; set; } = string.Empty;

    public async Task InitializeAsync()
    {
        try
        {
            await Task.WhenAll(
                LoadSectionAsync(SelectedSectionIndex),
                _dashboardRefresh.IsDue ? LoadDashboardAsync() : Task.CompletedTask).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    public async Task LoadSectionAsync(int sectionIndex)
    {
        if (sectionIndex is < 0 or > 6)
        {
            return;
        }

        var session = _authSession.Version;
        EnsureCacheSession(session);
        // Show the last snapshot right away: other sections may hold the load gate for a while
        // (slow or offline network), and the live request below replaces it when it lands.
        if (!_loadedSections.Contains(sectionIndex) && !HasLiveSectionData(sectionIndex))
        {
            await PrimeSectionFromCacheAsync(sectionIndex, session).ConfigureAwait(true);
        }

        await _loadGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (session != _authSession.Version || _authSession.IsTransitioning
                || (_loadedSections.Contains(sectionIndex) && (sectionIndex != 0 || !_overviewRefresh.IsDue)))
            {
                return;
            }

            IsBusy = true;
            ErrorMessage = null;

            await LoadSectionCoreAsync(sectionIndex);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsBusy = false;
            _loadGate.Release();
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadAsync()
    {
        var session = _authSession.Version;
        EnsureCacheSession(session);
        await _loadGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (session != _authSession.Version || _authSession.IsTransitioning) return;
            IsBusy = true;
            ErrorMessage = null;
            InfoMessage = null;
            var sections = _loadedSections.Concat(_failedSections).Append(SelectedSectionIndex)
                .Where(index => index > 0 && index <= 6).Distinct().Order().ToArray();
            var loads = new List<Task> { LoadSectionCoreAsync(0), LoadDashboardAsync() };
            loads.AddRange(sections.Select(LoadSectionCoreAsync));
            await Task.WhenAll(loads);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
            _loadGate.Release();
        }
    }

    private async Task LoadSectionCoreAsync(int sectionIndex)
    {
        MarkSectionLiveStarted(sectionIndex);
        _loadedSections.Remove(sectionIndex);
        _failedSections.Remove(sectionIndex);
        try
        {
            if (GetSectionLoader(sectionIndex) is { } load)
                await load();
            if (!_failedSections.Contains(sectionIndex))
            {
                MarkSectionLiveArrived(sectionIndex);
                _loadedSections.Add(sectionIndex);
                if (sectionIndex == 0) _overviewRefresh.MarkLoaded();
            }
        }
        catch (OperationCanceledException)
        {
            _failedSections.Add(sectionIndex);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            ReportSectionError(sectionIndex, ex);
            if (sectionIndex == 0)
                WelcomeText = _authService.CurrentAccount is { } account
                    ? $"离线缓存：{account.Nick ?? account.Name}"
                    : "无法加载首页数据";
        }
    }

    private void ReportSectionError(int sectionIndex, Exception ex)
    {
        _loadedSections.Remove(sectionIndex);
        _failedSections.Add(sectionIndex);
        ErrorMessage = $"加载未完成，请刷新重试。{ex.Message}";
    }

    private Func<Task>? GetSectionLoader(int sectionIndex) => sectionIndex switch
    {
        0 => LoadOverviewSectionAsync,
        // The people tab has no initial request, but it still needs a loader entry
        // so its first visit is tracked consistently with the other lazy sections.
        1 => LoadPeopleAsync,
        2 => LoadFriendsAsync,
        3 => LoadRealmsAsync,
        4 => LoadGrowthAsync,
        5 => LoadCalendarAsync,
        6 => LoadTicketsAsync,
        _ => null,
    };

    private Task LoadPeopleAsync()
    {
        // Search and profile preview are user initiated. Keep their collections
        // intact when the tab is revisited instead of presenting stale loading UI.
        return Task.CompletedTask;
    }

    private async Task LoadOverviewSectionAsync()
    {
        await Task.WhenAll(LoadOverviewAsync(), LoadOverviewExtrasAsync());
    }

    private async Task LoadOverviewExtrasAsync()
    {
        await Task.WhenAll(LoadFortunePreviewAsync(), LoadIpCheckAsync()).ConfigureAwait(true);
    }

    private async Task LoadOverviewAsync()
    {
        var session = _authSession.Version;
        var cacheKey = HomeCacheKey(HomeCacheKeys.Overview);
        var meTask = StartFetch(async () =>
        {
            try
            {
                return await _api.GetPassportMeAsync().ConfigureAwait(true);
            }
            catch (SolarApiException)
            {
                return await _api.GetMeAsync().ConfigureAwait(true);
            }
        });
        if (_me is null && !HasLiveSectionData(0))
        {
            await TryApplyCachedAsync<HomeOverviewSnapshot>(cacheKey, session, meTask, cached =>
            {
                if (_me is not null || HasLiveSectionData(0) || cached.Me is not { } cachedMe
                    || cachedMe.Id != _authService.CurrentAccount?.Id) return;
                _me = cachedMe;
                _profile = cached.Profile ?? cachedMe.Profile;
                ApplyOverviewHeader(cachedMe);
                if (cached.Stats is { } cachedStats) ApplyAchievementStats(cachedStats);
                UpdateOverviewMeta();
            }, sectionIndex: 0);
        }

        var me = await meTask.ConfigureAwait(true);

        _authSession.ThrowIfChanged(session);
        MarkSectionLiveArrived(0);
        var previousProfile = me.Id == _me?.Id ? _profile : null;
        var profileTask = me.Profile is { } existingProfile
            ? Task.FromResult<(SnAccountProfile? Value, SolarApiException? Error)>((existingProfile, null))
            : CaptureSectionAsync(() => _api.GetMyProfileAsync());
        var statsTask = CaptureSectionAsync(() => _api.GetMyAchievementStatsAsync());
        await Task.WhenAll(profileTask, statsTask).ConfigureAwait(true);
        _authSession.ThrowIfChanged(session);
        var (loadedProfile, profileError) = await profileTask.ConfigureAwait(true);
        _me = me;
        _profile = profileError is null ? loadedProfile ?? me.Profile : previousProfile;
        if (profileError is not null) ReportSectionError(0, profileError);

        ApplyOverviewHeader(me);

        var (stats, statsError) = await statsTask.ConfigureAwait(true);
        if (statsError is not null)
        {
            ReportSectionError(0, statsError);
            if (AchievementStatsText == "-") AchievementStatsText = "成就未加载";
        }
        else
        {
            ApplyAchievementStats(stats);
        }

        UpdateOverviewMeta();
        if (profileError is null && statsError is null)
            SaveCached(cacheKey, new HomeOverviewSnapshot { Me = me, Profile = _profile, Stats = stats });
    }

    private void ApplyOverviewHeader(SnAccount me)
    {
        var name = me.Nick ?? me.Name ?? "User";
        WelcomeText = $"欢迎回来，{name}";
        LevelText = $"Lv{_profile?.Level ?? 0} · Perk {me.PerkLevel}";
        CreditsText = $"社交积分 {_profile?.SocialCredits:0.##}（Lv{_profile?.SocialCreditsLevel ?? 0}）";
        var progress = Math.Clamp(_profile?.LevelingProgress ?? 0, 0, 1);
        LevelProgress = progress;
        ProgressText = $"经验进度 {(progress * 100):0.#}% · EXP {_profile?.Experience ?? 0}";
    }

    private void ApplyAchievementStats(ProgressionAchievementStats? stats)
    {
        AchievementStatsText = stats is null
            ? "成就数据暂无"
            : $"成就 {stats.CompletedCount}/{stats.TotalCount}（{stats.CompletionPercentage:0.#}%）";
    }

    private void UpdateOverviewMeta()
    {
        if (_me is not { } me) return;
        OverviewMeta = $"@{me.Name} · 未读会话 {_unreadRooms?.ToString() ?? "—"}" +
            (string.IsNullOrWhiteSpace(_profile?.Bio) ? string.Empty : $"\n{_profile.Bio}");
    }

    private async Task LoadFriendsAsync()
    {
        await Task.WhenAll(
            FillListAsync(2, () => _api.GetRelationshipRequestsAsync(), FriendRequests, MapFriendRequest, HomeCacheKeys.FriendRequests),
            FillListAsync(2, FetchFriendsAsync, Friends, MapFriend, HomeCacheKeys.Friends),
            FillListAsync(2, () => _api.GetCloseFriendsAsync(), CloseFriends, MapCloseFriend, HomeCacheKeys.CloseFriends));
        UpdateFriendsSummary();
    }

    private void UpdateFriendsSummary()
        => FriendsSummary = $"好友 {Friends.Count} · 请求 {FriendRequests.Count} · 密友 {CloseFriends.Count}";

    private async Task<List<HomeFriendCacheEntry>> FetchFriendsAsync()
    {
        var session = _authSession.Version;
        List<FriendOverviewItem> overview;
        try
        {
            overview = await _api.GetFriendsOverviewAsync(includeOffline: true);
        }
        catch (SolarApiException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound)
        {
            overview = [];
        }

        _authSession.ThrowIfChanged(session);
        if (overview.Count > 0)
        {
            return overview.Where(friend => friend.Account is not null)
                .Select(friend => new HomeFriendCacheEntry { Overview = friend }).ToList();
        }

        var relationships = await _api.GetRelationshipsAsync(take: 50);
        _authSession.ThrowIfChanged(session);
        return relationships.Where(relationship => relationship.Status == RelationshipStatus.Friend)
            .Select(relationship => new HomeFriendCacheEntry { Relationship = relationship }).ToList();
    }

    private SocialListItemViewModel MapFriend(HomeFriendCacheEntry entry)
    {
        if (entry.Overview is { Account: { } account } friend)
        {
            return new SocialListItemViewModel(account.Id.ToString("D"), account.Nick ?? account.Name ?? "User",
                account.Name is { } name ? $"@{name}" : account.Id.ToString("D")[..8],
                friend.Status?.Attitude.ToString() ?? "-", friend) { AccountId = account.Id };
        }

        var relationship = entry.Relationship ?? new SnAccountRelationship();
        var other = PickOther(relationship);
        var otherId = other?.Id ?? relationship.RelatedId;
        return new SocialListItemViewModel(otherId.ToString("D"), other?.Nick ?? other?.Name ?? relationship.Alias ?? "Friend",
            other?.Name is { } otherName ? $"@{otherName}" : relationship.Alias ?? "",
            relationship.Status.ToString(), relationship) { AccountId = otherId };
    }

    private Task LoadRealmsAsync()
        => Task.WhenAll(
            FillListAsync(3, () => _api.GetMyRealmsAsync(), MyRealms, MapMyRealm, HomeCacheKeys.MyRealms),
            FillListAsync(3, () => _api.GetRealmInvitesAsync(), RealmInvites, MapRealmInvite, HomeCacheKeys.RealmInvites),
            RefreshPublicRealmsAsync(),
            RefreshRealmQuotaAsync());

    private async Task RefreshPublicRealmsAsync()
    {
        try
        {
            await AppendPublicRealmsAsync(replace: true);
        }
        catch (Exception ex) when (ex is SolarApiException or System.Text.Json.JsonException)
        {
            ReportSectionError(3, ex);
        }
    }

    private async Task RefreshRealmQuotaAsync()
    {
        var session = _authSession.Version;
        var cacheKey = HomeCacheKey(HomeCacheKeys.RealmQuota);
        var quotaTask = StartFetch(() => _api.GetRealmQuotaAsync());
        if (string.IsNullOrEmpty(RealmQuotaText) && !HasLiveSectionData(3))
        {
            await TryApplyCachedAsync<RealmQuotaResponse>(cacheKey, session, quotaTask, cached =>
            {
                if (string.IsNullOrEmpty(RealmQuotaText) && !HasLiveSectionData(3))
                    RealmQuotaText = FormatRealmQuota(cached);
            }, sectionIndex: 3);
        }

        try
        {
            var quota = await quotaTask;
            _authSession.ThrowIfChanged(session);
            MarkSectionLiveArrived(3);
            RealmQuotaText = FormatRealmQuota(quota);
            if (quota is not null) SaveCached(cacheKey, quota);
        }
        catch (SolarApiException ex)
        {
            ReportSectionError(3, ex);
        }
    }

    private static string FormatRealmQuota(RealmQuotaResponse? quota) => quota is null
        ? "Quota unknown"
        : $"领域配额 {quota.Used}/{quota.Total}（剩余 {quota.Remaining}）";

    private async Task LoadGrowthAsync()
    {
        await Task.WhenAll(
            FillListAsync(4, () => _api.GetMyBadgesAsync(), Badges, MapBadge, HomeCacheKeys.Badges),
            FillListAsync(4, () => _api.GetMyBoardAsync(), BoardItems, MapBoardItem, HomeCacheKeys.Board),
            FillListAsync(4, () => _api.GetMyLevelingAsync(take: 30), LevelingRecords, MapLevelingRecord, HomeCacheKeys.Leveling),
            FillListAsync(4, () => _api.GetMyCreditsHistoryAsync(take: 30), CreditRecords, MapCreditRecord, HomeCacheKeys.Credits),
            FillListAsync(4, () => _api.GetMyAchievementsAsync(), Achievements, MapAchievement, HomeCacheKeys.Achievements),
            FillListAsync(4, () => _api.GetMyQuestsAsync(), Quests, MapQuest, HomeCacheKeys.Quests),
            FillListAsync(4, () => _api.GetMyProgressGrantsAsync(), Grants, MapGrant, HomeCacheKeys.Grants),
            FillListAsync(4, () => _api.GetMyActionsAsync(take: 30), ActionLogs, MapActionLog, HomeCacheKeys.Actions)).ConfigureAwait(true);
    }

    private Task LoadCalendarAsync()
        => Task.WhenAll(LoadCalendarDayAsync(),
            FillListAsync(5, () => _api.GetMyCalendarCountdownAsync(), CountdownItems, MapCountdown, HomeCacheKeys.Countdown));

    private async Task LoadCalendarDayAsync()
    {
        var session = _authSession.Version;
        var dayKey = HomeCacheKey(HomeCacheKeys.CalendarDay);
        var eventsKey = HomeCacheKey(HomeCacheKeys.CalendarEvents);
        var dayTask = CaptureSectionAsync(() => _api.GetMyCalendarDayAsync());
        if (NotableDays.Count == 0 && CalendarEvents.Count == 0 && !HasLiveSectionData(5))
        {
            // Notable days are date specific: only reuse a snapshot taken today.
            await TryApplyCachedAsync<DailyEventResponse>(dayKey, session, dayTask, cached =>
            {
                if (!HasLiveSectionData(5) && cached.Date?.ToLocalTime().Date == DateTime.Today && NotableDays.Count == 0)
                {
                    ApplyCalendarDay(cached);
                    if (cached.UserEvents is { Count: > 0 } cachedEvents)
                        CalendarEvents.ReplaceAll(cachedEvents.Select(ToEventItem).ToArray());
                }
            }, sectionIndex: 5);
            if (CalendarEvents.Count == 0 && !HasLiveSectionData(5))
            {
                await TryApplyCachedAsync<List<SnUserCalendarEvent>>(eventsKey, session, dayTask, cached =>
                {
                    if (!HasLiveSectionData(5) && CalendarEvents.Count == 0)
                        CalendarEvents.ReplaceAll(cached.Select(ToEventItem).ToArray());
                }, sectionIndex: 5);
            }
        }

        var (day, dayError) = await dayTask;
        _authSession.ThrowIfChanged(session);
        if (dayError is not null)
        {
            ReportSectionError(5, dayError);
        }
        else
        {
            MarkSectionLiveArrived(5);
            ApplyCalendarDay(day);
            if (day is not null) SaveCached(dayKey, day);
        }

        if (day?.UserEvents is { Count: > 0 } dayEvents)
        {
            CalendarEvents.ReplaceAll(dayEvents.Select(ToEventItem).ToArray());
            return;
        }

        var (events, eventsError) = await CaptureSectionAsync(() => _api.GetMyCalendarEventsAsync());
        _authSession.ThrowIfChanged(session);
        if (eventsError is not null)
        {
            ReportSectionError(5, eventsError);
        }
        else if (events is not null)
        {
            CalendarEvents.ReplaceAll(events.Select(ToEventItem).ToArray());
            SaveCached(eventsKey, events);
        }
    }

    private void ApplyCalendarDay(DailyEventResponse? day)
    {
        CalendarDayText = day?.Date?.ToString("D") ?? DateTimeOffset.Now.ToString("D");
        NotableDays.ReplaceAll((day?.NotableDays ?? []).Select(notable => new SocialListItemViewModel(
            notable.OccurrenceKey ?? Guid.NewGuid().ToString("N"),
            notable.LocalName ?? notable.GlobalName ?? "Notable day",
            notable.Description ?? notable.CountryCode ?? "",
            notable.Date?.ToLocalTime().ToString("d") ?? "",
            notable)).ToArray());
    }

    /// <summary>Fortune · IP · user notable-days · rewind · spells.</summary>
    private async Task LoadFunExtrasAsync()
    {
        await Task.WhenAll(
            LoadFortunePreviewAsync(),
            LoadIpCheckAsync(),
            LoadUserNotableDaysAsync(),
            LoadRewindAsync()).ConfigureAwait(true);
    }

    private async Task LoadFortunePreviewAsync()
    {
        var session = _authSession.Version;
        try
        {
            var list = await _api.GetRandomFortuneAsync("zh").ConfigureAwait(true);
            if (list.Count == 0)
            {
                list = await _api.GetFortuneSayingsAsync().ConfigureAwait(true);
            }

            _authSession.ThrowIfChanged(session);
            FortuneItems.Clear();
            foreach (var f in list.Take(8))
            {
                FortuneItems.Add(new SocialListItemViewModel(
                    Guid.NewGuid().ToString("N"),
                    f.Content ?? "…",
                    f.Source ?? "",
                    f.Language ?? "",
                    f));
            }

            if (list.Count > 0)
            {
                ApplyFortune(list[0]);
            }
        }
        catch (SolarApiException ex)
        {
            FortuneText = "运势暂不可用";
            FortuneSourceText = ex.ApiMessage ?? ex.Message;
        }
    }

    private void ApplyFortune(FortuneSaying f)
    {
        FortuneText = string.IsNullOrWhiteSpace(f.Content) ? "（空）" : f.Content!;
        FortuneSourceText = string.IsNullOrWhiteSpace(f.Source)
            ? (f.Language ?? "运势")
            : $"{f.Source} · {f.Language}";
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task DrawFortuneAsync()
    {
        try
        {
            IsBusy = true;
            var list = await _api.GetRandomFortuneAsync("zh").ConfigureAwait(true);
            if (list.Count == 0)
            {
                _toast.Show("没有抽到运势");
                return;
            }

            ApplyFortune(list[0]);
            FortuneItems.Clear();
            foreach (var f in list.Take(8))
            {
                FortuneItems.Add(new SocialListItemViewModel(
                    Guid.NewGuid().ToString("N"),
                    f.Content ?? "…",
                    f.Source ?? "",
                    f.Language ?? "",
                    f));
            }

            _toast.Success("已抽签");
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
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadIpCheckAsync()
    {
        try
        {
            var ip = await _api.GetIpCheckAsync().ConfigureAwait(true);
            var geo = ip?.Geo ?? await _api.GetIpGeoAsync().ConfigureAwait(true);
            var client = ip?.ClientIp ?? ip?.RemoteIp ?? ip?.XRealIp ?? ip?.CfConnectingIp ?? "—";
            IpCheckText = $"IP：{client}";
            if (geo is not null)
            {
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(geo.Country))
                {
                    parts.Add(geo.Country!);
                }

                if (!string.IsNullOrWhiteSpace(geo.Subdivision))
                {
                    parts.Add(geo.Subdivision!);
                }

                if (!string.IsNullOrWhiteSpace(geo.City))
                {
                    parts.Add(geo.City!);
                }

                if (!string.IsNullOrWhiteSpace(geo.TimeZone))
                {
                    parts.Add(geo.TimeZone!);
                }

                if (geo.Latitude is not null && geo.Longitude is not null)
                {
                    parts.Add($"{geo.Latitude:F2}, {geo.Longitude:F2}");
                }

                IpGeoText = parts.Count > 0 ? string.Join(" · ", parts) : "地理信息未知";
            }
            else
            {
                IpGeoText = ip is null
                    ? "当前服务未提供 IP 明细（可查看天气/网络状态）"
                    : "无 Geo 数据";
            }
        }
        catch (SolarApiException)
        {
            IpCheckText = "IP 明细暂不可用";
            IpGeoText = "当前服务未授权 IP 检测，请稍后重试";
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task RefreshIpCheckAsync()
    {
        try
        {
            IsBusy = true;
            await LoadIpCheckAsync().ConfigureAwait(true);
            _toast.Success("IP 已刷新");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadUserNotableDaysAsync()
    {
        var session = _authSession.Version;
        try
        {
            var list = await _api.GetNotableDaysAsync(DateTime.Now.Year, "CN", 50).ConfigureAwait(true);
            _authSession.ThrowIfChanged(session);
            UserNotableDays.Clear();
            foreach (var n in list.OrderBy(x => x.StartDate))
            {
                UserNotableDays.Add(new SocialListItemViewModel(
                    n.Id == Guid.Empty ? Guid.NewGuid().ToString("N") : n.Id.ToString("D"),
                    n.LocalName ?? n.Name ?? "纪念日",
                    n.Description ?? n.Region ?? "",
                    FormatNotableRange(n),
                    n));
            }
        }
        catch (SolarApiException ex)
        {
            InfoMessage = AppendInfo(InfoMessage, "纪念日: " + ex.Message);
        }
    }

    private static string FormatNotableRange(SnNotableDay n)
    {
        var start = n.StartDate?.ToLocalTime().ToString("yyyy-MM-dd") ?? "?";
        var end = n.EndDate?.ToLocalTime().ToString("yyyy-MM-dd");
        if (string.IsNullOrWhiteSpace(end) || end == start)
        {
            return start + (n.IsRecurring ? " · 每年" : "");
        }

        return $"{start} ~ {end}" + (n.IsRecurring ? " · 每年" : "");
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task CreateNotableDayAsync()
    {
        var name = NewNotableName?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            _toast.Show("请填写纪念日名称");
            return;
        }

        try
        {
            IsBusy = true;
            var today = DateTimeOffset.Now.Date;
            var created = await _api.CreateNotableDayAsync(new NotableDayRequest
            {
                Name = name,
                LocalName = name,
                Description = string.IsNullOrWhiteSpace(NewNotableDescription)
                    ? null
                    : NewNotableDescription.Trim(),
                StartDate = today,
                EndDate = today,
                IsAllDay = true,
                Region = "CN",
            }).ConfigureAwait(true);

            NewNotableName = string.Empty;
            NewNotableDescription = string.Empty;
            UserNotableDays.Insert(0, new SocialListItemViewModel(
                created.Id.ToString("D"),
                created.LocalName ?? created.Name ?? name,
                created.Description ?? "",
                FormatNotableRange(created),
                created));
            _toast.Success("纪念日已添加");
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
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task DeleteUserNotableDayAsync(SocialListItemViewModel? item)
    {
        if (item?.Payload is not SnNotableDay day || day.Id == Guid.Empty)
        {
            // try parse id
            if (item is null || !Guid.TryParse(item.Id, out var id) || id == Guid.Empty)
            {
                return;
            }

            try
            {
                await _api.DeleteNotableDayAsync(id).ConfigureAwait(true);
                UserNotableDays.Remove(item);
                _toast.Success("已删除");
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

            return;
        }

        try
        {
            await _api.DeleteNotableDayAsync(day.Id).ConfigureAwait(true);
            UserNotableDays.Remove(item);
            _toast.Success("已删除");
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

    private async Task LoadRewindAsync()
    {
        try
        {
            var point = await _api.GetMyRewindAsync().ConfigureAwait(true);
            ApplyRewind(point);
        }
        catch (SolarApiException ex)
        {
            RewindSummary = "回顾暂不可用：" + (ex.ApiMessage ?? ex.Message);
            RewindCodeText = string.Empty;
        }
    }

    private void ApplyRewind(SnRewindPoint? point)
    {
        if (point is null)
        {
            RewindSummary = "暂无年度回顾数据（可尝试生成公开/私密回顾）";
            RewindCodeText = string.Empty;
            return;
        }

        if (point.Year > 0)
        {
            RewindYear = point.Year;
        }

        // keep double for NumberBox

        var dataKeys = point.Data is { Count: > 0 }
            ? string.Join("、", point.Data.Keys.Take(8))
            : "无附加字段";
        RewindSummary =
            $"{point.Year} 年回顾 · schema v{point.SchemaVersion}\n数据字段：{dataKeys}";
        RewindCodeText = string.IsNullOrWhiteSpace(point.SharableCode)
            ? "（无私密分享码）"
            : $"分享码：{point.SharableCode}";
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task PublishRewindPublicAsync()
    {
        try
        {
            IsBusy = true;
            var year = RewindYear <= 0 ? DateTime.Now.Year : (int)RewindYear;
            var point = await _api.PublishRewindPublicAsync(year).ConfigureAwait(true);
            ApplyRewind(point);
            _toast.Success($"已生成 {year} 公开回顾");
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
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task PublishRewindPrivateAsync()
    {
        try
        {
            IsBusy = true;
            var year = RewindYear <= 0 ? DateTime.Now.Year : (int)RewindYear;
            var point = await _api.PublishRewindPrivateAsync(year).ConfigureAwait(true);
            ApplyRewind(point);
            _toast.Success($"已生成 {year} 私密回顾");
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
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LookupRewindCodeAsync()
    {
        var code = RewindLookupCode?.Trim() ?? string.Empty;
        if (code.Length == 0)
        {
            _toast.Show("请输入回顾分享码");
            return;
        }

        try
        {
            IsBusy = true;
            var point = await _api.GetRewindByCodeAsync(code).ConfigureAwait(true);
            if (point is null)
            {
                _toast.Show("未找到该分享码");
                return;
            }

            ApplyRewind(point);
            _toast.Success("已加载分享回顾");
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
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LookupSpellAsync()
    {
        var word = SpellWord?.Trim() ?? string.Empty;
        if (word.Length == 0)
        {
            _toast.Show("请输入咒语");
            return;
        }

        try
        {
            IsBusy = true;
            var spell = await _api.LookupSpellAsync(word).ConfigureAwait(true);
            if (spell is null)
            {
                SpellResultText = "未找到该咒语（可能已过期或不存在）";
                return;
            }

            var exp = spell.ExpiresAt is { } e ? e.ToLocalTime().ToString("g") : "—";
            var aff = spell.AffectedAt is { } a ? a.ToLocalTime().ToString("g") : "未使用";
            SpellResultText = $"类型：{spell.Type} · Id {spell.Id:D}\n过期：{exp}\n生效：{aff}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            SpellResultText = ex.ApiMessage ?? ex.Message;
            _toast.Error(SpellResultText);
        }
        catch (Exception ex)
        {
            SpellResultText = ex.Message;
            _toast.Error(SpellResultText);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ApplySpellAsync()
    {
        var word = SpellWord?.Trim() ?? string.Empty;
        if (word.Length == 0)
        {
            _toast.Show("请输入咒语");
            return;
        }

        try
        {
            IsBusy = true;
            var req = string.IsNullOrWhiteSpace(SpellPassword)
                ? null
                : new MagicSpellApplyRequest { NewPassword = SpellPassword };
            await _api.ApplySpellAsync(word, req).ConfigureAwait(true);
            SpellPassword = string.Empty;
            SpellResultText = "咒语已应用";
            _toast.Success("咒语已应用");
            await LookupSpellAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            SpellResultText = ex.ApiMessage ?? ex.Message;
            _toast.Error(SpellResultText);
        }
        catch (Exception ex)
        {
            SpellResultText = ex.Message;
            _toast.Error(SpellResultText);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ResendSpellActivationAsync()
    {
        try
        {
            IsBusy = true;
            await _api.ResendSpellActivationAsync().ConfigureAwait(true);
            _toast.Success("已请求重发激活咒语");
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
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadTicketsAsync()
    {
        var session = _authSession.Version;
        var countTask = CaptureSectionAsync(() => _api.GetTicketCountAsync(creatorId: _authService.CurrentAccount?.Id));
        var ticketsTask = CaptureSectionAsync(async () =>
        {
            await AppendTicketsAsync(replace: true).ConfigureAwait(true);
            return true;
        });
        await Task.WhenAll(countTask, ticketsTask).ConfigureAwait(true);

        var (count, countError) = await countTask.ConfigureAwait(true);
        _authSession.ThrowIfChanged(session);
        if (countError is not null)
            ReportSectionError(6, countError);
        else
            TicketCountText = $"工单 {count}";

        var (_, ticketsError) = await ticketsTask.ConfigureAwait(true);
        if (ticketsError is not null)
        {
            ReportSectionError(6, ticketsError);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SearchPeopleAsync()
    {
        SearchResults.Clear();
        if (string.IsNullOrWhiteSpace(SearchQuery))
        {
            return;
        }

        try
        {
            IsBusy = true;
            ErrorMessage = null;
            var list = await _api.SearchAccountsAsync(SearchQuery.Trim(), take: 20).ConfigureAwait(true);
            foreach (var acc in list)
            {
                var item = new UserSearchResultItem(acc);
                SearchResults.Add(item);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            _toast.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private Task ViewPersonAsync(UserSearchResultItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Name))
        {
            return Task.CompletedTask;
        }

        ProfileLookupName = item.Name;
        NavigateToUserProfile?.Invoke(
            this,
            new UserProfileNavArgs(item.Name, item.AccountId, item.Nick));
        return Task.CompletedTask;
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadPersonProfileAsync()
    {
        var name = ProfileLookupName?.Trim().TrimStart('@');
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        try
        {
            IsBusy = true;
            ErrorMessage = null;
            HasViewedProfile = false;
            ViewedBadges.Clear();
            ViewedBoard.Clear();
            ViewedConnections.Clear();

            var acc = await _api.GetAccountByNameAsync(name).ConfigureAwait(true);
            if (!string.Equals(name, ProfileLookupName?.Trim().TrimStart('@'), StringComparison.OrdinalIgnoreCase))
                return;
            if (acc.Id == Guid.Empty)
                throw new SolarApiException("未能确认该用户的账号信息。");
            _viewingAccountId = acc.Id;
            HasViewedProfile = true;
            var profile = acc.Profile;
            ViewedProfileTitle = $"{acc.Nick ?? acc.Name}  |  @{acc.Name}";
            ViewedProfileBody = profile?.Bio ?? "（无简介）";
            ViewedProfileMeta =
                $"Lv{profile?.Level ?? 0} | Credits {profile?.SocialCredits:0.##} | Perk {acc.PerkLevel}\n" +
                $"Location {profile?.Location ?? "-"} | Gender {profile?.Gender ?? "-"}";

            async Task<SnAccountStatus?> LoadStatusAsync()
            {
                try { return await _api.GetAccountStatusAsync(name).ConfigureAwait(false); }
                catch (SolarApiException) { return null; }
            }

            async Task<List<SnAccountBadge>> LoadBadgesAsync()
            {
                try { return await _api.GetAccountBadgesAsync(name).ConfigureAwait(false); }
                catch (SolarApiException) { return []; }
            }

            async Task<List<SnAccountBoardItem>> LoadBoardAsync()
            {
                try { return await _api.GetAccountBoardAsync(name).ConfigureAwait(false); }
                catch (SolarApiException) { return []; }
            }

            async Task<List<PublicAccountConnectionResponse>> LoadConnectionsAsync()
            {
                try { return await _api.GetAccountConnectionsAsync(name).ConfigureAwait(false); }
                catch (SolarApiException) { return []; }
            }

            async Task<(bool Ok, SnAccountRelationship? Value)> LoadRelationshipAsync()
            {
                try { return (true, await _api.GetRelationshipAsync(acc.Id).ConfigureAwait(false)); }
                catch (SolarApiException) { return (false, null); }
            }

            var statusTask = LoadStatusAsync();
            var badgesTask = LoadBadgesAsync();
            var boardTask = LoadBoardAsync();
            var connectionsTask = LoadConnectionsAsync();
            var relationshipTask = LoadRelationshipAsync();
            await Task.WhenAll(statusTask, badgesTask, boardTask, connectionsTask, relationshipTask)
                .ConfigureAwait(true);
            if (!string.Equals(name, ProfileLookupName?.Trim().TrimStart('@'), StringComparison.OrdinalIgnoreCase))
                return;

            if (statusTask.Result is { } status)
            {
                ViewedProfileMeta += $"\nStatus {status.Attitude}" +
                    (string.IsNullOrWhiteSpace(status.Label) ? "" : $" | {status.Label}");
            }

            foreach (var b in badgesTask.Result)
            {
                ViewedBadges.Add(new SocialListItemViewModel(
                    b.Id.ToString("D"), b.Label ?? b.Type ?? "Badge", b.Caption ?? "", "", b));
            }

            foreach (var b in boardTask.Result)
            {
                ViewedBoard.Add(new SocialListItemViewModel(
                    b.Id.ToString("D"),
                    b.WidgetKey ?? b.Kind.ToString(),
                    b.IsEnabled ? "Enabled" : "Disabled",
                    "",
                    b));
            }

            foreach (var c in connectionsTask.Result)
            {
                ViewedConnections.Add(new SocialListItemViewModel(
                    c.Provider ?? Guid.NewGuid().ToString("N"),
                    c.Provider ?? "Connection",
                    c.ProvidedIdentifier ?? "",
                    c.Url ?? "",
                    c));
            }

            var (relationshipOk, rel) = relationshipTask.Result;
            RelationshipActionHint = !relationshipOk
                ? "关系状态未知"
                : rel is null
                    ? "尚无关系"
                    : $"Relation: {rel.Status}" +
                      (string.IsNullOrWhiteSpace(rel.Alias) ? "" : $" (alias {rel.Alias})");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            HasViewedProfile = false;
            _viewingAccountId = null;
            ErrorMessage = ex.Message;
            ViewedProfileTitle = "加载失败";
            ViewedProfileBody = ex.Message;
            _toast.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SendFriendRequestAsync()
    {
        if (_viewingAccountId is not { } id)
        {
            _toast.Warning("请先查看一位用户");
            return;
        }

        try
        {
            await _api.SendFriendRequestAsync(id).ConfigureAwait(true);
            _toast.Success("已发送好友请求");
            RelationshipActionHint = "已发送好友请求";
            await ReloadSectionAfterActionAsync(2);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task BlockViewedAsync()
    {
        if (_viewingAccountId is not { } id)
        {
            return;
        }

        try
        {
            await _api.BlockAccountAsync(id).ConfigureAwait(true);
            _toast.Success("已拉黑");
            RelationshipActionHint = "已拉黑";
            await ReloadSectionAfterActionAsync(2);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task UnblockViewedAsync()
    {
        if (_viewingAccountId is not { } id)
        {
            return;
        }

        try
        {
            await _api.UnblockAccountAsync(id).ConfigureAwait(true);
            _toast.Success("已取消拉黑");
            await ReloadSectionAfterActionAsync(2);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task MuteViewedAsync()
    {
        if (_viewingAccountId is not { } id)
        {
            return;
        }

        try
        {
            await _api.MuteAccountAsync(id).ConfigureAwait(true);
            _toast.Success("已静音");
            RelationshipActionHint = "已静音";
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task UnmuteViewedAsync()
    {
        if (_viewingAccountId is not { } id)
        {
            return;
        }

        try
        {
            await _api.UnmuteAccountAsync(id).ConfigureAwait(true);
            _toast.Success("已取消静音");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task AcceptFriendAsync(SocialListItemViewModel? item)
    {
        var id = item?.Payload is SnAccountRelationship request
            ? (request.AccountId == (_authService.CurrentAccount?.Id ?? _me?.Id) ? request.RelatedId : request.AccountId)
            : item?.AccountId;
        if (id is not { } requesterId || requesterId == Guid.Empty || requesterId == (_authService.CurrentAccount?.Id ?? _me?.Id))
        {
            _toast.Warning("无法识别好友请求的发起人");
            return;
        }

        try
        {
            await _api.AcceptFriendRequestAsync(requesterId).ConfigureAwait(true);
            _toast.Success("已接受");
            await ReloadSectionAfterActionAsync(2);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task DeclineFriendAsync(SocialListItemViewModel? item)
    {
        var id = item?.Payload is SnAccountRelationship request
            ? (request.AccountId == (_authService.CurrentAccount?.Id ?? _me?.Id) ? request.RelatedId : request.AccountId)
            : item?.AccountId;
        if (id is not { } requesterId || requesterId == Guid.Empty || requesterId == (_authService.CurrentAccount?.Id ?? _me?.Id))
        {
            _toast.Warning("无法识别好友请求的发起人");
            return;
        }

        try
        {
            await _api.DeclineFriendRequestAsync(requesterId).ConfigureAwait(true);
            _toast.Success("已拒绝");
            await ReloadSectionAfterActionAsync(2);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand]
    private void OpenFriendProfile(SocialListItemViewModel? item)
    {
        if (TryResolveAccountFromItem(item, out var name, out var accountId, out var display))
        {
            NavigateToUserProfile?.Invoke(this, new UserProfileNavArgs(name!, accountId, display));
            return;
        }

        _toast.Warning("无法打开资料：缺少用户名");
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task StartDirectChatWithFriendAsync(SocialListItemViewModel? item)
    {
        if (item?.AccountId is not { } id || id == Guid.Empty)
        {
            // Try resolve from payload
            if (!TryResolveAccountFromItem(item, out _, out var aid, out _) || aid is null)
            {
                _toast.Warning("无法私聊：缺少用户 ID");
                return;
            }

            id = aid.Value;
        }

        if (id == _authService.CurrentAccount?.Id || id == _me?.Id)
        {
            _toast.Warning("不能与自己私聊");
            return;
        }

        try
        {
            IsBusy = true;
            var display = item?.Title;
            var roomItem = await _chat.EnsureDirectChatAsync(id, display).ConfigureAwait(true);
            if (roomItem is not null)
            {
                _toast.Success(string.IsNullOrWhiteSpace(display) ? "已打开私聊" : $"已打开与 {display} 的私聊");
                NavigateToChatDetail?.Invoke(this, roomItem);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task OpenViewedProfilePageAsync()
    {
        var name = ProfileLookupName?.Trim().TrimStart('@');
        if (string.IsNullOrWhiteSpace(name))
        {
            _toast.Warning("请输入用户名");
            return;
        }

        NavigateToUserProfile?.Invoke(
            this,
            new UserProfileNavArgs(name));
        await Task.CompletedTask.ConfigureAwait(true);
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task StartDirectChatWithViewedAsync()
    {
        if (_viewingAccountId is not { } id || id == Guid.Empty)
        {
            _toast.Warning("请先预览用户资料");
            return;
        }

        if (id == _me?.Id || id == _authService.CurrentAccount?.Id)
        {
            _toast.Warning("不能与自己私聊");
            return;
        }

        try
        {
            IsBusy = true;
            var display = ViewedProfileTitle;
            var roomItem = await _chat.EnsureDirectChatAsync(id, display).ConfigureAwait(true);
            if (roomItem is not null)
            {
                _toast.Success("已打开私聊");
                NavigateToChatDetail?.Invoke(this, roomItem);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SetCloseFriendAsync(SocialListItemViewModel? item)
    {
        if (item?.AccountId is not { } id)
        {
            return;
        }

        try
        {
            await _api.SetCloseFriendAsync(id, isCloseFriend: true).ConfigureAwait(true);
            _toast.Success("已设为密友");
            await ReloadSectionAfterActionAsync(2);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task RemoveFriendAsync(SocialListItemViewModel? item)
    {
        if (item?.AccountId is not { } id)
        {
            return;
        }

        try
        {
            await _api.RemoveRelationshipAsync(id).ConfigureAwait(true);
            _toast.Success("已移除");
            await ReloadSectionAfterActionAsync(2);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand]
    private void OpenRealmDetail(SocialListItemViewModel? item)
    {
        var slug = item?.Slug;
        if (string.IsNullOrWhiteSpace(slug))
        {
            _toast.Warning("缺少领域标识");
            return;
        }

        NavigateToRealmDetail?.Invoke(this, new RealmDetailNavArgs(slug, item?.Title));
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private Task SelectRealmAsync(SocialListItemViewModel? item)
    {
        return LoadRealmPreviewAsync(item?.Slug);
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task CreateRealmAsync()
    {
        if (string.IsNullOrWhiteSpace(NewRealmSlug) || string.IsNullOrWhiteSpace(NewRealmName))
        {
            _toast.Warning("请填写 slug 与名称");
            return;
        }

        try
        {
            await _api.CreateRealmAsync(new RealmRequest
            {
                Slug = NewRealmSlug.Trim(),
                Name = NewRealmName.Trim(),
                IsPublic = true,
                IsCommunity = true,
            }).ConfigureAwait(true);
            _toast.Success("已创建领域");
            NewRealmSlug = string.Empty;
            NewRealmName = string.Empty;
            await ReloadSectionAfterActionAsync(3);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task JoinRealmAsync(SocialListItemViewModel? item)
    {
        var slug = item?.Slug;
        if (string.IsNullOrWhiteSpace(slug))
        {
            return;
        }

        try
        {
            await _api.JoinRealmAsync(slug).ConfigureAwait(true);
            _toast.Success("已加入");
            await ReloadSectionAfterActionAsync(3);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LeaveRealmAsync(SocialListItemViewModel? item)
    {
        var slug = item?.Slug ?? SelectedRealmSlug;
        if (string.IsNullOrWhiteSpace(slug))
        {
            return;
        }

        try
        {
            await _api.LeaveRealmAsync(slug).ConfigureAwait(true);
            _toast.Success("已退出");
            await ReloadSectionAfterActionAsync(3);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task AcceptRealmInviteAsync(SocialListItemViewModel? item)
    {
        try
        {
            var slug = await ResolveInviteSlugAsync(item);
            if (slug is null) return;
            await _api.AcceptRealmInviteAsync(slug).ConfigureAwait(true);
            _toast.Success("已接受邀请");
            await ReloadSectionAfterActionAsync(3);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task DeclineRealmInviteAsync(SocialListItemViewModel? item)
    {
        try
        {
            var slug = await ResolveInviteSlugAsync(item);
            if (slug is null) return;
            await _api.DeclineRealmInviteAsync(slug).ConfigureAwait(true);
            _toast.Success("已拒绝邀请");
            await ReloadSectionAfterActionAsync(3);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task InviteToSelectedRealmAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedRealmSlug))
        {
            _toast.Warning("请先选择领域");
            return;
        }

        if (!Guid.TryParse(InviteUserId.Trim(), out var userId))
        {
            _toast.Warning("请填写有效的用户 GUID");
            return;
        }

        try
        {
            await _api.InviteToRealmAsync(SelectedRealmSlug, new RealmMemberRequest
            {
                RelatedUserId = userId,
                Role = 0,
            }).ConfigureAwait(true);
            _toast.Success("已发送邀请");
            InviteUserId = string.Empty;
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ActivateBadgeAsync(SocialListItemViewModel? item)
    {
        if (item?.Payload is not SnAccountBadge badge)
        {
            return;
        }

        try
        {
            await _api.ActivateMyBadgeAsync(badge.Id).ConfigureAwait(true);
            _toast.Success("徽章已激活");
            await ReloadSectionAfterActionAsync(4);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task CreateEventAsync()
    {
        if (string.IsNullOrWhiteSpace(NewEventTitle))
        {
            _toast.Warning("请填写事件标题");
            return;
        }

        try
        {
            var start = DateTimeOffset.Now.AddHours(1);
            await _api.CreateCalendarEventAsync(new CreateCalendarEventRequest
            {
                Title = NewEventTitle.Trim(),
                StartTime = start,
                EndTime = start.AddHours(1),
                IsAllDay = false,
            }).ConfigureAwait(true);
            _toast.Success("已创建日程");
            NewEventTitle = string.Empty;
            await ReloadSectionAfterActionAsync(5);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task DeleteEventAsync(SocialListItemViewModel? item)
    {
        if (!Guid.TryParse(item?.Id, out var id))
        {
            return;
        }

        try
        {
            await _api.DeleteCalendarEventAsync(id).ConfigureAwait(true);
            _toast.Success("已删除");
            await ReloadSectionAfterActionAsync(5);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task CreateTicketAsync()
    {
        if (string.IsNullOrWhiteSpace(NewTicketTitle))
        {
            _toast.Warning("请填写工单标题");
            return;
        }

        try
        {
            await _api.CreateTicketAsync(new CreateTicketRequest
            {
                Title = NewTicketTitle.Trim(),
                Content = string.IsNullOrWhiteSpace(NewTicketContent)
                    ? NewTicketTitle.Trim()
                    : NewTicketContent.Trim(),
                Type = TicketType.General,
                Priority = TicketPriority.Normal,
            }).ConfigureAwait(true);
            _toast.Success("工单已提交");
            NewTicketTitle = string.Empty;
            NewTicketContent = string.Empty;
            await ReloadSectionAfterActionAsync(6);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error(ex.Message);
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    private SnAccount? PickOther(SnAccountRelationship r)
    {
        var currentId = _authService.CurrentAccount?.Id ?? _me?.Id;
        if (currentId is null)
        {
            return r.Related ?? r.Account;
        }

        if (r.Related is not null && r.Related.Id != currentId)
        {
            return r.Related;
        }

        if (r.Account is not null && r.Account.Id != currentId)
        {
            return r.Account;
        }

        return r.Related ?? r.Account;
    }

    private bool TryResolveAccountFromItem(
        SocialListItemViewModel? item,
        out string? name,
        out Guid? accountId,
        out string? displayName)
    {
        name = null;
        accountId = item?.AccountId;
        displayName = item?.Title;

        if (item?.Payload is FriendOverviewItem { Account: { } fo })
        {
            name = fo.Name;
            accountId = fo.Id;
            displayName = fo.Nick ?? fo.Name;
            return !string.IsNullOrWhiteSpace(name);
        }

        if (item?.Payload is SnAccount acc)
        {
            name = acc.Name;
            accountId = acc.Id;
            displayName = acc.Nick ?? acc.Name;
            return !string.IsNullOrWhiteSpace(name);
        }

        if (item?.Payload is SnAccountRelationship rel)
        {
            var other = PickOther(rel);
            name = other?.Name;
            accountId = other?.Id ?? item.AccountId;
            displayName = other?.Nick ?? other?.Name ?? item.Title;
            return !string.IsNullOrWhiteSpace(name);
        }

        // Subtitle sometimes holds @handle
        if (item?.Subtitle is { Length: > 1 } sub && sub.StartsWith('@'))
        {
            name = sub[1..];
            return true;
        }

        return false;
    }

    private static SocialListItemViewModel ToEventItem(SnUserCalendarEvent e)
        => new(
            e.Id.ToString("D"),
            e.Title ?? "Event",
            e.Location ?? e.Description ?? "",
            e.StartTime?.ToLocalTime().ToString("g") ?? "",
            e);

    partial void OnProfileLookupNameChanged(string value)
    {
        _viewingAccountId = null;
        HasViewedProfile = false;
    }

    private static async Task<(T? Value, SolarApiException? Error)> CaptureSectionAsync<T>(Func<Task<T>> fetch)
    {
        try
        {
            return (await fetch().ConfigureAwait(false), null);
        }
        catch (SolarApiException ex)
        {
            return (default, ex);
        }
    }

    private async Task FillListAsync<T>(
        int sectionIndex,
        Func<Task<List<T>>> fetch,
        RangeObservableCollection<SocialListItemViewModel> target,
        Func<T, SocialListItemViewModel> map,
        string? cacheName = null)
    {
        var session = _authSession.Version;
        var cacheKey = cacheName is null ? null : HomeCacheKey(cacheName);
        var fetchTask = StartFetch(fetch);
        if (target.Count == 0 && !HasLiveSectionData(sectionIndex))
        {
            await TryApplyCachedAsync<List<T>>(cacheKey, session, fetchTask, cached =>
            {
                if (target.Count == 0 && !HasLiveSectionData(sectionIndex))
                    target.ReplaceAll(cached.Select(map).ToArray());
            }, sectionIndex);
        }

        try
        {
            var list = await fetchTask.ConfigureAwait(true);
            _authSession.ThrowIfChanged(session);
            MarkSectionLiveArrived(sectionIndex);
            target.ReplaceAll(list.Select(map).ToArray());
            SaveCached(cacheKey, list);
        }
        catch (Exception ex) when (ex is SolarApiException or System.Text.Json.JsonException)
        {
            ReportSectionError(sectionIndex, ex);
        }
    }

    private static string AppendInfo(string? existing, string next)
        => string.IsNullOrWhiteSpace(existing) ? next : existing + "\n" + next;
}
