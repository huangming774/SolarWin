using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

public partial class HomeViewModel
{
    private readonly DysonFileImageLoader _dashboardImageLoader;
    private readonly IChatDataCache _chatCache;
    private int? _unreadRooms;
    private long? _recentChatSession;
    private IReadOnlyDictionary<string, ChatSummaryResponse>? _recentChatSummary;
    private readonly List<PostItemViewModel> _featuredPosts = [];
    private CancellationTokenSource? _dashboardCancellation;
    private readonly NavigationRefresh _dashboardRefresh = new(TimeSpan.FromMinutes(1));
    private int _featuredIndex;
    private bool _dashboardCheckInLoaded;

    public WeatherViewModel Weather { get; }
    public Visibility StatusVisibility(string? text) =>
        string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    public RangeObservableCollection<HomeFriendItem> OnlineFriends { get; } = [];
    public RangeObservableCollection<ChatRoomListItem> RecentChats { get; } = [];
    public RangeObservableCollection<NotificationItemViewModel> RecentNotifications { get; } = [];

    [ObservableProperty] public partial string ClockText { get; set; } = string.Empty;
    [ObservableProperty] public partial string DateText { get; set; } = string.Empty;
    [ObservableProperty] public partial string DayGlyph { get; set; } = "";
    [ObservableProperty] public partial string CheckInTitle { get; set; } = "正在查询签到";
    [ObservableProperty] public partial string CheckInDescription { get; set; } = "通过签到获取您的运势提示和每日奖励。";
    [ObservableProperty] public partial string CheckInFortune { get; set; } = "签到后查看今日运势";
    [ObservableProperty] public partial bool CanCheckIn { get; set; }
    [ObservableProperty] public partial string OnlineCountText { get; set; } = "—";
    [ObservableProperty] public partial string FriendsStatus { get; set; } = "正在加载在线好友…";
    [ObservableProperty] public partial string ChatsStatus { get; set; } = "正在加载最近聊天…";
    [ObservableProperty] public partial string NotificationsStatus { get; set; } = "正在加载通知…";
    [ObservableProperty] public partial string FeaturedStatus { get; set; } = "正在加载精选帖子…";
    [ObservableProperty] public partial string FeaturedPosition { get; set; } = string.Empty;
    [ObservableProperty] public partial PostItemViewModel? FeaturedPost { get; set; }
    [ObservableProperty] public partial Visibility FeaturedVisibility { get; set; } = Visibility.Collapsed;

    public void UpdateClock()
    {
        var now = DateTime.Now;
        ClockText = now.ToString("HH:mm:ss");
        DateText = now.ToString("MM/dd  dddd");
        DayGlyph = now.Hour is >= 6 and < 18 ? "" : "";
    }

