using System.Runtime.InteropServices;
using System.Text.Json;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Services;

/// <summary>
/// Background DM / group message alerts via WebSocket + system toast / tray balloon.
/// Only other people's brand-new messages; each message id notifies at most once.
/// </summary>
public sealed class ChatMessageNotifier : IChatMessageNotifier
{
    private const int MaxTrackedIds = 800;
    private const int MaxBackfillEntries = 2048;
    private const long BackfillInFlightSentinel = long.MaxValue;
    private const long BackfillNegativeCacheMs = 5 * 60 * 1000;

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    private readonly IChatWebSocketService _ws;
    private readonly IAuthService _auth;
    private readonly ISystemNotificationService _system;
    private readonly ITrayService _tray;
    private readonly IToastService _inAppToast;
    private readonly IChatDataCache _cache;
    private readonly ISolarApiClient _api;
    private readonly IChatRoomNotifyLevelStore _notifyLevels;

    private readonly object _sync = new();
    private readonly HashSet<Guid> _notifiedMessageIds = [];
    private readonly Queue<Guid> _notifiedOrder = new();
    private readonly Dictionary<Guid, long> _backfillAttemptedAtTick = [];
    private Guid? _activeAccountId;
    private string? _cachedKeywordsRaw;
    private IReadOnlyList<string> _cachedKeywords = [];
    private bool _hooked;

    public ChatMessageNotifier(
        IChatWebSocketService ws,
        IAuthService auth,
        ISystemNotificationService system,
        ITrayService tray,
        IToastService inAppToast,
        IChatDataCache cache,
        ISolarApiClient api,
        IChatRoomNotifyLevelStore notifyLevels)
    {
        _ws = ws;
        _auth = auth;
        _system = system;
        _tray = tray;
        _inAppToast = inAppToast;
        _cache = cache;
        _api = api;
        _notifyLevels = notifyLevels;
    }

    public Guid? ActiveRoomId { get; set; }

    public void Start()
    {
        if (!_auth.IsAuthenticated)
        {
            return;
        }

        lock (_sync)
        {
            _activeAccountId = _auth.CurrentAccount?.Id;
            if (!_hooked)
            {
                _hooked = true;
                _ws.PacketReceived += OnPacket;
                _auth.AuthenticationStateChanged += OnAuthChanged;
            }
        }

        _ = EnsureConnectedAsync();
    }

    public void Stop()
    {
        lock (_sync)
        {
            if (!_hooked)
            {
                return;
            }

            _hooked = false;
            _ws.PacketReceived -= OnPacket;
            _auth.AuthenticationStateChanged -= OnAuthChanged;
        }
    }

    private void OnAuthChanged(object? sender, EventArgs e)
    {
        var currentAccountId = _auth.IsAuthenticated ? _auth.CurrentAccount?.Id : null;
        var sessionChanged = false;
        lock (_sync)
        {
            if (!_auth.IsAuthenticated || currentAccountId != _activeAccountId)
            {
                _activeAccountId = currentAccountId;
                _notifiedMessageIds.Clear();
                _notifiedOrder.Clear();
                _backfillAttemptedAtTick.Clear();
                sessionChanged = true;
            }
        }

        if (sessionChanged)
        {
            _notifyLevels.Clear();
        }

        if (_auth.IsAuthenticated)
        {
            _ = EnsureConnectedAsync();
        }
    }

    private async Task EnsureConnectedAsync()
    {
        try
        {
            await _ws.ConnectAsync().ConfigureAwait(false);
        }
        catch
        {
            // UI may reconnect later
        }
    }

