using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using SolarWin.Data;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

/// <summary>
/// Chat room list UI (singleton lifetime).
/// Rooms authority: SQLite (Phase 6); L1 + UI are projections.
/// </summary>
public partial class ChatViewModel : ObservableObject
{
    private readonly ISolarApiClient _api;
    private readonly IAuthService _authService;
    private readonly AuthSessionGate _authSession;
    private readonly IToastService _toast;
    private readonly IChatWebSocketService _ws;
    private readonly IChatMessageNotifier _messageNotifier;
    private readonly IChatDataCache _cache;
    private readonly IRoomLocalStore _roomStore;
    private readonly DysonFileImageLoader _imageLoader;
    private readonly NavigationRefresh _emptyRoomsRefresh = new(TimeSpan.FromSeconds(30));

    private long _roomsSyncTimestamp;
    private bool _avatarsLoaded;
    private int _loadGeneration;
    private bool _wsHooked;
    private CancellationTokenSource? _userSearchCts;
    private CancellationTokenSource? _wsRefreshCts;

    public ChatViewModel(
        ISolarApiClient api,
        IAuthService authService,
        AuthSessionGate authSession,
        IToastService toast,
        IChatWebSocketService ws,
        IChatMessageNotifier messageNotifier,
        IChatDataCache cache,
        IRoomLocalStore roomStore,
        DysonFileImageLoader imageLoader)
    {
        _api = api;
        _authService = authService;
        _authSession = authSession;
        _toast = toast;
        _ws = ws;
        _messageNotifier = messageNotifier;
        _cache = cache;
        _roomStore = roomStore;
        _imageLoader = imageLoader;
        _authService.AuthenticationStateChanged += OnAuthStateChanged;
        Rooms.CollectionChanged += OnRoomsChanged;
        Groups.CollectionChanged += (_, _) => OnPropertyChanged(nameof(GroupsEmptyVisibility));
        BindCacheToAccount();
    }

    private void OnAuthStateChanged(object? sender, EventArgs e)
    {
        BindCacheToAccount();
        if (!_authService.IsAuthenticated)
        {
            _emptyRoomsRefresh.Invalidate();
            ++_loadGeneration;
            _wsRefreshCts?.Cancel();
            _messageSearchCts?.Cancel();
            _userSearchCts?.Cancel();
            _roomsSyncTimestamp = 0;
            UserSearchQuery = string.Empty;
            UserSearchResults.Clear();
            MessageSearchResults.Clear();
            IsBusy = IsRefreshing = false;
            ErrorMessage = null;
            StatusText = string.Empty;
            Rooms.Clear();
            PendingInvites.Clear();
            Groups.Clear();
            TotalUnreadCount = 0;
            PendingInviteCount = 0;
            _avatarsLoaded = false;
        }
    }

    private void BindCacheToAccount()
    {
        _cache.BindAccount(_authService.CurrentAccount?.Id);
    }

    public ObservableCollection<ChatRoomListItem> Rooms { get; } = [];

    public ObservableCollection<ChatRoomListItem> PendingInvites { get; } = [];

    public ObservableCollection<ChatGroupItemViewModel> Groups { get; } = [];