    private async Task LoadDashboardAsync()
    {
        if (_dashboardCancellation is { IsCancellationRequested: false }) return;
        // The cached page can finish an in-flight request across a quick tab switch.
        // Changing accounts still cancels the entire batch.
        var session = _authSession.Version;
        using var cancellation = _authSession.LinkCancellation(session, CancellationToken.None);
        _dashboardCancellation = cancellation;
        var token = cancellation.Token;
        var anyLoaded = false;

        void CheckDashboard()
        {
            token.ThrowIfCancellationRequested();
            _authSession.ThrowIfChanged(session);
        }

        async Task LoadCardAsync(Func<Task> load, Action onError, bool canUseLocalData = false)
        {
            try
            {
                CheckDashboard();
                await load();
                // Weather and recent chats can fall back to local data even while offline.
                if (!canUseLocalData) anyLoaded = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || session != _authSession.Version || _authSession.IsTransitioning) { }
            catch (Exception)
            {
                if (!token.IsCancellationRequested && session == _authSession.Version && !_authSession.IsTransitioning)
                    onError();
            }
        }

        try
        {
            // Each card fails locally, so one unavailable service never hides the dashboard.
            await Task.WhenAll(
                LoadCardAsync(async () =>
                {
                    var result = await _api.GetCheckInAsync(token);
                    CheckDashboard();
                    ApplyDashboardCheckIn(result);
                }, () =>
                {
                    if (_dashboardCheckInLoaded)
                        InfoMessage = AppendInfo(InfoMessage, "签到状态刷新失败");
                    else
                    {
                        CheckInTitle = "签到状态暂不可用";
                        CanCheckIn = true;
                    }
                }),
                LoadCardAsync(async () =>
                {
                    var friends = await _api.GetFriendsOverviewAsync(token);
                    CheckDashboard();
                    var online = friends.Where(f => f.Account != null && f.Status?.IsOnline == true).ToList();
                    OnlineFriends.ReplaceAll(online.Take(8).Select(friend => new HomeFriendItem(friend.Account!)).ToArray());
                    OnlineCountText = online.Count.ToString();
                    FriendsStatus = online.Count == 0 ? "暂无在线好友" : string.Empty;
                }, () => FriendsStatus = "好友状态暂不可用，点击右上角重试"),
                LoadCardAsync(() => LoadRecentChatsAsync(session, token),
                    () => ChatsStatus = "最近聊天暂不可用，点击右上角重试", canUseLocalData: true),
                LoadCardAsync(async () =>
                {
                    var notifications = await _api.GetNotificationsAsync(0, 3, token);
                    CheckDashboard();
                    RecentNotifications.ReplaceAll(notifications.Select(item =>
                        new NotificationItemViewModel(item, _dashboardImageLoader)).ToArray());
                    NotificationsStatus = notifications.Count == 0 ? "暂无新通知" : string.Empty;
                }, () => NotificationsStatus = "通知暂不可用，点击右上角重试"),
                LoadCardAsync(async () =>
                {
                    var posts = await _api.GetFeaturedPostsAsync(token);
                    CheckDashboard();
                    var prepared = await PostPrepPipeline.PrepareFeedBatchAsync(
                        posts,
                        existingIds: null,
                        maxCount: 12,
                        topLevelOnly: false,
                        requireNonEmptyId: false,
                        takeTailWhenOverMax: false,
                        priority: WorkPriority.Normal,
                        cancellationToken: token);
                    CheckDashboard();
                    var items = new PostItemViewModel[prepared.Count];
                    for (var i = 0; i < prepared.Count; i++)
                    {
                        items[i] = new PostItemViewModel(prepared[i]);
                    }

                    _featuredPosts.Clear();
                    _featuredPosts.AddRange(items);
                    _featuredIndex = 0;
                    ShowFeaturedPost();
                    FeaturedStatus = posts.Count == 0 ? "暂无精选帖子" : string.Empty;
                    _ = PostStickerHydrator.HydrateAsync(_stickerResolver, items, token);
                }, () => FeaturedStatus = "精选帖子暂不可用，点击右上角重试"),
                LoadCardAsync(Weather.RefreshIfStaleAsync, () => { }, canUseLocalData: true));
            if (anyLoaded && !token.IsCancellationRequested && session == _authSession.Version)
                _dashboardRefresh.MarkLoaded();
        }
        finally
        {
            if (ReferenceEquals(_dashboardCancellation, cancellation)) _dashboardCancellation = null;
        }
    }

    private async Task LoadRecentChatsAsync(long session, CancellationToken token)
    {
        var accountId = _authService.CurrentAccount?.Id;
        if (_recentChatSession != session)
        {
            _recentChatSession = session;
            _recentChatSummary = null;
            _unreadRooms = null;
            RecentChats.Clear();
        }

        var writer = _chatCache.CaptureWriter();
        var roomsTask = TryLoadChatDataAsync(() => _api.GetChatRoomsAsync(token));
        var summaryTask = TryLoadChatDataAsync(() => _api.GetChatSummaryAsync(token));
        if (RecentChats.Count == 0 && accountId is not null && _chatCache.BoundAccountId == accountId
            && _chatCache.TryGetRooms(out var initialRooms))
        {
            token.ThrowIfCancellationRequested();
            _authSession.ThrowIfChanged(session);
            _chatCache.TryGetSummary(out var initialSummary);
            SetRecentChats(initialRooms, initialSummary, accountId);
            ChatsStatus = "正在显示本地缓存";
        }
        await Task.WhenAll(roomsTask, summaryTask);
        token.ThrowIfCancellationRequested();
        _authSession.ThrowIfChanged(session);
        if (accountId != _authService.CurrentAccount?.Id) return;

        var remoteRooms = await roomsTask;
        var remoteSummary = await summaryTask;
        IReadOnlyList<SnChatRoom>? rooms = remoteRooms;
        IReadOnlyDictionary<string, ChatSummaryResponse>? summary = remoteSummary;
        if (accountId is not null && _chatCache.BoundAccountId == accountId)
        {
            if (rooms is null)
            {
                if (!_chatCache.TryGetRooms(out var cached) || cached.Count == 0)
                    await _chatCache.HydrateRoomsFromDiskAsync(token);
                token.ThrowIfCancellationRequested();
                _authSession.ThrowIfChanged(session);
                if (_chatCache.BoundAccountId != accountId || _authService.CurrentAccount?.Id != accountId) return;
                if (_chatCache.TryGetRooms(out var cachedRooms))
                    rooms = cachedRooms;
            }
            if (summary is null && _chatCache.TryGetSummary(out var cachedSummary))
                summary = cachedSummary;
        }

        summary ??= _recentChatSummary;
        if (summary is not null)
        {
            _recentChatSummary = summary;
            _unreadRooms = summary.Count(pair => pair.Value.UnreadCount > 0);
            UpdateOverviewMeta();
        }

        if (rooms is null)
        {
            ChatsStatus = "最近聊天暂不可用，点击右上角重试";
            return;
        }

        SetRecentChats(rooms, summary, accountId);
        ChatsStatus = remoteRooms is null ? "正在显示本地缓存"
            : RecentChats.Count == 0 ? "还没有聊天，去好友页面开启对话吧"
            : remoteSummary is null ? "聊天摘要暂不可用" : string.Empty;

        if (remoteRooms is not null && writer is not null && writer.AccountId == accountId)
            await _chatCache.PersistRoomsFullAsync(remoteRooms, remoteSummary, removeMissing: false, expectedWriter: writer);
    }