    private void OnPacket(object? sender, ChatWsPacket packet)
    {
        // Strict: only brand-new message events (not update / delete / reaction / read).
        if (!IsNewMessageEvent(packet.Type))
        {
            return;
        }

        // Fast-path before deserialization / cache lookups / 5x settings reads when notifications are globally disabled.
        if (!AppSettings.ChatMessageNotifications)
        {
            return;
        }

        if (packet.Data is not { } data || data.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        SnChatMessage? msg;
        try
        {
            msg = data.Deserialize<SnChatMessage>(JsonDefaults.Options);
        }
        catch
        {
            return;
        }

        if (msg is null || msg.Id == Guid.Empty)
        {
            return;
        }

        // Never notify for own messages (sender_id is chat member id — use account ids).
        if (IsOwnMessage(msg, _auth.CurrentAccount?.Id))
        {
            return;
        }

        // Dedupe: same message id → at most one popup for the whole session.
        if (!TryMarkNotified(msg.Id))
        {
            return;
        }

        var roomId = msg.ChatRoomId;
        var isViewingRoom = ActiveRoomId is { } active && active != Guid.Empty
                            && roomId == active && IsWindowForeground();

        ChatNotificationDecision decision;
        try
        {
            decision = Evaluate(msg, roomId, isViewingRoom);
        }
        catch
        {
            // 判定链路异常：宁可不弹，也不能影响 WS 收包。
            return;
        }

        if (!decision.ShouldShow)
        {
            return;
        }

        var senderName = msg.Sender?.Nick
            ?? msg.Sender?.Username
            ?? msg.Sender?.Account?.Nick
            ?? msg.Sender?.Account?.Name
            ?? "新消息";

        var roomName = msg.ChatRoom?.Name;
        var title = string.IsNullOrWhiteSpace(roomName)
            ? senderName
            : $"{senderName} · {roomName}";
        if (!string.IsNullOrEmpty(decision.MatchedKeyword))
        {
            title = $"【关键词】{title}";
        }

        var body = BuildPreview(msg);
        var launch = roomId != Guid.Empty
            ? $"solian://chat/{roomId:D}"
            : "solian://login";

        void RaiseOnce()
        {
            // Single surface only — never system + tray + in-app together.
            if (IsWindowInTray() || !IsWindowForeground())
            {
                if (AppSettings.UseSystemNotifications)
                {
                    _system.Show(title, body, launch);
                }
                else
                {
                    try
                    {
                        _tray.EnsureVisible();
                        _tray.ShowBalloon(title, body);
                    }
                    catch
                    {
                        // ignore
                    }
                }

                return;
            }

            // Window visible but another page/room — one in-app banner only
            // (must not also fire OS toast via ToastService, or it doubles).
            _inAppToast.ShowInAppOnly($"{title}: {body}");
        }

        if (App.DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(RaiseOnce);
        }
        else
        {
            RaiseOnce();
        }
    }

    private static bool IsNewMessageEvent(string? type)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            return false;
        }