    public ObservableCollection<UserSearchResultItem> UserSearchResults { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowFullPageLoading))]
    [NotifyPropertyChangedFor(nameof(ShowFullPageError))]
    [NotifyPropertyChangedFor(nameof(ShowInlineError))]
    [NotifyPropertyChangedFor(nameof(ShowToolbarBusy))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUserSearchPanel))]
    [NotifyPropertyChangedFor(nameof(UserSearchPanelVisibility))]
    public partial bool IsSearchingUsers { get; set; }

    [ObservableProperty]
    public partial string UserSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUserSearchPanel))]
    [NotifyPropertyChangedFor(nameof(UserSearchPanelVisibility))]
    public partial bool HasUserSearchResults { get; set; }

    [ObservableProperty]
    public partial string UserSearchHintText { get; set; } = "输入用户名实时搜索，点选一键私聊";

    public bool ShowUserSearchPanel => HasUserSearchResults || IsSearchingUsers;

    public Microsoft.UI.Xaml.Visibility UserSearchPanelVisibility =>
        ShowUserSearchPanel
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    partial void OnUserSearchQueryChanged(string value)
    {
        _ = DebouncedSearchUsersAsync(value);
        _ = DebouncedSearchMessagesAsync(value);
    }

    // ---- Full-text message search (shares the search box with user search) ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMessageSearchPanel))]
    [NotifyPropertyChangedFor(nameof(MessageSearchPanelVisibility))]
    public partial bool IsSearchingMessages { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMessageSearchPanel))]
    [NotifyPropertyChangedFor(nameof(MessageSearchPanelVisibility))]
    public partial bool HasMessageSearchResults { get; set; }

    [ObservableProperty]
    public partial string MessageSearchHintText { get; set; } = string.Empty;

    public bool ShowMessageSearchPanel => HasMessageSearchResults || IsSearchingMessages;

    public Microsoft.UI.Xaml.Visibility MessageSearchPanelVisibility =>
        ShowMessageSearchPanel
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    public ObservableCollection<ChatSearchResultItem> MessageSearchResults { get; } = [];

    private CancellationTokenSource? _messageSearchCts;

    private async Task DebouncedSearchMessagesAsync(string? query)
    {
        _messageSearchCts?.Cancel();
        _messageSearchCts = new CancellationTokenSource();
        var token = _messageSearchCts.Token;
        var q = query?.Trim() ?? string.Empty;

        if (q.Length == 0)
        {
            MessageSearchResults.Clear();
            HasMessageSearchResults = false;
            IsSearchingMessages = false;
            MessageSearchHintText = string.Empty;
            return;
        }

        if (q.Length < 2)
        {
            // 1-character queries hit the LIKE path but yield noisy results in CJK — encourage
            // a second character before paying the scan cost.
            MessageSearchHintText = "再输入一个字符开始搜索…";
            return;
        }

        try
        {
            IsSearchingMessages = true;
            MessageSearchHintText = "正在搜索本地聊天记录…";

            await Task.Delay(280, token).ConfigureAwait(true);
            if (token.IsCancellationRequested)
            {
                return;
            }

            var searchService = App.Services.GetRequiredService<IChatSearchService>();
            var request = new Models.ChatSearchRequest(q, new Models.ChatSearchFilter(RoomId: null, Take: 60));
            var page = await Task.Run(() => searchService.SearchAsync(request, token), token).ConfigureAwait(true);

            if (token.IsCancellationRequested)
            {
                return;
            }

            MessageSearchResults.Clear();
            foreach (var row in page.Rows)
            {
                MessageSearchResults.Add(new ChatSearchResultItem(row));
            }

            HasMessageSearchResults = MessageSearchResults.Count > 0;
            MessageSearchHintText = page.Rows.Count > 0
                ? $"找到 {page.Rows.Count} 条消息 · 来源 {(page.Source == Models.ChatSearchSource.Like ? "LIKE 兜底（≤2 字）" : "FTS5")} · 点击跳转"
                : "没有匹配消息";
        }
        catch (OperationCanceledException)
        {
            // debounce / superseded query
        }
        catch (Exception ex)
        {
            MessageSearchHintText = $"搜索失败：{ex.Message}";
            HasMessageSearchResults = false;
            MessageSearchResults.Clear();
            System.Diagnostics.Debug.WriteLine($"[ChatView] message search failed: {ex}");
        }
        finally
        {
            IsSearchingMessages = false;
        }
    }

    private async Task DebouncedSearchUsersAsync(string? query)
    {
        _userSearchCts?.Cancel();
        _userSearchCts = new CancellationTokenSource();
        var token = _userSearchCts.Token;
        var q = query?.Trim() ?? string.Empty;

        if (q.Length == 0)
        {
            UserSearchResults.Clear();
            HasUserSearchResults = false;
            UserSearchHintText = "输入用户名实时搜索，点选一键私聊";
            return;
        }

        if (q.Length < 2 && !Guid.TryParse(q, out _))
        {
            UserSearchHintText = "至少输入 2 个字符…";
            return;
        }

        try
        {
            await Task.Delay(280, token).ConfigureAwait(true);
            if (token.IsCancellationRequested)
            {
                return;
            }

            // Silent search (no toast spam while typing)
            await SearchUsersCoreAsync(q, showEmptyToast: false).ConfigureAwait(true);
            UserSearchHintText = HasUserSearchResults
                ? $"找到 {UserSearchResults.Count} 人 · 点选私聊"
                : "没有匹配用户";
        }
        catch (OperationCanceledException)
        {
            // debounce
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowToolbarBusy))]
    public partial bool IsRefreshing { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowFullPageError))]
    [NotifyPropertyChangedFor(nameof(ShowInlineError))]
    public partial string? ErrorMessage { get; set; }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool ShowEmptyState => !IsBusy && !HasError && Rooms.Count == 0;

    public bool ShowFullPageLoading => IsBusy && Rooms.Count == 0;

    public bool ShowFullPageError => !IsBusy && HasError && Rooms.Count == 0;

    public bool ShowInlineError => !IsBusy && HasError && Rooms.Count > 0;

    public bool ShowToolbarBusy => (IsBusy || IsRefreshing) && Rooms.Count > 0;

    public Visibility GroupsEmptyVisibility =>
        Groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    [RelayCommand]
    private void ClearSelectedGroup() => SelectedGroup = null;

    private readonly Dictionary<Guid, ChatRoomListItem> _roomById = [];
    private int _roomUnreadTotal;
    private bool _hasRoomItems;

    private void AdjustUnread(int delta) => _roomUnreadTotal += delta;

    private void TrackRoom(ChatRoomListItem row)
    {
        _roomById.Add(row.RoomId, row);
        _roomUnreadTotal += row.UnreadCount;
        row.UnreadDelta += AdjustUnread;
    }

    private void OnRoomsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Move) return;
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var row in _roomById.Values) row.UnreadDelta -= AdjustUnread;
            _roomById.Clear();
            _roomUnreadTotal = 0;
            foreach (var row in Rooms) TrackRoom(row);
        }
        else
        {
            if (e.OldItems is not null)
                foreach (ChatRoomListItem row in e.OldItems)
                {
                    row.UnreadDelta -= AdjustUnread;
                    _roomUnreadTotal -= row.UnreadCount;
                    _roomById.Remove(row.RoomId);
                }
            if (e.NewItems is not null)
                foreach (ChatRoomListItem row in e.NewItems) TrackRoom(row);
        }

        if (_hasRoomItems == (Rooms.Count != 0)) return;
        _hasRoomItems = Rooms.Count != 0;
        NotifyRoomCollectionState();
    }

    private void NotifyRoomCollectionState()
    {
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowFullPageLoading));
        OnPropertyChanged(nameof(ShowFullPageError));
        OnPropertyChanged(nameof(ShowInlineError));
        OnPropertyChanged(nameof(ShowToolbarBusy));
    }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int TotalUnreadCount { get; set; }

    [ObservableProperty]
    public partial string NewGroupName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DirectUserIdText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RealmSlugText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedGroupIdText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MoveRoomIdText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string GroupEditName { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedGroup))]
    [NotifyPropertyChangedFor(nameof(SelectedGroupPanelVisibility))]
    public partial ChatGroupItemViewModel? SelectedGroup { get; set; }

    public bool HasSelectedGroup => SelectedGroup is not null;

    public Visibility SelectedGroupPanelVisibility =>
        HasSelectedGroup ? Visibility.Visible : Visibility.Collapsed;

    partial void OnSelectedGroupChanged(ChatGroupItemViewModel? value)
    {
        SelectedGroupIdText = value?.Id.ToString("D") ?? string.Empty;
        GroupEditName = value?.Name ?? string.Empty;
    }

    [ObservableProperty]
    public partial string WsStatusText { get; set; } = "WS: 未连接";

    [ObservableProperty]
    public partial string SyncStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingInvites))]
    [NotifyPropertyChangedFor(nameof(PendingInvitesVisibility))]
    public partial int PendingInviteCount { get; set; }

    public bool HasPendingInvites => PendingInviteCount > 0;

    public Visibility PendingInvitesVisibility =>
        HasPendingInvites ? Visibility.Visible : Visibility.Collapsed;

    public bool HasCache => Rooms.Count > 0 || _cache.TryGetRooms(out _);

    public bool IsCacheFresh => _cache.IsRoomsFresh() && Rooms.Count > 0;

    public event EventHandler<ChatRoomListItem>? RoomSelected;

    /// <summary>
    /// Load list. Uses cache when available; only clears UI on full reload.
    /// </summary>
    public void EnsureRealtimeStarted()
    {
        if (!_wsHooked)
        {
            _wsHooked = true;
            _ws.StateChanged += OnWsStateChanged;
            _ws.PacketReceived += OnWsPacket;
        }

        _messageNotifier.Start();
        if (_ws.State is ChatWsConnectionState.Disconnected or ChatWsConnectionState.Error)
            _ = ConnectWsAsync();
    }

    private async Task ConnectWsAsync()
    {
        try
        {
            await _ws.ConnectAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            WsStatusText = $"WS: 失败 {ex.Message}";
        }
    }

    private void OnWsStateChanged(object? sender, ChatWsConnectionState state)
    {
        void Apply()
        {
            WsStatusText = state switch
            {
                ChatWsConnectionState.Connected => "WS: 已连接",
                ChatWsConnectionState.Connecting => "WS: 连接中…",
                ChatWsConnectionState.Error => "WS: 错误",
                _ => "WS: 未连接",
            };
        }

        if (App.DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(Apply);
            return;
        }

        Apply();
    }

    private void OnWsPacket(object? sender, ChatWsPacket packet)
    {
        if (string.IsNullOrWhiteSpace(packet.Type))
        {
            return;
        }

        // Ephemeral typing/presence events never alter room rows or unread counters.
        if (packet.Type.Contains("typing", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Fast incremental path: apply new/edited messages or read receipts directly to the
        // single matching ChatRoomListItem in O(1) without firing 6 HTTP requests + full rebuild.
        var isNewMessage = packet.Type.Equals("messages.new", StringComparison.OrdinalIgnoreCase)
            || packet.Type.Equals("message.new", StringComparison.OrdinalIgnoreCase)
            || packet.Type.Equals("messages.created", StringComparison.OrdinalIgnoreCase)
            || packet.Type.Equals("message.created", StringComparison.OrdinalIgnoreCase);
        var isMessageEdit = !isNewMessage
            && (packet.Type.Equals("messages.update", StringComparison.OrdinalIgnoreCase)
                || packet.Type.Equals("message.update", StringComparison.OrdinalIgnoreCase)
                || packet.Type.Equals("messages.edit", StringComparison.OrdinalIgnoreCase)
                || packet.Type.Equals("message.edit", StringComparison.OrdinalIgnoreCase));

        if ((isNewMessage || isMessageEdit)
            && packet.Data is { ValueKind: System.Text.Json.JsonValueKind.Object } msgData)
        {
            SnChatMessage? parsed = null;
            try
            {
                parsed = System.Text.Json.JsonSerializer.Deserialize<SnChatMessage>(msgData, JsonDefaults.Options);
            }
            catch
            {
                // Fall back to debounced refresh if payload cannot be deserialized cleanly.
            }

            if (parsed is { ChatRoomId: var roomId } && roomId != Guid.Empty)
            {
                var captured = parsed;
                void ApplyMsg() => ApplyIncrementalWsMessage(captured, isNewMessage);
                if (App.DispatcherQueue is { } dq && !dq.HasThreadAccess)
                {
                    dq.TryEnqueue(ApplyMsg);
                }
                else
                {
                    ApplyMsg();
                }

                return;
            }
        }

        if ((packet.Type.Equals("messages.read", StringComparison.OrdinalIgnoreCase)
             || packet.Type.Equals("message.read", StringComparison.OrdinalIgnoreCase))
            && packet.Data is { ValueKind: System.Text.Json.JsonValueKind.Object } readData
            && TryReadGuidProperty(readData, "chat_room_id", out var readRoomId))
        {
            void ApplyRead() => ApplyIncrementalWsRead(readRoomId);
            if (App.DispatcherQueue is { } dq && !dq.HasThreadAccess)
            {
                dq.TryEnqueue(ApplyRead);
            }
            else
            {
                ApplyRead();
            }

            return;
        }

        // Structural room/invite/group/deletion events fall back to debounced soft refresh.
        if (!packet.Type.StartsWith("messages.", StringComparison.OrdinalIgnoreCase) &&
            !packet.Type.StartsWith("chat.", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (App.DispatcherQueue is { } dispatcher && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(ScheduleWsRefresh);
            return;
        }

        ScheduleWsRefresh();
    }

    private void ApplyIncrementalWsMessage(SnChatMessage message, bool isNewMessage)
    {
        if (!_roomById.TryGetValue(message.ChatRoomId, out var row))
        {
            ScheduleWsRefresh();
            return;
        }

        var isOwn = ChatMessageNotifier.IsOwnMessage(message, _authService.CurrentAccount?.Id);
        var isActiveRoom = _messageNotifier.ActiveRoomId is { } active && active == message.ChatRoomId;
        var nextUnread = isNewMessage && !isOwn && !isActiveRoom
            ? row.UnreadCount + 1
            : row.UnreadCount;
        var stamp = message.EditedAt ?? message.UpdatedAt ?? message.CreatedAt;

        var (previewChanged, unreadChanged) = row.ApplySync(message, nextUnread, stamp);
        if (previewChanged && !ReferenceEquals(Rooms[0], row))
        {
            var index = Rooms.IndexOf(row);
            if (index > 0) Rooms.Move(index, 0);
        }

        if (unreadChanged)
        {
            TotalUnreadCount = _roomUnreadTotal;
            NoteLocalUnreadChange();
        }

        if (previewChanged || unreadChanged)
        {
            _ = _cache.UpdateRoomPreviewPersistedAsync(
                message.ChatRoomId,
                message,
                row.UnreadCount,
                message.RoomSequence,
                stamp);
            RefreshStatusText();
        }
    }

    private void ApplyIncrementalWsRead(Guid roomId)
    {
        if (!_roomById.TryGetValue(roomId, out var row) || row.UnreadCount == 0) return;
        row.MarkReadLocal();
        TotalUnreadCount = _roomUnreadTotal;
        NoteLocalUnreadChange();
        _ = _cache.MarkRoomReadPersistedAsync(roomId, row.PreviewSequence);
        RefreshStatusText();
    }

    private static bool TryReadGuidProperty(System.Text.Json.JsonElement obj, string name, out Guid value)
    {
        if (obj.TryGetProperty(name, out var prop)
            && prop.ValueKind == System.Text.Json.JsonValueKind.String
            && Guid.TryParse(prop.GetString(), out value)
            && value != Guid.Empty)
        {
            return true;
        }

        value = Guid.Empty;
        return false;
    }

    private void ScheduleWsRefresh()
    {
        _wsRefreshCts?.Cancel();
        _wsRefreshCts?.Dispose();
        _wsRefreshCts = new CancellationTokenSource();
        _ = RefreshAfterWsQuietAsync(_wsRefreshCts.Token);
    }

    private async Task RefreshAfterWsQuietAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(true);
            if (!token.IsCancellationRequested)
            {
                await RefreshAsync(silent: true).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer packet
        }
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        var session = _authSession.Version;
        EnsureRealtimeStarted();
        BindCacheToAccount();

        // A successful empty response has no room rows to restore from memory or disk.
        if (!_emptyRoomsRefresh.IsDue && !HasCache) return;

        // Project L1 / SQLite → UI before network (fully async; no sync-over-async).
        await ApplyRoomsFromCacheIfEmptyAsync().ConfigureAwait(true);
        if (session != _authSession.Version || _authSession.IsTransitioning) return;

        // Soft entry: show cache immediately, refresh in background if stale.
        if (IsCacheFresh)
        {
            RefreshStatusText();
            StatusText += "（缓存）";
            return;
        }

        if (HasCache)
        {
            await RefreshAsync(silent: true).ConfigureAwait(true);
            return;
        }

        await RefreshAsync(silent: false).ConfigureAwait(true);
    }

    /// <summary>Fill list from L1 / SQLite (Phase 6) without hitting the network.</summary>
    private async Task ApplyRoomsFromCacheIfEmptyAsync()
    {
        if (Rooms.Count > 0)
        {
            return;
        }

        var session = _authSession.Version;
        var meId = _authService.CurrentAccount?.Id;
        bool OwnsCache() => session == _authSession.Version && !_authSession.IsTransitioning
            && meId == _authService.CurrentAccount?.Id && meId == _cache.BoundAccountId;

        if (!_cache.TryGetRooms(out var rooms) || rooms.Count == 0)
        {
            if (!await _cache.HydrateRoomsFromDiskAsync().ConfigureAwait(false)
                || !_cache.TryGetRooms(out rooms)
                || rooms.Count == 0)
            {
                return;
            }
        }

        if (!OwnsCache()) return;
        _cache.TryGetSummary(out var summary);
        var dict = summary as Dictionary<string, ChatSummaryResponse>
                   ?? summary.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        var items = BuildItems(rooms.ToList(), dict.Count > 0 ? dict : null, meId);

        // MergeRooms / collection mutations must run on UI when we resumed off-UI after await.
        await RunOnUiAsync(() =>
        {
            if (Rooms.Count > 0 || !OwnsCache())
            {
                return;
            }

            MergeRooms(items);

            if (_cache.TotalUnread is { } unread)
            {
                TotalUnreadCount = unread;
            }
            else
            {
                TotalUnreadCount = _roomUnreadTotal;
            }

            if (_cache.TryGetInvites(out var invites) && invites.Count > 0)
            {
                PendingInvites.Clear();
                foreach (var room in invites)
                {
                    PendingInvites.Add(new ChatRoomListItem(room, null, _imageLoader, meId));
                }

                PendingInviteCount = PendingInvites.Count;
            }

            RefreshStatusText();
        }).ConfigureAwait(true);
    }

    private static Task RunOnUiAsync(Action action)
    {
        var dq = App.DispatcherQueue;
        if (dq is null || dq.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dq.TryEnqueue(() =>
            {
                try
                {
                    action();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
        {
            tcs.TrySetCanceled();
        }

        return tcs.Task;
    }

    [RelayCommand]
    private async Task ForceRefreshAsync()
        => await RefreshAsync(silent: false).ConfigureAwait(true);

    private async Task RefreshAsync(bool silent)
    {
        var gen = ++_loadGeneration;
        var session = _authSession.Version;
        var meId = _authService.CurrentAccount?.Id;
        bool IsCurrent() => gen == _loadGeneration && session == _authSession.Version
            && !_authSession.IsTransitioning && meId == _authService.CurrentAccount?.Id;

        try
        {
            if (silent)
            {
                IsRefreshing = true;
            }
            else
            {
                IsBusy = true;
                ErrorMessage = null;
            }

            if (!IsCurrent()) return;
            BindCacheToAccount();
            var writer = _cache.CaptureWriter();
            var pendingRoomListRepair = _cache.FindPendingRepair(Guid.Empty);
            var roomsFromServer = false;
            var summaryTask = FetchChatSummaryAsync();
            var unreadRevision = Volatile.Read(ref _localUnreadRevision);
            var unreadTask = FetchUnreadCountAsync();
            var invitesTask = FetchChatInvitesAsync();
            var groupsTask = FetchChatGroupsAsync();
            var syncTask = FetchRoomSyncAsync();

            List<SnChatRoom> rooms;
            try
            {
                rooms = await _api.GetChatRoomsAsync().ConfigureAwait(true);
                roomsFromServer = true;
                if (!IsCurrent()) return;
                // L1 only until summary arrives; then PersistRoomsFullAsync with remove-missing.
                if (writer is not null)
                    await _cache.SetRoomsAsync(rooms, persistSqlite: false, expectedWriter: writer);
            }
            catch (Exception ex) when (ex is SolarApiException or System.Text.Json.JsonException)
            {
                if (!IsCurrent()) return;
                rooms = [];
                if (_cache.TryGetRooms(out var mem) && mem.Count > 0)
                {
                    rooms = mem.ToList();
                    if (!silent)
                    {
                        StatusText = "内存缓存会话列表";
                    }
                }
                else if (await _cache.HydrateRoomsFromDiskAsync().ConfigureAwait(true)
                         && IsCurrent()
                         && _cache.TryGetRooms(out var disk)
                         && disk.Count > 0)
                {
                    rooms = disk.ToList();
                    if (!silent)
                    {
                        StatusText = "本地库会话列表";
                    }
                }
                else if (!HasCache)
                {
                    if (!IsCurrent()) return;
                    ErrorMessage = $"会话列表：{(ex as SolarApiException)?.ApiMessage ?? ex.Message}";
                }
            }

            if (!IsCurrent())
            {
                return;
            }

            Dictionary<string, ChatSummaryResponse>? cachedSummary = null;
            if (_cache.TryGetSummary(out var cachedRaw) && cachedRaw.Count > 0)
            {
                cachedSummary = cachedRaw as Dictionary<string, ChatSummaryResponse>
                    ?? cachedRaw.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            }

            if (Rooms.Count == 0 && (rooms.Count > 0 || cachedSummary is { Count: > 0 }))
            {
                var initialItems = await BoundedPriorityWorkQueue.Shared
                    .RunAsync(WorkPriority.High, () => BuildItems(rooms, cachedSummary, meId))
                    .ConfigureAwait(true);
                if (!IsCurrent())
                {
                    return;
                }

                MergeRooms(initialItems);
            }

            var (summaryResult, summaryOk) = await summaryTask.ConfigureAwait(true);
            Dictionary<string, ChatSummaryResponse>? summary = summaryResult;
            if (!IsCurrent())
            {
                return;
            }

            if (summaryOk)
            {
                if (summary is not null)
                {
                    KeepLocalReads(summary);
                    if (writer is not null)
                        _cache.SetSummary(summary, expectedWriter: writer);
                    var finalItems = await BoundedPriorityWorkQueue.Shared
                        .RunAsync(WorkPriority.High, () => BuildItems(rooms, summary, meId))
                        .ConfigureAwait(true);
                    if (!IsCurrent())
                    {
                        return;
                    }

                    MergeRooms(finalItems);
                }
            }
            else
            {
                summary = cachedSummary;
                if (Rooms.Count > 0 && (rooms.Count > 0 || summary is { Count: > 0 }))
                {
                    var fallbackItems = await BoundedPriorityWorkQueue.Shared
                        .RunAsync(WorkPriority.High, () => BuildItems(rooms, summary, meId))
                        .ConfigureAwait(true);
                    if (!IsCurrent())
                    {
                        return;
                    }

                    MergeRooms(fallbackItems);
                }
            }

            if (!IsCurrent())
            {
                return;
            }

            // Paint uses the rooms already in hand. SQLite waits until after that.
            // An account-wide repair covers summary rows, so a cached summary must not clear it,
            // and the marker is removed only after this batch commits.
            if (rooms.Count > 0 && writer is not null)
            {
                var completedRepair = roomsFromServer && summaryOk && summary is not null
                    ? pendingRoomListRepair
                    : null;
                var committed = await _cache.PersistRoomsFullAsync(
                    rooms, summary, removeMissing: roomsFromServer, completedRepair: completedRepair, expectedWriter: writer);
                if (!IsCurrent())
                {
                    return;
                }

                if (completedRepair is not null && !committed)
                {
                    SyncStatusText = "会话列表已显示，本地库尚未完成修复";
                }
            }

            await RefreshUnreadAndInvitesAsync(gen, unreadTask, invitesTask, unreadRevision).ConfigureAwait(true);
            if (!IsCurrent()) return;
            await RefreshGroupsAsync(gen, groupsTask).ConfigureAwait(true);
            if (!IsCurrent()) return;
            await ApplyRoomsSyncAsync(gen, syncTask, unreadRevision).ConfigureAwait(true);
            if (!IsCurrent()) return;

            if (roomsFromServer && rooms.Count == 0 && Rooms.Count == 0)
                _emptyRoomsRefresh.MarkLoaded();
            else
                _emptyRoomsRefresh.Invalidate();

            RefreshStatusText();
            if (Rooms.Count > 0
                && ErrorMessage is not null
                && ErrorMessage.StartsWith("会话列表：", StringComparison.Ordinal))
            {
                ErrorMessage = null;
            }
            else if (Rooms.Count == 0 && ErrorMessage is null)
            {
                StatusText = "暂无会话";
            }

            // Room avatars paint via FastWin2DImage + AvatarUrl (no BitmapImage prefetch).
            if (!_avatarsLoaded)
            {
                _avatarsLoaded = true;
            }
        }
        catch (Exception ex)
        {
            if (!IsCurrent()) return;
            if (!HasCache)
            {
                ErrorMessage = ex.Message;
                StatusText = "加载失败";
            }
        }
        finally
        {
            if (gen == _loadGeneration)
            {
                IsBusy = false;
                IsRefreshing = false;
            }
        }
    }

    /// <summary>Mark room read on server + local badge clear.</summary>
    public async Task MarkRoomReadAsync(Guid roomId)
    {
        var accountId = _authService.CurrentAccount?.Id;
        var writer = _cache.CaptureWriter();
        var readVersion = await MarkRoomReadLocalAsync(roomId);
        if (accountId is null || _authService.CurrentAccount?.Id != accountId || !ReferenceEquals(_cache.CaptureWriter(), writer))
        {
            return;
        }

        try
        {
            await _api.MarkChatRoomReadAsync(roomId.ToString()).ConfigureAwait(true);
            if (_authService.CurrentAccount?.Id != accountId || !ReferenceEquals(_cache.CaptureWriter(), writer)) return;
            _roomById.GetValueOrDefault(roomId)?.ClearReadMark(readVersion);
            NoteLocalUnreadChange();
        }
        catch
        {
            // ignore network; local already cleared and the read mark stays until the server agrees
        }

        RefreshStatusText();
    }

    public async Task<int> MarkRoomReadLocalAsync(Guid roomId)
    {
        var item = _roomById.GetValueOrDefault(roomId);
        var lastSeq = item?.PreviewSequence ?? 0L;
        if (_cache.TryGetRoomMessages(roomId, out var entry) && entry.Messages.Count > 0)
        {
            lastSeq = Math.Max(lastSeq, entry.Messages.Max(m => m.RoomSequence));
        }

        NoteLocalUnreadChange();
        var version = item?.MarkReadLocal() ?? 0;
        TotalUnreadCount = _roomUnreadTotal;
        // Phase 6: single-row SQLite UPDATE (not whole JSON rewrite).
        await _cache.MarkRoomReadPersistedAsync(roomId, lastSeq);
        RefreshStatusText();
        return version;
    }

    [RelayCommand]
    private void OpenRoom(ChatRoomListItem? item)
    {
        if (item is null)
        {
            return;
        }

        // Clear unread immediately when entering
        NoteLocalUnreadChange();
        // The detail page marks the local row during initialization and sends
        // the read receipt when the room session starts.
        if (RoomSelected is not null) RoomSelected.Invoke(this, item);
        else _ = MarkRoomReadAsync(item.RoomId);
    }

    [RelayCommand]
    private async Task MarkAllReadAsync()
    {
        var writer = _cache.CaptureWriter();
        if (writer is null)
        {
            _toast.Error("本地数据库未绑定，未能保存已读状态。");
            return;
        }

        var requestedAt = DateTimeOffset.UtcNow;
        var reads = Rooms.ToDictionary(room => room.RoomId, room =>
            (Sequence: LocalReadSequence(room), Version: room.ReadMarkVersion));
        try
        {
            var storedRooms = await _roomStore.GetRoomsOrderedAsync().ConfigureAwait(true);
            if (!ReferenceEquals(_cache.CaptureWriter(), writer)) return;
            var boundaries = reads.ToDictionary(pair => pair.Key, pair => pair.Value.Sequence);
            foreach (var room in storedRooms)
            {
                if ((room.LastMessageAt ?? room.LastActivity) <= requestedAt)
                {
                    boundaries.TryAdd(room.RoomId, room.LastMessageSequence ?? 0);
                }
            }

            var operation = new MarkRoomsReadOp(boundaries.Select(pair => (pair.Key, pair.Value)).ToArray(), requestedAt);
            await _api.MarkAllChatRoomsReadAsync().ConfigureAwait(true);
            if (!ReferenceEquals(_cache.CaptureWriter(), writer)) return;
            await _cache.MarkRoomsReadPersistedAsync(operation, writer).ConfigureAwait(true);
            if (!ReferenceEquals(_cache.CaptureWriter(), writer)) return;
            NoteLocalUnreadChange();
            foreach (var room in Rooms)
            {
                if (reads.TryGetValue(room.RoomId, out var read))
                {
                    room.ApplyConfirmedRead(read.Sequence, read.Version, requestedAt);
                }
            }

            TotalUnreadCount = _roomUnreadTotal;
            _cache.TotalUnread = TotalUnreadCount;
            RefreshStatusText();
            _toast.Success("已全部标为已读");
        }
        catch (OperationCanceledException)
        {
            // Account changed before the operation was acknowledged.
        }
        catch (Exception ex) when (ex is SolarApiException or IOException or InvalidOperationException)
        {
            var message = ex is SolarApiException api ? api.ApiMessage ?? api.Message : ex.Message;
            _toast.Error($"全部已读失败：{message}");
        }
    }

    private long LocalReadSequence(ChatRoomListItem room)
    {
        var sequence = room.PreviewSequence;
        if (_cache.TryGetRoomMessages(room.RoomId, out var entry) && entry.Messages.Count > 0)
        {
            sequence = Math.Max(sequence, entry.Messages.Max(message => message.RoomSequence));
        }

        return sequence;
    }

    [RelayCommand]
    private async Task CreateGroupRoomAsync()
    {
        var name = GroupEditName.Trim();
        if (name.Length == 0)
        {
            _toast.Show("请输入群名称");
            return;
        }

        try
        {
            IsBusy = true;
            var room = await _api.CreateChatRoomAsync(new ChatRoomRequest
            {
                Name = name,
                IsPublic = false,
            }).ConfigureAwait(true);

            NewGroupName = string.Empty;
            if (!_roomById.TryGetValue(room.Id, out var existing))
                Rooms.Insert(0, new ChatRoomListItem(room, null, _imageLoader, _authService.CurrentAccount?.Id));
            else if (!ReferenceEquals(Rooms[0], existing))
                Rooms.Move(Rooms.IndexOf(existing), 0);
            // Keep singleton API cache in sync with UI
            if (_cache.TryGetRooms(out var cachedRooms))
            {
                var merged = new List<SnChatRoom> { room };
                merged.AddRange(cachedRooms.Where(r => r.Id != room.Id));
                await _cache.SetRoomsAsync(merged);
            }
            else
            {
                await _cache.SetRoomsAsync([room]);
            }

            RefreshStatusText();
            _toast.Success("群聊已创建");
            OpenRoom(Rooms[0]);
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"创建失败：{ex.ApiMessage ?? ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SearchUsersAsync()
    {
        var q = UserSearchQuery.Trim();
        if (q.Length == 0)
        {
            UserSearchResults.Clear();
            HasUserSearchResults = false;
            return;
        }

        // UUID pasted → no need to search; fill direct id box.
        if (Guid.TryParse(q, out var pastedId))
        {
            DirectUserIdText = pastedId.ToString("D");
            await OpenDirectChatWithUserIdAsync(pastedId).ConfigureAwait(true);
            return;
        }

        await SearchUsersCoreAsync(q, showEmptyToast: true).ConfigureAwait(true);
    }

    private async Task SearchUsersCoreAsync(string q, bool showEmptyToast)
    {
        try
        {
            IsSearchingUsers = true;
            var list = await _api.SearchAccountsAsync(q, take: 20).ConfigureAwait(true);
            UserSearchResults.Clear();
            foreach (var acc in list)
            {
                if (acc.Id == Guid.Empty)
                {
                    continue;
                }

                // Skip self
                if (_authService.CurrentAccount?.Id is { } me && acc.Id == me)
                {
                    continue;
                }

                UserSearchResults.Add(new UserSearchResultItem(acc));
            }

            HasUserSearchResults = UserSearchResults.Count > 0;
            if (!HasUserSearchResults)
            {
                if (showEmptyToast)
                {
                    _toast.Show("没有找到用户");
                }
            }
            else
            {
                _ = LoadUserSearchAvatarsAsync();
            }
        }
        catch (SolarApiException ex)
        {
            UserSearchResults.Clear();
            HasUserSearchResults = false;
            if (showEmptyToast)
            {
                _toast.Error($"搜索失败：{ex.ApiMessage ?? ex.Message}");
            }
        }
        finally
        {
            IsSearchingUsers = false;
        }
    }

    [RelayCommand]
    private async Task StartDirectChatAsync()
    {
        var text = DirectUserIdText.Trim();
        if (!Guid.TryParse(text, out var userId))
        {
            // Fallback: treat as search query
            if (!string.IsNullOrWhiteSpace(UserSearchQuery) || !string.IsNullOrWhiteSpace(text))
            {
                if (string.IsNullOrWhiteSpace(UserSearchQuery))
                {
                    UserSearchQuery = text;
                }

                await SearchUsersAsync().ConfigureAwait(true);
                return;
            }

            _toast.Show("请搜索用户名，或输入对方账号 UUID");
            return;
        }

        await OpenDirectChatWithUserIdAsync(userId).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task StartDirectChatWithUserAsync(UserSearchResultItem? user)
    {
        if (user is null || user.AccountId == Guid.Empty)
        {
            return;
        }

        await OpenDirectChatWithUserIdAsync(user.AccountId, displayName: user.Nick).ConfigureAwait(true);
    }

    private async Task OpenDirectChatWithUserIdAsync(Guid userId, string? displayName = null)
    {
        try
        {
            IsBusy = true;
            var item = await EnsureDirectChatAsync(userId, displayName).ConfigureAwait(true);
            if (item is null)
            {
                return;
            }

            DirectUserIdText = string.Empty;
            UserSearchQuery = string.Empty;
            UserSearchResults.Clear();
            HasUserSearchResults = false;

            _toast.Success(string.IsNullOrWhiteSpace(displayName) ? "已打开私聊" : $"已打开与 {displayName} 的私聊");
            OpenRoom(item);
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"私聊失败：{ex.ApiMessage ?? ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Create or reopen a direct chat and ensure it appears in the room list.
    /// Used by home / user profile "私聊" entry points.
    /// </summary>
    public async Task<ChatRoomListItem?> EnsureDirectChatAsync(Guid userId, string? displayName = null)
    {
        if (userId == Guid.Empty)
        {
            return null;
        }

        var existing = await _api.GetDirectChatAsync(userId).ConfigureAwait(true);
        var room = existing ?? await _api.CreateDirectChatAsync(userId).ConfigureAwait(true);

        if (string.IsNullOrWhiteSpace(room.Name) && !string.IsNullOrWhiteSpace(displayName))
        {
            room.Name = displayName;
        }

        var item = _roomById.GetValueOrDefault(room.Id);
        if (item is null)
        {
            item = new ChatRoomListItem(room, null, _imageLoader, _authService.CurrentAccount?.Id);
            Rooms.Insert(0, item);
            if (_cache.TryGetRooms(out var cachedRooms))
            {
                var merged = new List<SnChatRoom> { room };
                merged.AddRange(cachedRooms.Where(r => r.Id != room.Id));
                await _cache.SetRoomsAsync(merged);
            }
            else
            {
                await _cache.SetRoomsAsync([room]);
            }
        }

        RefreshStatusText();
        return item;
    }

    /// <summary>Open a room (fires RoomSelected for ChatPage navigation).</summary>
    public void OpenRoomExternal(ChatRoomListItem item) => OpenRoom(item);

    private Task LoadUserSearchAvatarsAsync()
    {
        // Avatars: FastWin2DImage binds AvatarUrl (GPU). No BitmapImage prefetch.
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task AcceptInviteAsync(ChatRoomListItem? invite)
    {
        if (invite is null)
        {
            return;
        }

        try
        {
            await _api.AcceptChatInviteAsync(invite.RoomId).ConfigureAwait(true);
            PendingInvites.Remove(invite);
            PendingInviteCount = PendingInvites.Count;
            await ForceRefreshAsync().ConfigureAwait(true);
            _toast.Success("已接受邀请");
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"接受失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand]
    private async Task DeclineInviteAsync(ChatRoomListItem? invite)
    {
        if (invite is null)
        {
            return;
        }

        try
        {
            await _api.DeclineChatInviteAsync(invite.RoomId).ConfigureAwait(true);
            PendingInvites.Remove(invite);
            PendingInviteCount = PendingInvites.Count;
            _toast.Success("已拒绝邀请");
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"拒绝失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    private async Task<(Dictionary<string, ChatSummaryResponse>? Summary, bool Ok)> FetchChatSummaryAsync()
    {
        try
        {
            return (await _api.GetChatSummaryAsync().ConfigureAwait(false), true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, false);
        }
    }

    private async Task<(int Total, bool Ok)> FetchUnreadCountAsync()
    {
        try
        {
            return (await _api.GetChatUnreadCountAsync().ConfigureAwait(false), true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (0, false);
        }
    }

    private async Task<(List<SnChatRoom>? Invites, bool Ok)> FetchChatInvitesAsync()
    {
        try
        {
            return (await _api.GetChatInvitesAsync().ConfigureAwait(false), true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, false);
        }
    }

    private async Task<(List<SnChatGroup>? Groups, bool Ok)> FetchChatGroupsAsync()
    {
        try
        {
            return (await _api.GetChatGroupsAsync().ConfigureAwait(false), true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, false);
        }
    }

    private async Task<(ChatRoomSyncResponse? Sync, Exception? Error)> FetchRoomSyncAsync()
    {
        try
        {
            return (await _api.SyncChatRoomsAsync(_roomsSyncTimestamp).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, ex);
        }
    }

    private int _localUnreadRevision;

    private void NoteLocalUnreadChange() => Interlocked.Increment(ref _localUnreadRevision);

    private bool LocalUnreadMoved(int revisionAtRequest)
        => Volatile.Read(ref _localUnreadRevision) != revisionAtRequest
           || Rooms.Any(room => room.ReadMarkedAt is not null);

    private void ApplyUnreadTotal(int serverTotal, bool serverOk, int revisionAtRequest)
    {
        var sum = _roomUnreadTotal;
        if (serverOk && !LocalUnreadMoved(revisionAtRequest))
        {
            TotalUnreadCount = serverTotal;
        }
        else if (LocalUnreadMoved(revisionAtRequest))
        {
            TotalUnreadCount = sum;
        }
        else
        {
            TotalUnreadCount = _cache.TotalUnread ?? sum;
        }

        _cache.TotalUnread = TotalUnreadCount;
    }

    private async Task RefreshUnreadAndInvitesAsync(
        int gen,
        Task<(int Total, bool Ok)> unreadTask,
        Task<(List<SnChatRoom>? Invites, bool Ok)> invitesTask,
        int unreadRevision)
    {
        var (total, unreadOk) = await unreadTask.ConfigureAwait(true);
        if (gen == _loadGeneration)
        {
            ApplyUnreadTotal(total, unreadOk, unreadRevision);
        }

        var (invites, invitesOk) = await invitesTask.ConfigureAwait(true);
        if (gen != _loadGeneration)
        {
            return;
        }

        if (invitesOk && invites is not null)
        {
            _cache.SetInvites(invites);
            PendingInvites.Clear();
            var meId = _authService.CurrentAccount?.Id;
            foreach (var room in invites)
            {
                PendingInvites.Add(new ChatRoomListItem(room, null, _imageLoader, meId));
            }

            PendingInviteCount = PendingInvites.Count;
            return;
        }

        if (_cache.TryGetInvites(out var cached)
            && PendingInvites.Count == 0
            && cached.Count > 0)
        {
            var meId = _authService.CurrentAccount?.Id;
            foreach (var room in cached)
            {
                PendingInvites.Add(new ChatRoomListItem(room, null, _imageLoader, meId));
            }

            PendingInviteCount = PendingInvites.Count;
        }
    }

    private void RefreshStatusText()
    {
        if (TotalUnreadCount <= 0)
        {
            TotalUnreadCount = _roomUnreadTotal;
        }

        StatusText = PendingInviteCount > 0
            ? $"会话 {Rooms.Count} · 未读 {TotalUnreadCount} · 邀请 {PendingInviteCount}"
            : $"会话 {Rooms.Count} · 未读 {TotalUnreadCount}";
    }

    private Task RefreshGroupsAsync(int gen)
        => RefreshGroupsAsync(gen, FetchChatGroupsAsync());

    private async Task RefreshGroupsAsync(int gen, Task<(List<SnChatGroup>? Groups, bool Ok)> groupsTask)
    {
        var selectedId = SelectedGroup?.Id;
        var (groups, groupsOk) = await groupsTask.ConfigureAwait(true);
        if (gen != _loadGeneration)
        {
            return;
        }

        if (groupsOk && groups is not null)
        {
            _cache.SetGroups(groups);
            Groups.Clear();
            foreach (var g in groups.OrderBy(x => x.Order).ThenBy(x => x.Name))
            {
                Groups.Add(new ChatGroupItemViewModel(g));
            }

            if (selectedId is { } id)
            {
                SelectedGroup = Groups.FirstOrDefault(group => group.Id == id);
            }

            return;
        }

        if (Groups.Count == 0
            && _cache.TryGetGroups(out var cached)
            && cached.Count > 0)
        {
            foreach (var g in cached.OrderBy(x => x.Order).ThenBy(x => x.Name))
            {
                Groups.Add(new ChatGroupItemViewModel(g));
            }

            if (selectedId is { } id)
            {
                SelectedGroup = Groups.FirstOrDefault(group => group.Id == id);
            }
        }
    }

    private async Task ApplyRoomsSyncAsync(
        int gen,
        Task<(ChatRoomSyncResponse? Sync, Exception? Error)> syncTask,
        int unreadRevision)
    {
        var (sync, error) = await syncTask.ConfigureAwait(true);
        if (error is not null)
        {
            if (gen == _loadGeneration)
            {
                SyncStatusText = $"房间同步失败：{error.Message}";
            }

            return;
        }

        try
        {
            if (sync is null || gen != _loadGeneration)
            {
                return;
            }

            if (sync.CurrentTimestamp is { } ts)
            {
                _roomsSyncTimestamp = ts.ToUnixTimeMilliseconds();
            }
            else
            {
                _roomsSyncTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }

            var changeCount = sync.Changes?.Count ?? 0;
            var summaryCount = sync.Summaries?.Count ?? 0;
            SyncStatusText = changeCount + summaryCount > 0
                ? $"房间同步 +{changeCount} 变更 / {summaryCount} 摘要"
                : $"房间同步 ok · ts {_roomsSyncTimestamp}";

            if (sync.Summaries is { Count: > 0 })
            {
                foreach (var s in sync.Summaries)
                {
                    var row = _roomById.GetValueOrDefault(s.RoomId);
                    if (row is null)
                    {
                        continue;
                    }

                    var applied = row.ApplySync(s.LastMessage, s.UnreadCount, s.ChangedAt);
                    if (applied.Preview || applied.Unread)
                    {
                        await _cache.UpdateRoomPreviewPersistedAsync(
                            s.RoomId,
                            applied.Preview ? s.LastMessage : null,
                            applied.Unread ? s.UnreadCount : null,
                            s.LastMessage?.RoomSequence ?? 0,
                            s.ChangedAt);
                    }

                    if (gen != _loadGeneration)
                    {
                        return;
                    }
                }

                TotalUnreadCount = _roomUnreadTotal;
                _cache.TotalUnread = TotalUnreadCount;
            }
            else if (gen == _loadGeneration && LocalUnreadMoved(unreadRevision))
            {
                TotalUnreadCount = _roomUnreadTotal;
                _cache.TotalUnread = TotalUnreadCount;
            }
        }
        catch (Exception ex)
        {
            if (gen == _loadGeneration)
            {
                SyncStatusText = $"房间同步失败：{ex.Message}";
            }
        }
    }

    [RelayCommand]
    private async Task ReconnectWsAsync()
    {
        try
        {
            await _ws.DisconnectAsync().ConfigureAwait(true);
            await _ws.ConnectAsync().ConfigureAwait(true);
            _toast.Success("WebSocket 已重连");
        }
        catch (Exception ex)
        {
            _toast.Error($"WS 重连失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task RunGlobalMessageSyncAsync()
    {
        try
        {
            IsRefreshing = true;
            var resp = await _api.SyncAllChatMessagesAsync(new SyncRequest
            {
                LastSyncTimestamp = 0,
            }).ConfigureAwait(true);

            var n = resp.Messages?.Count ?? resp.TotalCount;
            SyncStatusText = $"全局消息同步：{n} 条";
            _toast.Success($"全局 sync 完成（{n}）");
            await RefreshAsync(silent: true).ConfigureAwait(true);
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"全局 sync 失败：{ex.ApiMessage ?? ex.Message}");
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    [RelayCommand]
    private async Task LoadRealmChatsAsync()
    {
        var slug = RealmSlugText.Trim();
        if (slug.Length == 0)
        {
            _toast.Show("请输入 Realm slug");
            return;
        }

        try
        {
            IsBusy = true;
            var rooms = await _api.GetRealmChatRoomsAsync(slug).ConfigureAwait(true);
            var meId = _authService.CurrentAccount?.Id;
            MergeRooms(rooms.Select(room => new ChatRoomListItem(room, null, _imageLoader, meId)).ToList());

            StatusText = $"Realm «{slug}» · {Rooms.Count} 个聊天";
            _toast.Success($"已加载 Realm 聊天 {Rooms.Count}");
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"Realm 聊天失败：{ex.ApiMessage ?? ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RenameSelectedGroupAsync()
    {
        if (!Guid.TryParse(SelectedGroupIdText.Trim(), out var groupId))
        {
            _toast.Show("请填写分组 UUID（从下方分组列表复制）");
            return;
        }

        var name = NewGroupName.Trim();
        if (name.Length == 0)
        {
            _toast.Show("请输入新的分组名称");
            return;
        }

        try
        {
            await _api.UpdateChatGroupAsync(groupId, new UpdateGroupRequest { Name = name }).ConfigureAwait(true);
            await RefreshGroupsAsync(_loadGeneration).ConfigureAwait(true);
            _toast.Success("分组已更新");
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"分组更新失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedGroupAsync()
    {
        if (!Guid.TryParse(SelectedGroupIdText.Trim(), out var groupId))
        {
            _toast.Show("请填写分组 UUID");
            return;
        }

        try
        {
            await _api.DeleteChatGroupAsync(groupId).ConfigureAwait(true);
            SelectedGroup = null;
            await RefreshGroupsAsync(_loadGeneration).ConfigureAwait(true);
            _toast.Success("分组已删除");
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"删除分组失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand]
    private async Task MoveRoomToSelectedGroupAsync()
    {
        if (!Guid.TryParse(MoveRoomIdText.Trim(), out var roomId))
        {
            // default: first selected-looking = none; use text
            _toast.Show("请填写要移动的会话 Room UUID");
            return;
        }

        Guid? groupId = null;
        if (Guid.TryParse(SelectedGroupIdText.Trim(), out var g))
        {
            groupId = g;
        }

        try
        {
            await _api.MoveRoomToGroupAsync(roomId, groupId).ConfigureAwait(true);
            _toast.Success(groupId is null ? "已移出分组" : "已移入分组");
            await RefreshGroupsAsync(_loadGeneration).ConfigureAwait(true);
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"移动失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand]
    private void UseGroup(ChatGroupItemViewModel? group)
    {
        if (group is null)
        {
            return;
        }

        SelectedGroup = group;
    }

    [RelayCommand]
    private async Task MoveRoomToCurrentGroupAsync(ChatRoomListItem? room)
    {
        if (room is null || SelectedGroup is null)
        {
            _toast.Show("请先在左侧选择一个分组");
            return;
        }

        try
        {
            await _api.MoveRoomToGroupAsync(room.RoomId, SelectedGroup.Id).ConfigureAwait(true);
            _toast.Success($"已移入「{SelectedGroup.Name}」");
            await RefreshGroupsAsync(_loadGeneration).ConfigureAwait(true);
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"移动失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand]
    private async Task RemoveRoomFromGroupAsync(ChatRoomListItem? room)
    {
        if (room is null) return;
        try
        {
            await _api.MoveRoomToGroupAsync(room.RoomId, null).ConfigureAwait(true);
            _toast.Success("已移出分组");
            await RefreshGroupsAsync(_loadGeneration).ConfigureAwait(true);
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"移动失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    private void KeepLocalReads(Dictionary<string, ChatSummaryResponse> summary)
    {
        foreach (var row in Rooms)
        {
            if (row.ReadMarkedAt is null)
            {
                continue;
            }

            if (!summary.TryGetValue(row.RoomId.ToString(), out var item)
                && !summary.TryGetValue(row.RoomId.ToString("D"), out item))
            {
                continue;
            }

            var message = item.LastMessage;
            var stamp = message?.EditedAt ?? message?.UpdatedAt ?? message?.CreatedAt;
            if (row.ShouldKeepUnread(item.UnreadCount, message?.RoomSequence ?? 0, stamp))
            {
                item.UnreadCount = 0;
            }
        }
    }

    private void MergeRooms(List<ChatRoomListItem> next)
    {
        var wanted = new HashSet<Guid>(next.Count);
        foreach (var row in next) wanted.Add(row.RoomId);
        for (var i = Rooms.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Rooms[i].RoomId)) Rooms.RemoveAt(i);

        var position = 0;
        foreach (var incoming in next)
        {
            // Some snapshots contain the same room via multiple groups.
            if (!wanted.Remove(incoming.RoomId)) continue;
            if (!_roomById.TryGetValue(incoming.RoomId, out var current))
            {
                Rooms.Insert(position++, incoming);
                continue;
            }

            if (!ReferenceEquals(Rooms[position], current))
                Rooms.Move(Rooms.IndexOf(current), position);
            if (current.Name == incoming.Name && current.AvatarUrl == incoming.AvatarUrl
                && current.Description == incoming.Description)
            {
                current.MergeSnapshotFrom(incoming);
                current.RefreshRoom(incoming.Room);
            }
            else
            {
                if (current.AvatarImage is not null
                    && string.Equals(current.AvatarUrl, incoming.AvatarUrl, StringComparison.OrdinalIgnoreCase))
                    incoming.SetAuthenticatedAvatar(current.AvatarImage);
                incoming.KeepLocalStateFrom(current);
                Rooms[position] = incoming;
            }
            position++;
        }
    }

    private List<ChatRoomListItem> BuildItems(
        List<SnChatRoom> rooms,
        Dictionary<string, ChatSummaryResponse>? summary,
        Guid? meId)
    {
        if (rooms.Count == 0 && summary is { Count: > 0 })
        {
            var syntheticList = new List<ChatRoomListItem>(summary.Count);
            foreach (var (key, value) in summary)
            {
                if (!Guid.TryParse(key, out var id))
                {
                    continue;
                }

                var synthetic = new SnChatRoom
                {
                    Id = id,
                    Name = value.LastMessage?.ChatRoom?.Name
                        ?? value.LastMessage?.Sender?.Nick
                        ?? value.LastMessage?.Sender?.Account?.Nick
                        ?? "会话",
                    Picture = value.LastMessage?.ChatRoom?.Picture
                        ?? value.LastMessage?.Sender?.Account?.Profile?.Picture,
                    Members = value.LastMessage?.Sender is { } sender
                        ? [new ChatMemberTransmissionObject
                        {
                            Id = sender.Id,
                            AccountId = sender.AccountId,
                            Account = sender.Account,
                            Nick = sender.Nick,
                            Username = sender.Username,
                        }]
                        : null,
                };
                syntheticList.Add(new ChatRoomListItem(synthetic, value, _imageLoader, meId));
            }

            return syntheticList;
        }

        if (rooms.Count == 0)
        {
            return [];
        }

        // Index summary once by Guid to eliminate O(R * S) Guid.ToString() allocations and linear scans.
        Dictionary<Guid, ChatSummaryResponse>? summaryById = null;
        if (summary is { Count: > 0 })
        {
            summaryById = new Dictionary<Guid, ChatSummaryResponse>(summary.Count);
            foreach (var kv in summary)
            {
                if (Guid.TryParse(kv.Key, out var roomId))
                {
                    summaryById.TryAdd(roomId, kv.Value);
                }
            }
        }

        var entries = new (SnChatRoom Room, ChatSummaryResponse? Summary, DateTimeOffset SortKey)[rooms.Count];
        for (var i = 0; i < rooms.Count; i++)
        {
            var room = rooms[i];
            ChatSummaryResponse? s = null;
            summaryById?.TryGetValue(room.Id, out s);
            var sortKey = s?.LastMessage?.CreatedAt
                ?? room.UpdatedAt
                ?? room.CreatedAt
                ?? DateTimeOffset.MinValue;
            entries[i] = (room, s, sortKey);
        }

        if (entries.Length > 1)
        {
            Array.Sort(entries, static (a, b) => b.SortKey.CompareTo(a.SortKey));
        }

        var list = new List<ChatRoomListItem>(entries.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            list.Add(new ChatRoomListItem(entries[i].Room, entries[i].Summary, _imageLoader, meId));
        }

        return list;
    }

    private Task LoadAvatarsAuthenticatedAsync()
    {
        // Avatars: FastWin2DImage binds AvatarUrl (GPU). No BitmapImage prefetch.
        _avatarsLoaded = true;
        return Task.CompletedTask;
    }
}