    private void SetRecentChats(IReadOnlyList<SnChatRoom> rooms, IReadOnlyDictionary<string, ChatSummaryResponse>? summary, Guid? accountId)
    {
        RecentChats.ReplaceAll(rooms.OrderByDescending(room =>
                summary?.GetValueOrDefault(room.Id.ToString("D"))?.LastMessage?.CreatedAt ?? room.UpdatedAt ?? room.CreatedAt)
            .Take(5)
            .Select(room => new ChatRoomListItem(room, summary?.GetValueOrDefault(room.Id.ToString("D")), _dashboardImageLoader, accountId))
            .ToArray());
    }

    private static async Task<T?> TryLoadChatDataAsync<T>(Func<Task<T>> load) where T : class
    {
        try { return await load(); }
        catch (SolarApiException) { return null; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private void ApplyDashboardCheckIn(SnCheckInResult? result)
    {
        _dashboardCheckInLoaded = true;
        CanCheckIn = result is null;
        CheckInTitle = result is null ? "尚未签到" : "今日已签到";
        CheckInDescription = result is null ? "通过签到获取您的运势提示和每日奖励。"
            : $"积分 +{result.RewardPoints:0.##} · 经验 +{result.RewardExperience ?? 0}";
        CheckInFortune = result?.FortuneReport?.Poem ?? result?.FortuneReport?.Summary
            ?? result?.Tips?.FirstOrDefault()?.Content ?? "签到后查看今日运势";
    }

    [RelayCommand]
    private async Task DashboardCheckInAsync()
    {
        try
        {
            ApplyDashboardCheckIn(await _api.DoCheckInAsync());
            _toast.Success("签到成功");
        }
        catch (Exception)
        {
            // A previous attempt may have succeeded despite a lost response.
            try
            {
                if (await _api.GetCheckInAsync() is { } existing)
                {
                    ApplyDashboardCheckIn(existing);
                    return;
                }
            }
            catch (Exception) { }
            _toast.Error("签到失败，请稍后重试");
        }
    }

    [RelayCommand] private void PreviousFeatured() => MoveFeatured(-1);
    [RelayCommand] private void NextFeatured() => MoveFeatured(1);
    private void MoveFeatured(int direction)
    {
        if (_featuredPosts.Count == 0) return;
        _featuredIndex = (_featuredIndex + direction + _featuredPosts.Count) % _featuredPosts.Count;
        ShowFeaturedPost();
    }
    private void ShowFeaturedPost()
    {
        FeaturedPost = _featuredPosts.Count > 0 ? _featuredPosts[_featuredIndex] : null;
        FeaturedPosition = FeaturedPost is null ? string.Empty : $"{_featuredIndex + 1} / {_featuredPosts.Count}";
        FeaturedVisibility = FeaturedPost is null ? Visibility.Collapsed : Visibility.Visible;
    }
}

public sealed class HomeFriendItem(SnAccount account)
{
    public SnAccount Account { get; } = account;
    public string Name => Account.Nick ?? Account.Name ?? "好友";
    public string Initials => string.IsNullOrEmpty(Name) ? "?" : Name[..1];
    public string? AvatarUrl => CloudFileUrlHelper.ResolveAccountAvatar(Account);
}