        // Explicit create/new only — updates would re-fire the same id without this gate,
        // and also avoid reaction/read noise.
        return type.Equals("messages.new", StringComparison.OrdinalIgnoreCase)
               || type.Equals("message.new", StringComparison.OrdinalIgnoreCase)
               || type.Equals("messages.created", StringComparison.OrdinalIgnoreCase)
               || type.Equals("message.created", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Own-message detection: SnChatMessage.sender_id is the member UUID, not account id.
    /// Prefer nested sender.account_id / sender.account.id (same as chat bubbles).
    /// </summary>
    internal static bool IsOwnMessage(SnChatMessage msg, Guid? currentAccountId)
    {
        if (currentAccountId is null || currentAccountId == Guid.Empty)
        {
            return false;
        }

        var me = currentAccountId.Value;

        if (msg.Sender?.AccountId is Guid aid && aid != Guid.Empty && aid == me)
        {
            return true;
        }

        if (msg.Sender?.Account?.Id is Guid nested && nested != Guid.Empty && nested == me)
        {
            return true;
        }

        // Some payloads put account id on sender_id; keep as last resort.
        if (msg.SenderId != Guid.Empty && msg.SenderId == me)
        {
            return true;
        }

        return false;
    }

    private ChatNotificationDecision Evaluate(SnChatMessage msg, Guid roomId, bool isViewingRoom)
    {
        if (!AppSettings.ChatMessageNotifications)
        {
            return ChatNotificationDecision.Suppress(ChatNotificationSuppressReason.GlobalOff);
        }

        if (isViewingRoom)
        {
            return ChatNotificationDecision.Suppress(ChatNotificationSuppressReason.ViewingRoom);
        }

        var membership = ResolveMembership(msg, roomId);
        var keywords = GetParsedKeywords();
        var quietEnabled = AppSettings.ChatQuietHoursEnabled;
        var quietHours = quietEnabled
            ? new ChatQuietHours(true, AppSettings.ChatQuietHoursStart, AppSettings.ChatQuietHoursEnd)
            : default;

        return ChatNotificationPolicy.Evaluate(new ChatNotificationRequest(
            GlobalEnabled: true,
            IsViewingRoom: false,
            RoomNotify: membership?.Notify,
            IsMentioningMe: IsMentioningMe(msg, membership),
            IsEncrypted: msg.IsEncrypted,
            PlainText: msg.Content,
            Keywords: keywords,
            QuietHours: quietHours,
            LocalTimeOfDay: DateTimeOffset.Now.TimeOfDay));
    }

    private IReadOnlyList<string> GetParsedKeywords()
    {
        var raw = AppSettings.ChatNotificationKeywordsText;
        lock (_sync)
        {
            if (string.Equals(_cachedKeywordsRaw, raw, StringComparison.Ordinal))
            {
                return _cachedKeywords;
            }

            var parsed = ChatNotificationKeywords.Parse(raw);
            _cachedKeywordsRaw = raw;
            _cachedKeywords = parsed;
            return parsed;
        }
    }

    /// <summary>
    /// Store hit wins (never re-resolve over a value the detail page just wrote);
    /// otherwise resolve from payload + caches and remember it. Unknown level → null (treated as All)
    /// plus one background backfill per room (deduplicated &amp; negative-cached).
    /// </summary>
    private ChatRoomMembership? ResolveMembership(SnChatMessage msg, Guid roomId)
    {
        if (roomId == Guid.Empty)
        {
            return null;
        }

        if (_notifyLevels.TryGet(roomId, out var cached))
        {
            return cached;
        }

        var epoch = _notifyLevels.Epoch;

        _cache.TryGetRoom(roomId, out var cachedRoom);

        IReadOnlyList<SnChatMember>? cachedMembers = null;
        if (_cache.TryGetRoomMembers(roomId, out var members, out _))
        {
            cachedMembers = members;
        }

        ChatRoomMembership? resolved;
        try
        {
            resolved = ChatRoomNotifyLevelResolver.Resolve(
                _auth.CurrentAccount?.Id ?? Guid.Empty,
                msg.ChatRoom?.Members,
                cachedRoom?.Members,
                cachedMembers);
        }
        catch
        {
            resolved = null;
        }

        if (resolved is { } value)
        {
            _notifyLevels.TrySetFetchedDefault(roomId, value, epoch);
            return _notifyLevels.TryGet(roomId, out var current) ? current : value;
        }

        _ = BackfillNotifyLevelAsync(roomId, epoch);
        return null;
    }

    /// <summary>
    /// members_mentioned semantics are unverified (member id vs account id), so accept either.
    /// </summary>
    private bool IsMentioningMe(SnChatMessage msg, ChatRoomMembership? membership)
    {
        if (msg.MembersMentioned is not { Count: > 0 } mentioned)
        {
            return false;
        }

        var accountId = _auth.CurrentAccount?.Id ?? Guid.Empty;
        var memberId = membership?.MemberId ?? Guid.Empty;

        foreach (var id in mentioned)
        {
            if (id == Guid.Empty)
            {
                continue;
            }

            if ((memberId != Guid.Empty && id == memberId)
                || (accountId != Guid.Empty && id == accountId))
            {
                return true;
            }
        }

        return false;
    }

    private async Task BackfillNotifyLevelAsync(Guid roomId, long expectedEpoch)
    {
        if (_notifyLevels.Epoch != expectedEpoch)
        {
            return;
        }

        var now = Environment.TickCount64;
        lock (_sync)
        {
            if (_backfillAttemptedAtTick.TryGetValue(roomId, out var lastTick))
            {
                if (lastTick == BackfillInFlightSentinel || now - lastTick < BackfillNegativeCacheMs)
                {
                    return;
                }
            }
            else if (_backfillAttemptedAtTick.Count >= MaxBackfillEntries)
            {
                _backfillAttemptedAtTick.Clear();
            }

            _backfillAttemptedAtTick[roomId] = BackfillInFlightSentinel;
        }

        var succeeded = false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var me = await _api.GetMyChatMembershipAsync(roomId, cts.Token).ConfigureAwait(false);
            if (me is null || _notifyLevels.Epoch != expectedEpoch)
            {
                return;
            }

            _notifyLevels.TrySetFetchedDefault(roomId, new ChatRoomMembership(me.Notify, me.Id), expectedEpoch);
            succeeded = true;
        }
        catch
        {
            // 补齐失败静默忽略：负缓存冷却期内不再重复请求，级别按未知（= 全部）处理。
        }
        finally
        {
            if (_notifyLevels.Epoch == expectedEpoch)
            {
                lock (_sync)
                {
                    if (succeeded)
                    {
                        _backfillAttemptedAtTick.Remove(roomId);
                    }
                    else if (_backfillAttemptedAtTick.TryGetValue(roomId, out var cur) && cur == BackfillInFlightSentinel)
                    {
                        _backfillAttemptedAtTick[roomId] = Environment.TickCount64;
                    }
                }
            }
        }
    }

    private bool TryMarkNotified(Guid messageId)
    {
        lock (_sync)
        {
            if (!_notifiedMessageIds.Add(messageId))
            {
                return false;
            }

            _notifiedOrder.Enqueue(messageId);
            while (_notifiedOrder.Count > MaxTrackedIds)
            {
                var old = _notifiedOrder.Dequeue();
                _notifiedMessageIds.Remove(old);
            }

            return true;
        }
    }

    private static string BuildPreview(SnChatMessage msg)
    {
        if (msg.IsEncrypted)
        {
            return "[加密消息]";
        }

        if (!string.IsNullOrWhiteSpace(msg.Content))
        {
            var c = msg.Content.Trim().Replace('\n', ' ');
            return c.Length <= 120 ? c : c[..120] + "…";
        }

        if (string.Equals(msg.Type, "sticker", StringComparison.OrdinalIgnoreCase))
        {
            return "[贴纸]";
        }

        if (string.Equals(msg.Type, "image", StringComparison.OrdinalIgnoreCase)
            || string.Equals(msg.Type, "media", StringComparison.OrdinalIgnoreCase))
        {
            return "[图片]";
        }

        if (msg.Attachments is { Count: > 0 })
        {
            return "[附件]";
        }

        var t = msg.Type ?? "消息";
        return t is "text" or "" ? "（新消息）" : $"[{t}]";
    }

    private static bool IsWindowInTray()
    {
        try
        {
            if (App.Window is MainWindow { } mw)
            {
                return !mw.AppWindow.IsVisible;
            }
        }
        catch
        {
            // ignore
        }

        return false;
    }

    private static bool IsWindowForeground()
    {
        try
        {
            if (App.Window is MainWindow mw)
            {
                if (!mw.AppWindow.IsVisible
                    || mw.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter
                    {
                        State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized,
                    })
                {
                    return false;
                }

                var hwnd = App.WindowHandle;
                return hwnd != 0 && GetForegroundWindow() == hwnd;
            }
        }
        catch
        {
            // ignore
        }

        return false;
    }
}
