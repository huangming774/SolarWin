using System.Collections.Concurrent;
using System.Text.Json;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using SolarWin.Data;
using SolarWin.Data.Entities;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

public partial class ChatDetailViewModel : ObservableObject
{
    private const int PageSize = 30;
    /// <summary>Design v1.0 Phase 5: hard UI window.</summary>
    private const int MaxUiMessages = 200;
    /// <summary>Design v1.0 Phase 5: drop this many from the newest side when over cap.</summary>
    private const int UiTrimBatch = 30;
    private static readonly TimeSpan SyncInterval = TimeSpan.FromSeconds(10);

    /// <summary>Session cache: <c>:prefix+slug:</c> or <c>prefix+slug</c> → DysonFS file id (capped LRU-ish).</summary>
    private static readonly ConcurrentDictionary<string, string> StickerFileIdCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Hard cap so the static cache cannot grow without bound over long sessions.</summary>
    private const int MaxStickerCacheEntries = 512;

    private readonly ISolarApiClient _api;
    private readonly IAuthService _authService;
    private readonly AuthSessionGate _authSession;
    private readonly IToastService _toast;
    private readonly IVoiceRecorderService _voiceRecorder;
    private readonly IRealtimeCallService _realtimeCall;
    private readonly IIncomingCallService _incomingCalls;
    private readonly IChatWebSocketService _ws;
    private readonly IChatMessageNotifier _messageNotifier;
    private readonly IChatDataCache _cache;
    private readonly IChatLocalStore _localStore;
    private readonly IMlsClientService _mls;
    private readonly DysonFileImageLoader _imageLoader;
    private readonly ChatViewModel _chatList;
    private readonly IChatRoomNotifyLevelStore _notifyLevels;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly object _mediaStopGate = new();
    private readonly HashSet<Guid> _knownMessageIds = [];
    private readonly List<ChatBotCommand> _botCommands = [];

    private CancellationTokenSource? _syncCts;
    private bool _realtimeSyncActive;
    private CancellationTokenSource? _suggestCts;
    private CancellationTokenSource? _loadCts;
    private int _offset;
    private bool _hasMore = true;
    /// <summary>Phase 3: whether older history may still exist (local and/or server).</summary>
    private bool _hasMoreOlder = true;
    /// <summary>Phase 3: keyset cursor at the oldest message currently painted.</summary>
    private MessageKeysetCursor? _oldestLoaded;
    /// <summary>
    /// Phase 5: true when newer messages were trimmed from the UI tail (still in L2).
    /// </summary>
    private bool _hasDetachedNewer;
    internal bool FollowingLatest { get; set; } = true;
    /// <summary>
    /// Phase 5: last painted message after tail trim — L2 rows newer than this were detached.
    /// </summary>
    private MessageKeysetCursor? _detachedAfter;
    private bool _isRehydratingTail;
    private long _lastSyncTimestamp;
    private Guid? _lastSyncMessageId;
    private long _loadMoreOperation;
    private int _markedReadGeneration;
    private int _stickerPackEpoch;
    private bool _wsHooked;
    private JoinCallResponse? _activeCall;
    private bool _callEventsHooked;
    private bool _voiceHooked;
    private int _voiceLimitStopRequested;
    private Task _mediaStopTask = Task.CompletedTask;
    /// <summary>Generation stamp so cancelled / superseded loads never mutate the active room.</summary>
    private int _loadGeneration;
    private bool _roomEncryptionStateKnown;
    private bool _requiresUnavailableMlsState;
    private bool _mlsReady;
    private SnChatRoom? _room;
    private Guid? _roomAccountId;
    private long _roomSessionVersion;
    private CancellationTokenSource? _typingCts;
    private CancellationTokenSource? _presenceCts;
    private readonly Dictionary<Guid, string> _typingNames = [];
    /// <summary>My member id in the current room (from the last /members/me load).</summary>
    private Guid _myMemberId;
    private int _notifyOverrideEpoch;

    // Stored delegates so transient VMs can detach from singleton services (see Unhook).
    private readonly EventHandler _callStateHandler;
    private readonly EventHandler _callParticipantsHandler;
    private readonly EventHandler _callDevicesHandler;
    private readonly EventHandler _callVideoHandler;

    public ChatDetailViewModel(
        ISolarApiClient api,
        IAuthService authService,
        AuthSessionGate authSession,
        IToastService toast,
        IVoiceRecorderService voiceRecorder,
        IRealtimeCallService realtimeCall,
        IIncomingCallService incomingCalls,
        IChatWebSocketService ws,
        IChatMessageNotifier messageNotifier,
        IChatDataCache cache,
        IChatLocalStore localStore,
        IMlsClientService mls,
        DysonFileImageLoader imageLoader,
        ChatViewModel chatList,
        IChatRoomNotifyLevelStore notifyLevels)
    {
        _api = api;
        _authService = authService;
        _authSession = authSession;
        _toast = toast;
        _voiceRecorder = voiceRecorder;
        _realtimeCall = realtimeCall;
        _incomingCalls = incomingCalls;
        _ws = ws;
        _messageNotifier = messageNotifier;
        _cache = cache;
        _localStore = localStore;
        _mls = mls;
        _imageLoader = imageLoader;
        _chatList = chatList;
        _notifyLevels = notifyLevels;
        _callStateHandler = (_, _) => EnqueueUi(SyncCallUiFromService);
        _callParticipantsHandler = (_, _) => EnqueueUi(SyncCallParticipantsFromMedia);
        _callDevicesHandler = (_, _) => EnqueueUi(RefreshDeviceNameLists);
        _callVideoHandler = (_, _) => EnqueueUi(() =>
        {
            RemoteVideoBitmap = _realtimeCall.FocusedRemoteVideo;
            LocalVideoBitmap = _realtimeCall.LocalVideo;
        });
        HookVoiceRecorder();
        HookRealtimeCallEvents();
    }

    private void HookVoiceRecorder()
    {
        if (_voiceHooked)
        {
            return;
        }

        _voiceHooked = true;
        _voiceRecorder.ElapsedChanged += OnVoiceElapsedChanged;
    }

    public RangeObservableCollection<MessageItemViewModel> Messages { get; } = [];

    public ObservableCollection<ChatSuggestionItem> Suggestions { get; } = [];

    /// <summary>All bot commands for this room (panel + slash filter).</summary>
    public ObservableCollection<ChatBotCommandItem> BotCommands { get; } = [];

    public ObservableCollection<ChatMemberItemViewModel> Members { get; } = [];

    public ObservableCollection<ThreadReplyItemViewModel> ThreadReplies { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThreadPanelVisibility))]
    public partial bool IsThreadPanelOpen { get; set; }

    [ObservableProperty]
    public partial string ThreadTitle { get; set; } = "消息线程";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendThreadReply))]
    public partial string ThreadDraft { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ThreadStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendThreadReply))]
    public partial bool IsThreadBusy { get; set; }

    [ObservableProperty]
    public partial string ReadReceiptStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TypingStatusVisibility))]
    public partial string TypingStatusText { get; set; } = string.Empty;

    public Microsoft.UI.Xaml.Visibility TypingStatusVisibility =>
        !string.IsNullOrWhiteSpace(TypingStatusText)
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    private SnChatMessage? _threadRoot;

    public bool CanSendThreadReply =>
        !IsThreadBusy && !string.IsNullOrWhiteSpace(ThreadDraft) && _threadRoot is not null;

    public ObservableCollection<CallParticipantItemViewModel> CallParticipants { get; } = [];

    public Guid RoomId { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RoomInitials))]
    [NotifyPropertyChangedFor(nameof(ComposerPlaceholderText))]
    public partial string RoomTitle { get; set; } = "聊天";

    [ObservableProperty]
    public partial string? RoomAvatarUrl { get; set; }

    public string RoomInitials =>
        string.IsNullOrWhiteSpace(RoomTitle) ? "?" : RoomTitle.Trim()[..1].ToUpperInvariant();

    [ObservableProperty]
    public partial string Draft { get; set; } = string.Empty;

    /// <summary>Message being replied to (right-click / 回复).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReplyTarget))]
    [NotifyPropertyChangedFor(nameof(ReplyTargetVisibility))]
    [NotifyPropertyChangedFor(nameof(ReplyBannerText))]
    public partial MessageItemViewModel? ReplyTarget { get; set; }

    public bool HasReplyTarget => ReplyTarget is not null;

    public Microsoft.UI.Xaml.Visibility ReplyTargetVisibility =>
        HasReplyTarget ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public string ReplyBannerText =>
        ReplyTarget is null
            ? string.Empty
            : $"回复 {ReplyTarget.SenderName}: {TruncatePreview(ReplyTarget.Content)}";

    [ObservableProperty]
    public partial string? PendingImageName { get; set; }

    [ObservableProperty]
    public partial string? PendingImagePath { get; set; }

    [ObservableProperty]
    public partial string? PendingImageFileId { get; set; }

    public string? PendingAttachmentMimeType { get; private set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial bool IsSending { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UploadProgressVisibility))]
    public partial bool IsUploadingImage { get; set; }

    public Microsoft.UI.Xaml.Visibility UploadProgressVisibility =>
        IsUploadingImage ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    [ObservableProperty]
    public partial double UploadProgress { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(ErrorVisibility))]
    public partial string? ErrorMessage { get; set; }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public Microsoft.UI.Xaml.Visibility ErrorVisibility =>
        HasError ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial bool CanSend { get; set; }

    [ObservableProperty]
    public partial bool IsComposerEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool IsDraftEnabled { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PendingImageVisibility))]
    [NotifyPropertyChangedFor(nameof(HasPendingImage))]
    public partial double PendingImagePanelOpacity { get; set; }

    public bool HasPendingImage => PendingImagePanelOpacity > 0.5;

    public Microsoft.UI.Xaml.Visibility PendingImageVisibility =>
        PendingImagePanelOpacity > 0.5
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnlineStatusVisibility))]
    public partial string OnlineStatusText { get; set; } = string.Empty;

    public Microsoft.UI.Xaml.Visibility OnlineStatusVisibility =>
        !string.IsNullOrWhiteSpace(OnlineStatusText)
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MembersSummaryVisibility))]
    public partial string MembersSummaryText { get; set; } = string.Empty;

    public Microsoft.UI.Xaml.Visibility MembersSummaryVisibility =>
        !string.IsNullOrWhiteSpace(MembersSummaryText)
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinnedSummaryVisibility))]
    public partial string PinnedSummaryText { get; set; } = string.Empty;

    public Microsoft.UI.Xaml.Visibility PinnedSummaryVisibility =>
        !string.IsNullOrWhiteSpace(PinnedSummaryText)
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    [ObservableProperty]
    public partial string NotifyModeText { get; set; } = "通知：全部";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordButtonText))]
    [NotifyPropertyChangedFor(nameof(RecordingVisibility))]
    [NotifyPropertyChangedFor(nameof(IsComposerEnabled))]
    public partial bool IsRecording { get; set; }

    [ObservableProperty]
    public partial string RecordingElapsedText { get; set; } = "0:00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SendingVoiceVisibility))]
    public partial bool IsSendingVoice { get; set; }

    public Microsoft.UI.Xaml.Visibility SendingVoiceVisibility =>
        IsSendingVoice ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SuggestionsVisibility))]
    public partial bool HasSuggestions { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BotPanelVisibility))]
    public partial bool IsBotPanelOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StickerPanelVisibility))]
    public partial bool IsStickerPanelOpen { get; set; }

    public Microsoft.UI.Xaml.Visibility StickerPanelVisibility =>
        IsStickerPanelOpen ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public RangeObservableCollection<StickerPackTabItem> StickerPacks { get; } = [];

    public RangeObservableCollection<StickerPickItem> StickerGrid { get; } = [];

    [ObservableProperty]
    public partial int SelectedStickerPackIndex { get; set; } = -1;

    [ObservableProperty]
    public partial string StickerPanelStatus { get; set; } = string.Empty;

    private List<(StickerPack Pack, List<SnSticker> Stickers)> _stickerPackCache = [];

    [ObservableProperty]
    public partial string BotPanelStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SuggestionHintText { get; set; } = "输入 / 命令 · @ 提及 · : 贴纸";

    [ObservableProperty]
    public partial int SelectedSuggestionIndex { get; set; } = -1;

    public string RecordButtonText => IsRecording ? "停止并发送" : "录音";

    public Microsoft.UI.Xaml.Visibility SuggestionsVisibility =>
        HasSuggestions ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility BotPanelVisibility =>
        IsBotPanelOpen ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility RecordingVisibility =>
        IsRecording ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MembersPanelVisibility))]
    public partial bool IsMembersPanelOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CallPanelVisibility))]
    public partial bool IsCallPanelOpen { get; set; }

    partial void OnIsCallPanelOpenChanged(bool value)
    {
        _realtimeCall.SetVideoPreviewVisible(value);
        // This also covers joining an incoming call without clicking the toolbar.
        if (value) _ = RefreshCallDevicesAsync();
    }

    public void SetCallVideoPreviewVisible(bool visible)
        => _realtimeCall.SetVideoPreviewVisible(visible);

    private async Task RefreshCallDevicesAsync()
    {
        try { await _realtimeCall.RefreshDeviceListsAsync().ConfigureAwait(true); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Call] Device enumeration failed: {ex.Message}");
            if (IsCallPanelOpen) _toast.Error("无法获取通话设备列表");
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InCallControlsVisibility))]
    [NotifyPropertyChangedFor(nameof(JoinCallVisibility))]
    [NotifyPropertyChangedFor(nameof(MicToggleLabel))]
    [NotifyPropertyChangedFor(nameof(CameraToggleLabel))]
    public partial string CallStatusText { get; set; } = "未加入通话";

    [ObservableProperty]
    public partial string CallEndpointText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MicToggleLabel))]
    public partial bool IsMicOn { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraToggleLabel))]
    public partial bool IsCameraOn { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScreenShareToggleLabel))]
    public partial bool IsScreenSharing { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SidetoneToggleLabel))]
    public partial bool IsSidetoneOn { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InCallControlsVisibility))]
    [NotifyPropertyChangedFor(nameof(JoinCallVisibility))]
    public partial bool IsInCall { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InCallControlsVisibility))]
    [NotifyPropertyChangedFor(nameof(JoinCallVisibility))]
    public partial bool IsCallConnecting { get; set; }

    [ObservableProperty]
    public partial bool IsCallReconnecting { get; set; }

    [ObservableProperty]
    public partial string ConnectionQualityText { get; set; } = "未知";

    [ObservableProperty]
    public partial Microsoft.UI.Xaml.Media.ImageSource? RemoteVideoBitmap { get; set; }

    [ObservableProperty]
    public partial Microsoft.UI.Xaml.Media.ImageSource? LocalVideoBitmap { get; set; }

    /// <summary>Multi-party video tiles from media service.</summary>
    public System.Collections.ObjectModel.ObservableCollection<CallVideoTile> VideoTiles =>
        _realtimeCall.VideoTiles;

    public System.Collections.ObjectModel.ObservableCollection<string> MicDeviceNames { get; } = [];

    public System.Collections.ObjectModel.ObservableCollection<string> SpeakerDeviceNames { get; } = [];

    public System.Collections.ObjectModel.ObservableCollection<string> CameraDeviceNames { get; } = [];

    [ObservableProperty]
    public partial int SelectedMicDeviceIndex { get; set; } = -1;

    [ObservableProperty]
    public partial int SelectedSpeakerDeviceIndex { get; set; } = -1;

    [ObservableProperty]
    public partial int SelectedCameraDeviceIndex { get; set; } = -1;

    public string MicToggleLabel => IsMicOn ? "静音" : "开麦";

    public string CameraToggleLabel => IsCameraOn ? "关摄像头" : "开摄像头";

    public string ScreenShareToggleLabel => IsScreenSharing ? "停共享" : "共享屏幕";

    public string SidetoneToggleLabel => IsSidetoneOn ? "关耳返" : "耳返";

    public Microsoft.UI.Xaml.Visibility InCallControlsVisibility =>
        IsInCall ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility JoinCallVisibility =>
        IsInCall || IsCallConnecting
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;

    public Microsoft.UI.Xaml.Visibility ReconnectingBannerVisibility =>
        IsCallReconnecting ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    [ObservableProperty]
    public partial string MyRoomNick { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TimeoutMinutesText { get; set; } = "30";

    [ObservableProperty]
    public partial string InviteAccountIdText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string E2eeStatusText { get; set; } = "E2EE: 未知";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EnableMlsCommand))]
    [NotifyCanExecuteChangedFor(nameof(RecoverMlsCommand))]
    public partial bool IsEncryptionBusy { get; set; }

    [ObservableProperty]
    public partial string RedirectMessageIdsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RealtimeModeText { get; set; } = "实时: 轮询";

    public Microsoft.UI.Xaml.Visibility MembersPanelVisibility =>
        IsMembersPanelOpen ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility CallPanelVisibility =>
        IsCallPanelOpen ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility ThreadPanelVisibility =>
        IsThreadPanelOpen ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public event EventHandler? ScrollToBottomRequested;
    public event EventHandler? IncomingMessageScrollRequested;
    public event EventHandler? OlderMessagesInserting;
    public event EventHandler? OlderMessagesLoaded;
    public event EventHandler<MessageAttachmentViewModel>? OpenImageRequested;

    /// <summary>
    /// Fired after <see cref="LoadAroundMessageAsync"/> has painted a window around a target
    /// message. The handler (typically the chat detail page) scrolls the bubble into view
    /// and briefly toggles <see cref="MessageItemViewModel.IsHighlighted"/>.
    /// </summary>
    public event EventHandler<Guid>? JumpToMessageRequested;

    /// <summary>Phase 5: UI dropped newer bubbles; scroll-to-bottom should rehydrate from L2.</summary>
    public bool HasDetachedNewer => _hasDetachedNewer;

    public void Initialize(Guid roomId, string? title)
    {
        if (IsRecording)
        {
            _ = _voiceRecorder.CancelAsync();
            IsRecording = false;
        }

        // Revisited via back-nav after Unhook → re-attach.
        HookVoiceRecorder();
        HookRealtimeCallEvents();

        // Abort any in-flight load for the previous room before swapping identity.
        var switchingRoom = RoomId != roomId || _roomSessionVersion != _authSession.Version
            || _roomAccountId != _authService.CurrentAccount?.Id;
        CancelMessageLoad();
        if (switchingRoom)
        {
            StopPresencePolling();
            _queuedSends = 0;
            Interlocked.Increment(ref _uploadEpoch);
            IsSending = false;
            IsUploadingImage = false;
        }
        _room = null;
        _roomEncryptionStateKnown = false;
        _requiresUnavailableMlsState = false;
        _roomAccountId = _authService.CurrentAccount?.Id;
        _roomSessionVersion = _authSession.Version;
        RoomId = roomId;
        _myMemberId = Guid.Empty;
        Interlocked.Increment(ref _notifyOverrideEpoch);
        _messageNotifier.ActiveRoomId = roomId != Guid.Empty ? roomId : null;
        _messageNotifier.Start();
        RoomTitle = string.IsNullOrWhiteSpace(title) ? "聊天" : title!;
        RoomAvatarUrl = null;
        Messages.Clear();
        _knownMessageIds.Clear();
        Suggestions.Clear();
        HasSuggestions = false;
        SelectedSuggestionIndex = -1;
        BotCommands.Clear();
        IsBotPanelOpen = false;
        BotPanelStatusText = string.Empty;
        Members.Clear();
        CallParticipants.Clear();
        IsMembersPanelOpen = false;
        IsCallPanelOpen = false;
        IsThreadPanelOpen = false;
        IsThreadBusy = false;
        _threadRoot = null;
        ThreadReplies.Clear();
        ThreadDraft = string.Empty;
        ThreadStatusText = string.Empty;
        ReadReceiptStatusText = string.Empty;
        TypingStatusText = string.Empty;
        _typingNames.Clear();
        _activeCall = null;
        _ = HangUpInternalAsync(showToast: false);
        CallStatusText = "未加入通话";
        CallEndpointText = string.Empty;
        IsInCall = false;
        IsCallConnecting = false;
        IsMicOn = true;
        IsCameraOn = false;
        RemoteVideoBitmap = null;
        LocalVideoBitmap = null;
        _botCommands.Clear();
        _offset = 0;
        _hasMore = true;
        _hasMoreOlder = true;
        _oldestLoaded = null;
        FollowingLatest = true;
        _hasDetachedNewer = false;
        _detachedAfter = null;
        _isRehydratingTail = false;
        _lastSyncTimestamp = 0;
        _lastSyncMessageId = null;
        Draft = string.Empty;
        ReplyTarget = null;
        ClearPendingImage();
        ResetComposerExtendedState();
        ErrorMessage = null;
        _voiceLimitStopRequested = 0;
        IsLoadingMore = false;
        RecordingElapsedText = "0:00";
        lock (_mlsPrepareGate)
        {
            _mlsPrepareTask = null;
            _mlsPrepareKey = default;
        }
        OnlineStatusText = string.Empty;
        PinnedSummaryText = string.Empty;
        MembersSummaryText = _cache.TryGetRoomMembers(roomId, out var cachedMembers, out _) && cachedMembers.Count > 0
            ? $"成员 {cachedMembers.Count}"
            : string.Empty;
        if (_notifyLevels.TryGet(roomId, out var cachedMembership))
        {
            _myMemberId = cachedMembership.MemberId;
            NotifyModeText = cachedMembership.Notify switch
            {
                ChatMemberNotify.Mentions => "通知：仅提及",
                ChatMemberNotify.None => "通知：关闭",
                _ => "通知：全部",
            };
        }

        if (roomId != Guid.Empty && _cache.TryGetRoom(roomId, out var cachedRoom) && cachedRoom is not null)
        {
            if (string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(cachedRoom.Name))
            {
                RoomTitle = cachedRoom.Name!;
            }

            ApplyRoomEncryptionState(cachedRoom, schedulePrepare: false);
        }
        else
        {
            E2eeStatusText = "加密状态：正在确认（确认前已禁用发送）";
            UpdateCanSend();
        }

        // Clear unread badge immediately when opening room
        AttachOutgoingState();
        _ = _chatList.MarkRoomReadLocalAsync(roomId);
        if (switchingRoom && _realtimeSyncActive && roomId != Guid.Empty)
        {
            EnsurePresencePolling();
        }
    }

    public void Initialize(SnChatRoom room)
    {
        ArgumentNullException.ThrowIfNull(room);
        Initialize(room.Id, room.Name);
        ApplyRoomEncryptionState(room, schedulePrepare: false);
    }

    private void CancelMessageLoad()
    {
        _loadGeneration++;
        _sendSyncScheduled = false;
        _unconfirmedSends.Clear();
        Interlocked.Increment(ref _loadMoreOperation);
        try
        {
            _suggestCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        IsLoadingMore = false;
        if (_loadCts is null)
        {
            return;
        }

        try
        {
            _loadCts.Cancel();
        }
        catch
        {
            // ignore
        }

        _loadCts.Dispose();
        _loadCts = null;
    }

    private bool IsStaleLoad(int generation, Guid roomId, CancellationToken cancellationToken = default)
        => cancellationToken.IsCancellationRequested
           || generation != _loadGeneration
           || roomId != RoomId
           || _roomAccountId != _authService.CurrentAccount?.Id
           || _roomSessionVersion != _authSession.Version
           || _authSession.IsTransitioning;

    partial void OnDraftChanged(string value)
    {
        UpdateCanSend();
        _ = RefreshSuggestionsAsync(value);
        ScheduleTypingIndicator(value);
    }

    private long _typingSentAt;
    private int _typingTrailing;
    private int _uploadEpoch;
    private const long TypingSendIntervalMs = 2000;

    private bool TryReserveTypingSend(long now)
    {
        while (true)
        {
            var last = Interlocked.Read(ref _typingSentAt);
            if (now - last < TypingSendIntervalMs)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _typingSentAt, now, last) == last)
            {
                return true;
            }
        }
    }

    private void ScheduleTypingIndicator(string value)
    {
        var roomId = RoomId;
        var generation = _loadGeneration;
        if (roomId == Guid.Empty || _ws.State != ChatWsConnectionState.Connected)
        {
            return;
        }

        if (TryReserveTypingSend(Environment.TickCount64))
        {
            _ = SendTypingIndicatorAsync(value, roomId, generation);
            return;
        }

        if (Interlocked.Exchange(ref _typingTrailing, 1) != 0)
        {
            return;
        }

        _ = SendTrailingTypingAsync(generation, roomId);
    }

    private async Task SendTrailingTypingAsync(int generation, Guid roomId)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(TypingSendIntervalMs)).ConfigureAwait(false);
            if (IsStaleLoad(generation, roomId, CancellationToken.None) || string.IsNullOrWhiteSpace(Draft))
            {
                return;
            }

            if (!TryReserveTypingSend(Environment.TickCount64))
            {
                return;
            }

            await SendTypingIndicatorAsync(Draft, roomId, generation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // room changed
        }
        finally
        {
            Interlocked.Exchange(ref _typingTrailing, 0);
        }
    }

    private async Task SendTypingIndicatorAsync(string value, Guid roomId, int generation)
    {
        if (roomId == Guid.Empty
            || IsStaleLoad(generation, roomId, CancellationToken.None)
            || _ws.State != ChatWsConnectionState.Connected)
        {
            return;
        }

        try
        {
            await _ws.TrySendPacketAsync(
                "messages.typing",
                new
                {
                    chat_room_id = roomId,
                    ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    type = string.IsNullOrWhiteSpace(value) ? "typing" : "typing",
                },
                "DysonNetwork.Messager").ConfigureAwait(false);
        }
        catch
        {
            // Typing is transient and must never affect message composition.
        }
    }

    private void ApplyTypingPacket(System.Text.Json.JsonElement data)
    {
        if (!data.TryGetProperty("room_id", out var room)
            && !data.TryGetProperty("chat_room_id", out room))
        {
            return;
        }

        if (!Guid.TryParse(room.GetString(), out var roomId) || roomId != RoomId)
        {
            return;
        }

        var senderId = Guid.Empty;
        if (data.TryGetProperty("sender_id", out var sender) && sender.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            Guid.TryParse(sender.GetString(), out senderId);
        }

        var name = data.TryGetProperty("sender", out var senderObject)
            && senderObject.ValueKind == System.Text.Json.JsonValueKind.Object
            && senderObject.TryGetProperty("nick", out var nick)
            ? nick.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(name) && senderId != Guid.Empty)
        {
            name = Members.FirstOrDefault(x => x.AccountId == senderId)?.DisplayName;
        }

        name ??= "有人";
        if (senderId != Guid.Empty)
        {
            _typingNames[senderId] = name;
        }
        else
        {
            _typingNames[Guid.NewGuid()] = name;
        }

        var names = _typingNames.Values.Distinct(StringComparer.Ordinal).ToList();
        TypingStatusText = names.Count switch
        {
            0 => string.Empty,
            1 => $"{names[0]} 正在输入…",
            _ => $"{names[0]} 等 {names.Count} 人正在输入…",
        };

        _typingCts?.Cancel();
        _typingCts?.Dispose();
        _typingCts = new CancellationTokenSource();
        var token = _typingCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
                await RunOnUiAsync(() =>
                {
                    _typingNames.Clear();
                    TypingStatusText = string.Empty;
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        });
    }


    partial void OnPendingImageFileIdChanged(string? value) => UpdateCanSend();

    partial void OnIsSendingVoiceChanged(bool value) => UpdateCanSend();

    private void UpdateCanSend()
    {
        var sendAllowed = _roomEncryptionStateKnown && (!_requiresUnavailableMlsState || _mlsReady);
        IsDraftEnabled = sendAllowed && !IsUploadingImage && !IsRecording && !IsSendingVoice;
        IsComposerEnabled = IsDraftEnabled;
        CanSend = IsComposerEnabled
            && (!string.IsNullOrWhiteSpace(Draft)
                || PendingAttachments.Count > 0
                || !string.IsNullOrWhiteSpace(PendingImageFileId)
                || PendingEmbeds.Count > 0);
        PendingImagePanelOpacity = PendingAttachments.Count == 0
            && string.IsNullOrWhiteSpace(PendingImageFileId)
            && string.IsNullOrWhiteSpace(PendingImageName)
            ? 0.0
            : 1.0;
    }

    private readonly object _mlsPrepareGate = new();
    private Task? _mlsPrepareTask;
    private (int Generation, Guid RoomId, string? GroupId, ChatRoomEncryptionMode Mode) _mlsPrepareKey;

    private void ApplyRoomEncryptionState(SnChatRoom room, bool schedulePrepare = true)
    {
        if (room.EncryptionMode != ChatRoomEncryptionMode.None)
            _suggestCts?.Cancel();
        _room = room;
        RoomAvatarUrl = CloudFileUrlHelper.ResolveRoomAvatar(room, _roomAccountId) ?? RoomAvatarUrl;
        if (string.IsNullOrEmpty(MembersSummaryText) && room.Members is { Count: > 0 })
        {
            MembersSummaryText = $"成员 {room.Members.Count}";
        }

        _roomEncryptionStateKnown = true;
        _requiresUnavailableMlsState = MlsRoomSendPolicy.RequiresLocalMlsState(room);
        var locallyReady = !_requiresUnavailableMlsState || _mls.IsRoomReadyLocally(room);
        _mlsReady = locallyReady;
        if (_requiresUnavailableMlsState && !locallyReady && IsRecording)
        {
            _ = _voiceRecorder.CancelAsync();
            IsRecording = false;
            RecordingElapsedText = "0:00";
        }
        E2eeStatusText = !_requiresUnavailableMlsState
            ? "E2EE: 未启用"
            : locallyReady
                ? $"MLS E2EE: 已就绪 · {room.MlsGroupId}"
                : "MLS: 正在加载本机加密群组状态…";
        OnPropertyChanged(nameof(LocationFeatureVisibility));
        UpdatePeerStatusBanner(directStatus: null);
        UpdateCanSend();
        EnableMlsCommand.NotifyCanExecuteChanged();
        RecoverMlsCommand.NotifyCanExecuteChanged();
        if (_requiresUnavailableMlsState && schedulePrepare)
        {
            _ = EnsureMlsPreparedForGenerationAsync(room);
        }
    }

    private Task EnsureMlsPreparedForGenerationAsync(SnChatRoom room)
    {
        var key = (_loadGeneration, room.Id, room.MlsGroupId, room.EncryptionMode);
        lock (_mlsPrepareGate)
        {
            if (_mlsPrepareTask is { IsCompleted: false } inFlight && _mlsPrepareKey == key)
            {
                return inFlight;
            }

            if (_mlsPrepareTask is { IsCompletedSuccessfully: true } done && _mlsPrepareKey == key && _mlsReady)
            {
                return done;
            }

            _mlsPrepareKey = key;
            var task = PrepareMlsRoomAsync(room);
            _mlsPrepareTask = task;
            return task;
        }
    }

    private bool RejectPlaintextSendWhenEncrypted(bool mlsSupported = false)
    {
        if (_roomEncryptionStateKnown && !_requiresUnavailableMlsState)
        {
            return false;
        }

        if (_roomEncryptionStateKnown && _requiresUnavailableMlsState && _mlsReady && mlsSupported)
        {
            return false;
        }

        var message = _requiresUnavailableMlsState && _mlsReady
            ? "此操作尚未定义 MLS 密文载荷，已拒绝执行以防明文降级。"
            : _requiresUnavailableMlsState
                ? "此房间已启用 MLS，但本机群组状态尚未就绪，已拒绝发送以防明文降级。"
            : "尚未确认房间加密状态，暂不能发送。";
        ErrorMessage = message;
        _toast.Error(message);
        return true;
    }

    private async Task PrepareMlsRoomAsync(SnChatRoom room)
    {
        var generation = _loadGeneration;
        var cancellationToken = _loadCts?.Token ?? CancellationToken.None;
        var writer = _cache.CaptureWriter();
        try
        {
            await _mls.EnsureRoomAsync(room, cancellationToken: cancellationToken).ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                if (IsStaleLoad(generation, room.Id, cancellationToken)) return;
                _mlsReady = true;
                _requiresUnavailableMlsState = true;
                E2eeStatusText = $"MLS E2EE: 已就绪 · {room.MlsGroupId}";
                UpdateCanSend();
            }).ConfigureAwait(false);
            await RefreshEncryptedBubblesAsync(room.Id, generation, writer, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The room load or authentication session was canceled.
        }
        catch (Exception ex) when (ex is MlsClientException or MlsNativeException or SolarApiException)
        {
            await RunOnUiAsync(() =>
            {
                if (IsStaleLoad(generation, room.Id, cancellationToken)) return;
                _mlsReady = false;
                E2eeStatusText = $"MLS E2EE: 不可用 · {ex.Message}";
                UpdateCanSend();
            }).ConfigureAwait(false);
        }
    }

    private async Task RefreshEncryptedBubblesAsync(
        Guid roomId, int generation, IChatAccountWriter? writer, CancellationToken cancellationToken)
    {
        List<SnChatMessage> snapshot = [];
        await RunOnUiAsync(() =>
        {
            if (!IsStaleLoad(generation, roomId, cancellationToken))
            {
                snapshot = Messages.Select(item => item.Message).Where(message => message.GetEncryptionMeta() is not null)
                    .Select(message => message.ShallowCopy()).ToList();
            }
        }).ConfigureAwait(false);
        if (snapshot.Count == 0 || IsStaleLoad(generation, roomId, cancellationToken)) return;

        await DecryptMessagesAsync(snapshot, cancellationToken).ConfigureAwait(false);
        if (IsStaleLoad(generation, roomId, cancellationToken)) return;

        var prepared = await MessagePrepPipeline
            .PrepareBatchAsync(snapshot, WorkPriority.High, cancellationToken)
            .ConfigureAwait(false);
        var persistedBatch = new List<SnChatMessage>(snapshot.Count);
        await RunOnUiWorkAsync(async () =>
        {
            for (var i = 0; i < snapshot.Count; i++)
            {
                var message = snapshot[i];
                if (IsStaleLoad(generation, roomId, cancellationToken)) return;
                var index = FindMessageIndex(item => message.Id != Guid.Empty && item.Message.Id == message.Id);
                if (index < 0 || string.IsNullOrEmpty(message.Content)) continue;
                var merged = await UpdateMessageAtAsync(
                    index,
                    message,
                    ChatMessageSource.Ws,
                    precomputed: prepared[i],
                    precomputedFor: message,
                    cancellationToken: cancellationToken).ConfigureAwait(true);
                if (writer is not null && !IsStaleLoad(generation, roomId, cancellationToken))
                {
                    persistedBatch.Add(merged);
                }
            }
        }).ConfigureAwait(false);

        if (persistedBatch.Count > 0 && writer is not null && !IsStaleLoad(generation, roomId, cancellationToken))
        {
            await _cache.UpsertHistoryPageAsync(roomId, persistedBatch).ConfigureAwait(false);
        }
    }

    private void OnVoiceElapsedChanged(object? sender, TimeSpan elapsed)
    {
        var reachedLimit = elapsed >= _voiceRecorder.MaxDuration;
        var text = $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";

        void Update()
        {
            RecordingElapsedText = text;
            if (reachedLimit
                && IsRecording
                && Interlocked.Exchange(ref _voiceLimitStopRequested, 1) == 0
                && ToggleVoiceRecordCommand.CanExecute(null))
            {
                _ = ToggleVoiceRecordCommand.ExecuteAsync(null);
            }
        }

        if (App.DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(Update);
            return;
        }

        Update();
    }

    /// <summary>
    /// Open the room with a window of messages centred on <paramref name="messageId"/>, then
    /// fire <see cref="JumpToMessageRequested"/> so the page can scroll + highlight.
    /// Used by the global full-text search results and the reply-quote tap handler.
    /// </summary>
    public async Task LoadAroundMessageAsync(Guid messageId, CancellationToken ct = default)
    {
        try
        {
            await LoadAroundMessageCoreAsync(messageId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Page navigation intentionally fire-and-forgets this operation.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ChatDetail] centered message load failed: {ex.Message}");
        }
    }

    private async Task LoadAroundMessageCoreAsync(Guid messageId, CancellationToken ct)
    {
        if (RoomId == Guid.Empty || messageId == Guid.Empty)
        {
            return;
        }

        // New generation invalidates any in-flight paint from a previous Initial / LoadAround.
        CancelMessageLoad();
        // A centered navigation supersedes any in-flight older-page request. Reset this
        // independently of the old request's generation so its spinner cannot survive the jump.
        IsLoadingMore = false;
        _loadCts = ct.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : new CancellationTokenSource();
        var localCt = _loadCts.Token;
        var generation = _loadGeneration;
        var roomId = RoomId;
        var currentAccountId = _authService.CurrentAccount?.Id;

        SnChatMessage? target;
        try
        {
            IsBusy = true;
            ErrorMessage = null;
            target = await _localStore
                .FindMessageAsync(roomId, messageId, localCt)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ChatDetail] LoadAround local lookup failed: {ex.Message}");
            target = null;
        }

        // Fall back to the server if the message is not in the local SQLite cache. Covers
        // older messages that were never loaded into the per-account DB (no sync yet,
        // evicted, or belong to a different bound account).
        if (target is null)
        {
            try
            {
                var fetched = await _api
                    .GetMessageAsync(roomId, messageId, localCt)
                    .ConfigureAwait(false);
                if (fetched is not null)
                {
                    try
                    {
                        await _cache.UpsertRoomMessageAsync(roomId, fetched, ChatMessageSource.Api);
                    }
                    catch
                    {
                        // dual-write must never break the jump path
                    }

                    target = fetched;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Debug.WriteLine($"[ChatDetail] LoadAround server fallback failed: {ex.Message}");
            }
        }

        if (IsStaleLoad(generation, roomId, localCt))
        {
            // A newer jump/room load owns the VM now. Never supersede it with a fallback
            // newest-page load from this obsolete request.
            return;
        }

        if (target is null)
        {
            // Give up on the jump: open at newest so the room is still usable, surface a hint.
            await LoadNewestAfterJumpFailureAsync(
                generation, roomId, localCt, "目标消息不在本地缓存中，已打开到最新一页。").ConfigureAwait(false);
            return;
        }

        if (IsStaleLoad(generation, roomId, localCt))
        {
            return;
        }

        // Centered navigation bypasses LoadInitialAsync. Start shared room work only after
        // this request has a valid target and is still authoritative.
        StartRoomSession(generation, roomId, localCt);

        const int halfWindow = 30;
        var targetCursor = new MessageKeysetCursor(target.RoomSequence, target.Id);
        Task<IReadOnlyList<SnChatMessage>> olderTask;
        Task<IReadOnlyList<SnChatMessage>> newerTask;
        try
        {
            olderTask = _localStore.GetOlderMessagesAsync(roomId, targetCursor, halfWindow, localCt);
            newerTask = _localStore.GetNewerMessagesAsync(roomId, targetCursor, halfWindow, localCt);
            await Task.WhenAll(olderTask, newerTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (IsStaleLoad(generation, roomId, localCt))
            {
                return;
            }

            System.Diagnostics.Debug.WriteLine($"[ChatDetail] LoadAround context window failed: {ex.Message}");
            await LoadNewestAfterJumpFailureAsync(
                generation, roomId, localCt, "加载目标消息上下文失败，已打开到最新一页。").ConfigureAwait(false);
            return;
        }

        if (IsStaleLoad(generation, roomId, localCt))
        {
            return;
        }

        // The local-store contract returns ascending pages, but normalize here as a boundary
        // defense so older[0] is always the oldest painted message.
        var older = NormalizeOrder(olderTask.Result.ToList());
        var newer = NormalizeOrder(newerTask.Result.ToList());
        var page = new List<SnChatMessage>(older.Count + 1 + newer.Count);
        page.AddRange(older);
        page.Add(target);
        page.AddRange(newer);

        var prepared = await BoundedPriorityWorkQueue.Shared
            .RunAsync(WorkPriority.High, () => MessagePrepPipeline.PrepareBatch(page), localCt)
            .ConfigureAwait(false);
        var localHitFullPage = older.Count >= halfWindow;

        await RunOnUiAsync(() =>
        {
            if (IsStaleLoad(generation, roomId, localCt))
            {
                return;
            }

            var items = BuildMessageItems(page, prepared, currentAccountId);
            Messages.ReplaceAll(items);
            _knownMessageIds.Clear();
            foreach (var entry in items)
            {
                if (entry.Message.Id != Guid.Empty)
                {
                    _knownMessageIds.Add(entry.Message.Id);
                }
            }

            _offset = page.Count;
            _hasMoreOlder = localHitFullPage;
            _hasMore = _hasMoreOlder;
            _oldestLoaded = older.Count > 0
                ? new MessageKeysetCursor(older[0].RoomSequence, older[0].Id)
                : targetCursor;
            // A centered load fetches only halfWindow newer rows. Keep a tail cursor when that
            // page is full so scrolling back to the bottom can rehydrate the remaining tail.
            _hasDetachedNewer = newer.Count >= halfWindow;
            _detachedAfter = _hasDetachedNewer
                ? new MessageKeysetCursor(page[^1].RoomSequence, page[^1].Id)
                : null;
            JumpToMessageHintText = null;
            IsBusy = false;
        }).ConfigureAwait(false);

        _ = LoadMediaAsync(localCt, generation, roomId);

        await RunOnUiAsync(() =>
        {
            if (!IsStaleLoad(generation, roomId, localCt))
            {
                JumpToMessageRequested?.Invoke(this, messageId);
            }
        }).ConfigureAwait(false);
    }

    private async Task LoadNewestAfterJumpFailureAsync(
        int generation, Guid roomId, CancellationToken cancellationToken, string hint)
    {
        Task? fallback = null;
        var fallbackGeneration = generation;
        await RunOnUiAsync(() =>
        {
            if (!IsStaleLoad(generation, roomId, cancellationToken))
            {
                fallback = LoadInitialAsync();
                fallbackGeneration = _loadGeneration;
            }
        }).ConfigureAwait(false);

        if (fallback is null) return;
        await fallback.ConfigureAwait(false);
        await RunOnUiAsync(() =>
        {
            if (fallbackGeneration == _loadGeneration && roomId == RoomId)
            {
                JumpToMessageHintText = hint;
            }
        }).ConfigureAwait(false);
    }

    /// <summary>Public alias used by the page-level reply-quote tap handler.</summary>
    public Task JumpToMessageAsync(Guid messageId)
        => LoadAroundMessageAsync(messageId);

    [ObservableProperty]
    public partial string? JumpToMessageHintText { get; set; }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadInitialAsync()
    {
        if (RoomId == Guid.Empty)
        {
            return;
        }

        CancelMessageLoad();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;
        var generation = _loadGeneration;
        var roomId = RoomId;
        var currentAccountId = _authService.CurrentAccount?.Id;

        try
        {
            IsBusy = true;
            ErrorMessage = null;
            Messages.Clear();
            _knownMessageIds.Clear();
            _offset = 0;
            _hasMore = true;
            _hasMoreOlder = true;
            _oldestLoaded = null;
            _hasDetachedNewer = false;
            _detachedAfter = null;
            RestoreOutgoingMessages();

            // Phase 4: L1 → SQLite newest page → instant paint first (even for MLS rooms,
            // since cached/persisted bubbles already store decrypted plaintext!).
            var paintedLocal = await TryPaintMessagesFromCacheAsync(roomId, generation, ct, currentAccountId)
                .ConfigureAwait(false);
            if (!paintedLocal)
            {
                paintedLocal = await TryPaintMessagesFromSqliteAsync(roomId, generation, ct, currentAccountId)
                    .ConfigureAwait(false);
            }

            if (paintedLocal)
            {
                await RunOnUiAsync(() =>
                {
                    if (!IsStaleLoad(generation, roomId, ct))
                    {
                        // 秒开：本地有内容时先结束 busy，REST 在后台校准。
                        IsBusy = false;
                        ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
                    }
                }).ConfigureAwait(false);
            }

            // Kick off WebSocket hook, parallel room metadata (5 endpoints in 1 RTT), and MLS
            // verification right away instead of serializing behind GetMessagesAsync.
            StartRoomSession(generation, roomId, ct);
            var mlsReadyTask = _room?.EncryptionMode == ChatRoomEncryptionMode.Mls
                ? EnsureMlsPreparedForGenerationAsync(_room)
                : Task.CompletedTask;

            try
            {
                // Soft-refresh: always try network when possible (offset=0 first page).
                var batch = await _api
                    .GetMessagesAsync(roomId.ToString(), offset: 0, take: PageSize, ct)
                    .ConfigureAwait(false);

                if (IsStaleLoad(generation, roomId, ct))
                {
                    return;
                }

                await mlsReadyTask.ConfigureAwait(false);
                if (IsStaleLoad(generation, roomId, ct))
                {
                    return;
                }

                var ordered = NormalizeOrder(batch.Select(ChatMessageMapper.NormalizeRetraction).ToList());
                await DecryptMessagesAsync(ordered, ct).ConfigureAwait(false);

                if (IsStaleLoad(generation, roomId, ct))
                {
                    return;
                }

                // Queue the page before touching the UI. A full write queue waits here,
                // on the load task, instead of inside the dispatcher callback.
                await _cache.UpsertHistoryPageAsync(roomId, ordered).ConfigureAwait(false);
                if (IsStaleLoad(generation, roomId, ct))
                {
                    return;
                }

                var prepared = await BoundedPriorityWorkQueue.Shared
                    .RunAsync(WorkPriority.High, () => MessagePrepPipeline.PrepareBatch(ordered), ct)
                    .ConfigureAwait(false);
                if (IsStaleLoad(generation, roomId, ct))
                {
                    return;
                }

                await RunOnUiWorkAsync(async () =>
                {
                    if (IsStaleLoad(generation, roomId, ct))
                    {
                        return;
                    }

                    var hasLocalMessages = _knownMessageIds.Count > 0;
                    var appended = false;
                    if (hasLocalMessages)
                    {
                        // Merge the page with existing local messages (reusing background-prepared payloads).
                        appended = await CalibrateFirstPageFromServerAsync(ordered, prepared, batch.Count, roomId, generation, ct);
                    }
                    else
                    {
                        var items = BuildMessageItems(ordered, prepared, currentAccountId);
                        ApplyMessagePage(items, batch.Count, hasMore: batch.Count >= PageSize, replace: true);
                    }

                    if (IsStaleLoad(generation, roomId, ct))
                    {
                        return;
                    }

                    // L1 snapshot only (no SQLite full flush).
                    PersistMessagesToCache();
                    if (!hasLocalMessages)
                        ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
                    else if (appended)
                        IncomingMessageScrollRequested?.Invoke(this, EventArgs.Empty);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SolarApiException ex)
            {
                if (!paintedLocal && !IsStaleLoad(generation, roomId, ct))
                {
                    await RunOnUiAsync(() =>
                    {
                        if (!IsStaleLoad(generation, roomId, ct))
                        {
                            ErrorMessage = ex.ApiMessage ?? ex.Message;
                        }
                    }).ConfigureAwait(false);
                }
                // else keep local messages on screen (弱网/断网秒开)
            }

            if (IsStaleLoad(generation, roomId, ct))
            {
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // superseded / left page
        }
        catch (SolarApiException ex)
        {
            if (!IsStaleLoad(generation, roomId, ct))
            {
                await RunOnUiAsync(() =>
                {
                    if (!IsStaleLoad(generation, roomId, ct))
                    {
                        ErrorMessage = ex.Message;
                    }
                }).ConfigureAwait(false);
            }
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                // Bound properties must be set on the UI thread (WinUI COM affinity).
                await RunOnUiAsync(() =>
                {
                    if (generation == _loadGeneration)
                    {
                        RestoreOutgoingMessages();
                        IsBusy = false;
                    }
                }).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Phase 4: L1 miss → paint newest <see cref="PageSize"/> from SQLite (async; UI apply on dispatcher).
    /// </summary>
    private async Task<bool> TryPaintMessagesFromSqliteAsync(
        Guid roomId,
        int generation,
        CancellationToken cancellationToken,
        Guid? currentAccountId)
    {
        IReadOnlyList<SnChatMessage> newest;
        try
        {
            newest = await _localStore
                .GetNewestMessagesAsync(roomId, PageSize, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ChatDetail] SQLite first paint: {ex.Message}");
            return false;
        }

        if (newest.Count == 0 || IsStaleLoad(generation, roomId, cancellationToken))
        {
            return false;
        }

        var ordered = NormalizeOrder(newest as List<SnChatMessage> ?? newest.ToList());
        if (IsStaleLoad(generation, roomId, cancellationToken))
        {
            return false;
        }

        var prepared = await BoundedPriorityWorkQueue.Shared
            .RunAsync(WorkPriority.High, () => MessagePrepPipeline.PrepareBatch(ordered), cancellationToken)
            .ConfigureAwait(false);
        if (IsStaleLoad(generation, roomId, cancellationToken))
        {
            return false;
        }

        var painted = false;
        await RunOnUiAsync(() =>
        {
            if (IsStaleLoad(generation, roomId, cancellationToken))
            {
                return;
            }

            // If L1 was filled by a race, keep L1 paint.
            if (_knownMessageIds.Count > 0)
            {
                painted = true;
                return;
            }

            var items = BuildMessageItems(ordered, prepared, currentAccountId);
            ApplyMessagePage(
                items,
                paintedCount: ordered.Count,
                hasMore: ordered.Count >= PageSize,
                replace: true);

            // Warm L1 so subsequent navigations hit memory without re-reading disk.
            try
            {
                _cache.SetRoomMessages(
                    roomId,
                    ordered,
                    _lastSyncTimestamp,
                    _lastSyncMessageId,
                    hasMore: ordered.Count >= PageSize,
                    offset: ordered.Count);
            }
            catch
            {
                // ignore
            }

            painted = true;
        }).ConfigureAwait(false);

        return painted;
    }

    /// <summary>
    /// Merges the server's first page with local messages on the UI thread.
    /// A paginated response can omit messages, so only explicit retractions remove their content.
    /// </summary>
    private async Task<bool> CalibrateFirstPageFromServerAsync(
        IReadOnlyList<SnChatMessage> ordered,
        PreparedMessageText[] prepared,
        int batchCount,
        Guid roomId,
        int generation,
        CancellationToken cancellationToken)
    {
        // Adopt this page in the UI. The caller submits the page as one cache operation.
        var appended = false;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (IsStaleLoad(generation, roomId, cancellationToken)) return false;
            appended |= await AddMessageInternalAsync(
                ordered[i],
                persist: false,
                source: ChatMessageSource.Api,
                precomputed: i < prepared.Length ? prepared[i] : null);
        }

        if (IsStaleLoad(generation, roomId, cancellationToken)) return false;
        _offset = Math.Max(_offset, batchCount);
        // Always allow LoadMore to probe older local / API; short server page ≠ no history.
        _hasMoreOlder = true;
        _hasMore = true;
        UpdateSyncCursorFromMessages();
        RefreshOldestLoadedCursor();
        return appended;
    }

    private async Task EstablishRealtimeAsync(Guid roomId, int generation, CancellationToken cancellationToken)
    {
        try
        {
            await _api.MarkDeviceJoinedRoomAsync(roomId, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // optional presence
        }

        if (IsStaleLoad(generation, roomId, cancellationToken))
        {
            return;
        }

        try
        {
            await _ws.ConnectAsync(cancellationToken).ConfigureAwait(false);
            var mode = _ws.State == ChatWsConnectionState.Connected ? "实时: WebSocket" : "实时: 轮询";
            await RunOnUiAsync(() =>
            {
                if (!IsStaleLoad(generation, roomId, cancellationToken))
                {
                    RealtimeModeText = mode;
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // ignore
        }
        catch
        {
            await RunOnUiAsync(() =>
            {
                if (!IsStaleLoad(generation, roomId, cancellationToken))
                {
                    RealtimeModeText = "实时: 轮询";
                }
            }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Starts room-wide work shared by newest-page and centered-message navigation.
    /// Message navigation must not skip this just because it does not call LoadInitialAsync.
    /// </summary>
    private void StartRoomSession(int generation, Guid roomId, CancellationToken cancellationToken)
    {
        _ = LoadMediaAsync(cancellationToken, generation, roomId);
        _ = RunOnUiWorkAsync(() => IsStaleLoad(generation, roomId, cancellationToken)
            ? Task.CompletedTask : MarkRoomReadIfNeededAsync());
        _ = LoadRoomMetaAsync(cancellationToken, generation, roomId);
        _ = LoadBotCommandsAsync(cancellationToken, generation, roomId);

        // Hooking is idempotent and must happen on the UI thread because packet handlers update
        // bindable state directly before dispatching when necessary.
        if (App.DispatcherQueue is { } dispatcher && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(() =>
            {
                if (!IsStaleLoad(generation, roomId, cancellationToken))
                {
                    HookWebSocket();
                }
            });
        }
        else if (!IsStaleLoad(generation, roomId, cancellationToken))
        {
            HookWebSocket();
        }

        _ = EstablishRealtimeAsync(roomId, generation, cancellationToken);
    }

    private Task LoadRoomMetaAsync()
        => LoadRoomMetaAsync(CancellationToken.None, _loadGeneration, RoomId);

    private async Task LoadRoomMetaAsync(CancellationToken cancellationToken, int generation, Guid roomId)
    {
        if (roomId == Guid.Empty)
        {
            return;
        }

        // Launch all 5 independent room-metadata queries in parallel over HTTP/2-HTTP/3 multiplexing
        // (~1 RTT total instead of 5-6 sequential RTTs), sharing a single members fetch across
        // direct-peer online status and member count summary.
        var roomTask = FetchAndApplyRoomAsync();
        var membersTask = FetchAndCacheMembersAsync();
        var onlineTask = FetchAndApplyOnlineStatusAsync(roomTask, membersTask);
        var pinsTask = FetchAndApplyPinsAsync();
        var myMembershipTask = FetchAndApplyMyMembershipAsync();

        await Task.WhenAll(roomTask, membersTask, onlineTask, pinsTask, myMembershipTask).ConfigureAwait(false);

        async Task<SnChatRoom?> FetchAndApplyRoomAsync()
        {
            try
            {
                var room = await _api.GetChatRoomAsync(roomId, cancellationToken).ConfigureAwait(false);
                if (IsStaleLoad(generation, roomId, cancellationToken))
                {
                    return null;
                }

                await RunOnUiAsync(() =>
                {
                    if (!IsStaleLoad(generation, roomId, cancellationToken))
                    {
                        ApplyRoomEncryptionState(room);
                    }
                }).ConfigureAwait(false);
                return room;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch
            {
                await RunOnUiAsync(() =>
                {
                    if (!IsStaleLoad(generation, roomId, cancellationToken) && !_roomEncryptionStateKnown)
                    {
                        E2eeStatusText = "加密状态：无法确认；为防止明文降级，发送保持禁用";
                        UpdateCanSend();
                    }
                }).ConfigureAwait(false);
                return _room;
            }
        }

        async Task<IReadOnlyList<SnChatMember>?> FetchAndCacheMembersAsync()
        {
            try
            {
                IReadOnlyList<SnChatMember> members;
                if (_cache.IsRoomMembersFresh(roomId)
                    && _cache.TryGetRoomMembers(roomId, out var cached, out _)
                    && cached.Count > 0)
                {
                    members = cached;
                }
                else
                {
                    var fetched = await _api.GetChatMembersAsync(roomId, cancellationToken).ConfigureAwait(false);
                    if (IsStaleLoad(generation, roomId, cancellationToken))
                    {
                        return null;
                    }

                    _cache.SetRoomMembers(roomId, fetched);
                    members = fetched;
                }

                var summary = $"成员 {members.Count}";
                await RunOnUiAsync(() =>
                {
                    if (!IsStaleLoad(generation, roomId, cancellationToken))
                    {
                        MembersSummaryText = summary;
                    }
                }).ConfigureAwait(false);
                return members;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch
            {
                await RunOnUiAsync(() =>
                {
                    if (!IsStaleLoad(generation, roomId, cancellationToken) && string.IsNullOrEmpty(MembersSummaryText))
                    {
                        MembersSummaryText = string.Empty;
                    }
                }).ConfigureAwait(false);
                return null;
            }
        }

        async Task FetchAndApplyOnlineStatusAsync(
            Task<SnChatRoom?> resolvedRoomTask,
            Task<IReadOnlyList<SnChatMember>?> resolvedMembersTask)
        {
            try
            {
                var online = await _api.GetOnlineMembersAsync(roomId, cancellationToken).ConfigureAwait(false);
                if (IsStaleLoad(generation, roomId, cancellationToken))
                {
                    return;
                }

                var effectiveRoom = _room ?? await resolvedRoomTask.ConfigureAwait(false);
                IReadOnlyList<SnChatMember>? presenceMembers = null;
                var text = online.OnlineCount > 0
                    ? $"在线 {online.OnlineCount} 人"
                    : "无人在线";

                if (effectiveRoom?.Type == ChatRoomType.Direct)
                {
                    presenceMembers = await resolvedMembersTask.ConfigureAwait(false);
                    if (presenceMembers is { Count: > 0 })
                    {
                        var me = _authService.CurrentAccount?.Id;
                        var peerIds = presenceMembers
                            .Where(member => me is null || member.AccountId != me.Value)
                            .Select(member => member.AccountId)
                            .Where(id => id != Guid.Empty)
                            .ToHashSet();
                        var peerOnline = online.OnlineAccounts is { Count: > 0 }
                            && online.OnlineAccounts.Any(account => peerIds.Contains(account.Id));
                        text = peerIds.Count == 0
                            ? (online.OnlineCount > 0 ? "对方在线" : "对方离线")
                            : (peerOnline ? "对方在线" : "对方离线");
                    }
                    else
                    {
                        text = online.OnlineCount > 0 ? "对方在线" : "对方离线";
                    }
                }

                if (IsStaleLoad(generation, roomId, cancellationToken))
                {
                    return;
                }

                await RunOnUiAsync(() =>
                {
                    if (!IsStaleLoad(generation, roomId, cancellationToken))
                    {
                        OnlineStatusText = text;
                        UpdatePeerStatusBanner(online.DirectMessageStatus, presenceMembers as List<SnChatMember> ?? presenceMembers?.ToList());
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                await RunOnUiAsync(() =>
                {
                    if (!IsStaleLoad(generation, roomId, cancellationToken))
                    {
                        OnlineStatusText = string.Empty;
                    }
                }).ConfigureAwait(false);
            }
        }

        async Task FetchAndApplyPinsAsync()
        {
            try
            {
                var pins = await _api
                    .GetPinnedMessagesAsync(roomId, includeExpired: false, cancellationToken)
                    .ConfigureAwait(false);
                if (IsStaleLoad(generation, roomId, cancellationToken))
                {
                    return;
                }

                var pinText = pins.Count > 0 ? $"置顶 {pins.Count}" : string.Empty;
                await RunOnUiAsync(() =>
                {
                    if (!IsStaleLoad(generation, roomId, cancellationToken))
                    {
                        PinnedSummaryText = pinText;
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                await RunOnUiAsync(() =>
                {
                    if (!IsStaleLoad(generation, roomId, cancellationToken))
                    {
                        PinnedSummaryText = string.Empty;
                    }
                }).ConfigureAwait(false);
            }
        }

        async Task FetchAndApplyMyMembershipAsync()
        {
            try
            {
                var notifyEpoch = Volatile.Read(ref _notifyOverrideEpoch);
                var storeEpoch = _notifyLevels.Epoch;
                var me = await _api.GetMyChatMembershipAsync(roomId, cancellationToken).ConfigureAwait(false);
                if (IsStaleLoad(generation, roomId, cancellationToken))
                {
                    return;
                }

                var memberId = me.Id;
                if (notifyEpoch == Volatile.Read(ref _notifyOverrideEpoch))
                {
                    _notifyLevels.Set(roomId, new ChatRoomMembership(me.Notify, memberId));

                    var notify = me.Notify switch
                    {
                        ChatMemberNotify.Mentions => "通知：仅提及",
                        ChatMemberNotify.None => "通知：关闭",
                        _ => "通知：全部",
                    };
                    await RunOnUiAsync(() =>
                    {
                        if (!IsStaleLoad(generation, roomId, cancellationToken))
                        {
                            _myMemberId = memberId;
                            if (notifyEpoch == Volatile.Read(ref _notifyOverrideEpoch))
                            {
                                NotifyModeText = notify;
                            }
                        }
                    }).ConfigureAwait(false);
                }
                else
                {
                    // User already toggled notify mode explicitly; only enrich MemberId without overwriting Notify.
                    _notifyLevels.TrySetFetchedDefault(roomId, new ChatRoomMembership(me.Notify, memberId), storeEpoch);
                    await RunOnUiAsync(() =>
                    {
                        if (!IsStaleLoad(generation, roomId, cancellationToken))
                        {
                            _myMemberId = memberId;
                        }
                    }).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task DeleteMessageAsync(MessageItemViewModel? item)
    {
        if (item is null || item.Message.Id == Guid.Empty)
        {
            return;
        }

        var roomId = RoomId;
        var generation = _loadGeneration;
        try
        {
            DeleteMessageRequest? request = null;
            if (_requiresUnavailableMlsState)
            {
                if (!_mlsReady || _room is null) throw new MlsClientException("MLS 群组状态尚未就绪。", recoverable: true);
                var encrypted = await _mls.EncryptMessageAsync(_room, string.Empty, [], null).ConfigureAwait(true);
                request = new DeleteMessageRequest
                {
                    ClientMessageId = encrypted.ClientMessageId,
                    EncryptionMeta = encrypted.Request.EncryptionMeta,
                };
            }
            await _api.DeleteMessageAsync(roomId, item.Message.Id, request).ConfigureAwait(true);
            if (IsStaleLoad(generation, roomId, CancellationToken.None))
            {
                return;
            }

            Messages.Remove(item);
            _knownMessageIds.Remove(item.Message.Id);
            // Dual-write delete to L1 + SQLite (Phase 2); UI already updated.
            await _cache.RetractRoomMessageAsync(roomId, item.Message.Id, DateTimeOffset.UtcNow);
            _toast.Success("已删除");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is SolarApiException or MlsClientException or MlsNativeException)
        {
            _toast.Error($"删除失败：{(ex as SolarApiException)?.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task EditMessageAsync(MessageItemViewModel? item)
    {
        if (item is null || item.Message.Id == Guid.Empty)
        {
            return;
        }

        // Simple edit: use current draft as new content if set, else no-op.
        var text = Draft?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            _toast.Show("请在输入框写入新内容后点「改选中」");
            return;
        }

        try
        {
            SendMessageRequest request;
            if (_requiresUnavailableMlsState)
            {
                if (!_mlsReady || _room is null) throw new MlsClientException("MLS 群组状态尚未就绪。", recoverable: true);
                request = (await _mls.EncryptMessageAsync(
                    _room,
                    text,
                    item.Message.Attachments?.Select(x => x.Id).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToList() ?? [],
                    item.Message.RepliedMessageId,
                    item.Message.ForwardedMessageId).ConfigureAwait(true)).Request;
            }
            else
            {
                request = new SendMessageRequest { Content = text };
            }
            await _api.EditMessageAsync(RoomId, item.Message.Id, request).ConfigureAwait(true);

            item.ApplyEditedContent(text);
            if (item.NeedsStickerLookup)
            {
                QueueStickerLookup();
            }

            Draft = string.Empty;
            _toast.Success("已修改");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is SolarApiException or MlsClientException or MlsNativeException)
        {
            _toast.Error($"修改失败：{(ex as SolarApiException)?.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ReactToMessageAsync(MessageItemViewModel? item)
    {
        if (item is null || item.Message.Id == Guid.Empty)
        {
            return;
        }

        try
        {
            await _api.ReactToMessageAsync(
                RoomId,
                item.Message.Id,
                new MessageReactionRequest
                {
                    Symbol = "thumb_up",
                    Attitude = (int)MessageReactionAttitude.Positive,
                }).ConfigureAwait(true);

            item.Message.ReactionsMade ??= new Dictionary<string, bool>(StringComparer.Ordinal);
            item.Message.ReactionsMade["thumb_up"] = true;
            item.Message.ReactionsCount ??= new Dictionary<string, int>(StringComparer.Ordinal);
            item.Message.ReactionsCount["thumb_up"] =
                item.Message.ReactionsCount.GetValueOrDefault("thumb_up") + 1;
            item.RefreshReactionText();
            _toast.Success("已表态");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"表态失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task PinMessageAsync(MessageItemViewModel? item)
    {
        if (item is null || item.Message.Id == Guid.Empty)
        {
            return;
        }

        try
        {
            await _api.PinMessageAsync(RoomId, item.Message.Id).ConfigureAwait(true);
            await LoadRoomMetaAsync().ConfigureAwait(true);
            _toast.Success("已置顶");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"置顶失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task CycleNotifyAsync()
    {
        if (RoomId == Guid.Empty)
        {
            return;
        }

        try
        {
            var next = NotifyModeText switch
            {
                "通知：全部" => (int)ChatMemberNotify.Mentions,
                "通知：仅提及" => (int)ChatMemberNotify.None,
                _ => (int)ChatMemberNotify.All,
            };

            await _api.UpdateMyChatNotifyAsync(RoomId, new ChatMemberNotifyRequest
            {
                NotifyLevel = next,
            }).ConfigureAwait(true);

            Interlocked.Increment(ref _notifyOverrideEpoch);
            var nextLevel = (ChatMemberNotify)next;
            if (_myMemberId != Guid.Empty)
            {
                _notifyLevels.Set(RoomId, new ChatRoomMembership(nextLevel, _myMemberId));
            }
            else
            {
                _notifyLevels.SetNotify(RoomId, nextLevel);
            }

            NotifyModeText = next switch
            {
                (int)ChatMemberNotify.Mentions => "通知：仅提及",
                (int)ChatMemberNotify.None => "通知：关闭",
                _ => "通知：全部",
            };
            _toast.Success(NotifyModeText);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"通知设置失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LeaveRoomAsync()
    {
        if (RoomId == Guid.Empty)
        {
            return;
        }

        try
        {
            await _api.LeaveChatRoomAsync(RoomId).ConfigureAwait(true);
            _toast.Success("已退出会话");
            StopPolling();
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"退出失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand]
    private void ToggleMembersPanel()
    {
        IsMembersPanelOpen = !IsMembersPanelOpen;
        if (IsMembersPanelOpen)
        {
            _ = RefreshMembersAsync();
        }
    }

    [RelayCommand]
    private void ToggleCallPanel()
    {
        IsCallPanelOpen = !IsCallPanelOpen;
        if (IsCallPanelOpen)
        {
            _ = RefreshCallAsync();
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task OpenThreadAsync(MessageItemViewModel? item)
    {
        if (item is null || item.MessageId == Guid.Empty || RoomId == Guid.Empty)
        {
            _toast.Show("该消息尚未同步，暂时无法打开线程");
            return;
        }

        var roomId = RoomId;
        var generation = _loadGeneration;
        var cancellationToken = _loadCts?.Token ?? CancellationToken.None;
        var root = item.Message;
        bool IsCurrent() => !IsStaleLoad(generation, roomId, cancellationToken)
            && IsThreadPanelOpen && _threadRoot?.Id == root.Id;

        IsThreadPanelOpen = true;
        _threadRoot = root;
        ThreadTitle = $"线程 · {TruncatePreview(item.Content)}";
        ThreadReplies.Clear();
        ThreadStatusText = "正在加载线程…";
        IsThreadBusy = true;
        try
        {
            var response = await _api.GetChatThreadAsync(roomId, root.Id, cancellationToken: cancellationToken).ConfigureAwait(true);
            if (!IsCurrent()) return;
            _threadRoot = response.Root ?? root;
            foreach (var node in response.Replies ?? [])
            {
                if (node.Message is not null)
                {
                    ThreadReplies.Add(new ThreadReplyItemViewModel(
                        node.Message, node.Depth, _authService.CurrentAccount?.Id));
                }
            }

            ThreadStatusText = ThreadReplies.Count == 0 ? "还没有线程回复" : $"{ThreadReplies.Count} 条线程回复";
        }
        catch (OperationCanceledException) { }
        catch (SolarApiException ex)
        {
            if (!IsCurrent()) return;
            ThreadStatusText = $"线程加载失败：{ex.ApiMessage ?? ex.Message}";
        }
        finally
        {
            if (IsCurrent()) IsThreadBusy = false;
        }
    }

    [RelayCommand]
    private void CloseThread()
    {
        IsThreadPanelOpen = false;
        IsThreadBusy = false;
        _threadRoot = null;
        ThreadReplies.Clear();
        ThreadDraft = string.Empty;
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SendThreadReplyAsync()
    {
        var root = _threadRoot;
        var content = ThreadDraft?.Trim();
        if (root is null || root.Id == Guid.Empty || RoomId == Guid.Empty || string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        if (!_roomEncryptionStateKnown || (_requiresUnavailableMlsState && !_mlsReady))
        {
            RejectPlaintextSendWhenEncrypted();
            return;
        }

        var roomId = RoomId;
        var generation = _loadGeneration;
        var cancellationToken = _loadCts?.Token ?? CancellationToken.None;
        bool IsCurrentThread() => !IsStaleLoad(generation, roomId, cancellationToken)
            && ReferenceEquals(root, _threadRoot) && IsThreadPanelOpen;
        if (!IsCurrentThread()) return;

        try
        {
            IsThreadBusy = true;
            var request = await CreateOutgoingRequestAsync(
                content,
                [],
                replyId: null,
                threadId: root.Id,
                isThreadRoot: false,
                clientMessageId: Guid.NewGuid().ToString("N"),
                nonce: Guid.NewGuid().ToString("N")[..16],
                cancellationToken: cancellationToken).ConfigureAwait(true);
            if (!IsCurrentThread()) return;
            await _api.SendMessageAsync(roomId.ToString("D"), request, cancellationToken).ConfigureAwait(true);
            if (!IsCurrentThread()) return;
            ThreadDraft = string.Empty;
            var response = await _api.GetChatThreadAsync(roomId, root.Id, cancellationToken: cancellationToken).ConfigureAwait(true);
            if (!IsCurrentThread()) return;
            ThreadReplies.Clear();
            foreach (var node in response.Replies ?? [])
            {
                if (node.Message is not null)
                {
                    ThreadReplies.Add(new ThreadReplyItemViewModel(
                        node.Message, node.Depth, _authService.CurrentAccount?.Id));
                }
            }
            ThreadStatusText = $"{ThreadReplies.Count} 条线程回复";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is SolarApiException or MlsClientException or MlsNativeException or InvalidOperationException)
        {
            if (IsCurrentThread())
            {
                ThreadStatusText = $"发送失败：{(ex as SolarApiException)?.ApiMessage ?? ex.Message}";
            }
        }
        finally
        {
            if (IsCurrentThread()) IsThreadBusy = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task RefreshMembersAsync()
    {
        if (RoomId == Guid.Empty)
        {
            return;
        }

        var roomId = RoomId;
        var generation = _loadGeneration;
        var presenceToken = _loadCts?.Token ?? CancellationToken.None;

        // Paint from cache while refreshing (batch replace when collection supports it).
        if (Members.Count == 0
            && _cache.TryGetRoomMembers(roomId, out var cachedMembers, out _)
            && cachedMembers.Count > 0)
        {
            ReplaceMembers(cachedMembers);
            MembersSummaryText = $"成员 {Members.Count}";
        }

        if (_cache.IsRoomMembersFresh(roomId) && Members.Count > 0)
        {
            return;
        }

        try
        {
            var list = await _api.GetChatMembersAsync(roomId).ConfigureAwait(false);
            if (IsStaleLoad(generation, roomId))
            {
                return;
            }

            _cache.SetRoomMembers(roomId, list);
            await RunOnUiAsync(() =>
            {
                if (IsStaleLoad(generation, roomId))
                {
                    return;
                }

                ReplaceMembers(list);
                MembersSummaryText = $"成员 {Members.Count}";
            }).ConfigureAwait(false);

            _ = RefreshMemberPresenceAsync(list, roomId, generation, presenceToken);

            try
            {
                var me = await _api.GetMyChatMembershipAsync(roomId).ConfigureAwait(false);
                if (IsStaleLoad(generation, roomId))
                {
                    return;
                }

                await RunOnUiAsync(() =>
                {
                    if (!IsStaleLoad(generation, roomId))
                    {
                        MyRoomNick = me.Nick ?? string.Empty;
                    }
                }).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!IsStaleLoad(generation, roomId) && Members.Count == 0)
            {
                _toast.Error($"成员列表失败：{ex.ApiMessage ?? ex.Message}");
            }
        }
    }

    private void ReplaceMembers(IReadOnlyList<SnChatMember> list)
    {
        // Members stays as ObservableCollection; rebuild with minimal churn via Clear + Add
        // after constructing VMs off the notification path.
        var items = list.Select(m => new ChatMemberItemViewModel(m)).ToList();
        Members.Clear();
        foreach (var item in items)
        {
            Members.Add(item);
        }
    }

    private async Task RefreshMemberPresenceAsync(
        IReadOnlyList<SnChatMember> members,
        Guid roomId,
        int generation,
        CancellationToken cancellationToken)
    {
        var names = new Dictionary<Guid, string>();
        foreach (var member in members)
        {
            if (member.AccountId == Guid.Empty || names.ContainsKey(member.AccountId))
            {
                continue;
            }

            var name = member.Username ?? member.Account?.Name;
            if (!string.IsNullOrWhiteSpace(name))
            {
                names[member.AccountId] = name;
            }
        }

        var accountIds = names.Keys.Take(24).ToArray();
        using var gate = new SemaphoreSlim(4, 4);
        var results = await Task.WhenAll(accountIds.Select(async accountId =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var status = await _api.GetAccountStatusAsync(names[accountId], cancellationToken)
                    .ConfigureAwait(false);
                return (accountId, status, online: status?.IsOnline == true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return (accountId, status: (SnAccountStatus?)null, online: false);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        if (IsStaleLoad(generation, roomId, cancellationToken))
        {
            return;
        }

        await RunOnUiAsync(() =>
        {
            if (IsStaleLoad(generation, roomId, cancellationToken))
            {
                return;
            }

            foreach (var (accountId, status, online) in results)
            {
                Members.FirstOrDefault(member => member.AccountId == accountId)
                    ?.ApplyPresence(online, status);
            }
        }).ConfigureAwait(false);
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SaveMyRoomNickAsync()
    {
        if (RoomId == Guid.Empty)
        {
            return;
        }

        try
        {
            await _api.UpdateMyChatProfileAsync(RoomId, new ChatMemberProfileRequest
            {
                Nick = string.IsNullOrWhiteSpace(MyRoomNick) ? null : MyRoomNick.Trim(),
            }).ConfigureAwait(true);
            _toast.Success("本群昵称已保存");
            await RefreshMembersAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"保存昵称失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task KickMemberAsync(ChatMemberItemViewModel? item)
    {
        if (item is null || RoomId == Guid.Empty)
        {
            return;
        }

        try
        {
            await _api.RemoveChatMemberAsync(RoomId, item.MemberId).ConfigureAwait(true);
            Members.Remove(item);
            MembersSummaryText = $"成员 {Members.Count}";
            _toast.Success($"已移出 {item.DisplayName}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"踢人失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task TimeoutMemberAsync(ChatMemberItemViewModel? item)
    {
        if (item is null || RoomId == Guid.Empty)
        {
            return;
        }

        if (!int.TryParse(TimeoutMinutesText.Trim(), out var minutes) || minutes <= 0)
        {
            minutes = 30;
        }

        try
        {
            await _api.TimeoutChatMemberAsync(RoomId, item.MemberId, new ChatTimeoutRequest
            {
                Reason = "timeout from SolarWin",
                TimeoutUntil = DateTimeOffset.UtcNow.AddMinutes(minutes),
            }).ConfigureAwait(true);
            _toast.Success($"已禁言 {item.DisplayName} {minutes} 分钟");
            await RefreshMembersAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"禁言失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ClearTimeoutMemberAsync(ChatMemberItemViewModel? item)
    {
        if (item is null || RoomId == Guid.Empty)
        {
            return;
        }

        try
        {
            await _api.ClearChatMemberTimeoutAsync(RoomId, item.MemberId).ConfigureAwait(true);
            _toast.Success($"已解除禁言 {item.DisplayName}");
            await RefreshMembersAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"解除禁言失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task JoinVoiceAsync()
    {
        if (RoomId == Guid.Empty || IsInCall || IsCallConnecting)
        {
            return;
        }

        try
        {
            Task pendingStop;
            lock (_mediaStopGate)
            {
                pendingStop = _mediaStopTask;
            }

            // A previous page departure may still be releasing LiveKit/native devices.
            // Never start a new session until that deterministic teardown has completed.
            await pendingStop.ConfigureAwait(true);

            IsCallPanelOpen = true;
            IsCallConnecting = true;
            CallStatusText = "正在创建通话会话…";
            _incomingCalls.MarkOutgoingCall(RoomId);

            var call = await _api.JoinRealtimeCallAsync(RoomId).ConfigureAwait(true);
            _activeCall = call;
            _incomingCalls.MarkOutgoingCall(RoomId, call.CallId);
            CallEndpointText = string.IsNullOrWhiteSpace(call.Endpoint)
                ? "(无 endpoint)"
                : call.Endpoint!;
            CallStatusText = $"信令就绪 · {call.Provider ?? "livekit"} · 连接媒体…";

            CallParticipants.Clear();
            foreach (var p in call.Participants ?? [])
            {
                CallParticipants.Add(new CallParticipantItemViewModel(p));
            }

            // Real media: LiveKit via endpoint + token
            await _realtimeCall.ConnectAsync(call).ConfigureAwait(true);
            IsInCall = _realtimeCall.IsConnected;
            IsCallConnecting = false;
            IsMicOn = _realtimeCall.IsMicEnabled;
            IsCameraOn = _realtimeCall.IsCameraEnabled;
            IsScreenSharing = _realtimeCall.IsScreenShareEnabled;
            IsSidetoneOn = _realtimeCall.IsSidetoneEnabled;
            ConnectionQualityText = _realtimeCall.ConnectionQualityText;
            CallStatusText = _realtimeCall.StatusText ?? "通话中";
            SyncCallParticipantsFromMedia();
            RefreshDeviceNameLists();
            _toast.Success("已加入通话（麦克风已开；可开摄像头 / 共享屏幕）");
            _ = RefreshCallAsync();
        }
        catch (OperationCanceledException)
        {
            if (_activeCall is null)
            {
                _incomingCalls.CancelOutgoingCall(RoomId);
            }

            IsCallConnecting = false;
            IsInCall = false;
        }
        catch (SolarApiException ex)
        {
            if (_activeCall is null)
            {
                _incomingCalls.CancelOutgoingCall(RoomId);
            }

            IsCallConnecting = false;
            IsInCall = false;
            CallStatusText = "加入失败";
            _toast.Error($"加入通话失败：{ex.ApiMessage ?? ex.Message}");
        }
        catch (Exception ex)
        {
            if (_activeCall is null)
            {
                _incomingCalls.CancelOutgoingCall(RoomId);
            }

            IsCallConnecting = false;
            IsInCall = false;
            CallStatusText = "媒体连接失败";
            _toast.Error("媒体连接失败：" + ex.Message);
            try
            {
                await _realtimeCall.DisconnectAsync().ConfigureAwait(true);
            }
            catch
            {
                // ignore
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task HangUpAsync()
    {
        try
        {
            await HangUpInternalAsync(showToast: true).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ToggleMicAsync()
    {
        if (!IsInCall)
        {
            return;
        }

        try
        {
            var next = !IsMicOn;
            await _realtimeCall.SetMicEnabledAsync(next).ConfigureAwait(true);
            IsMicOn = _realtimeCall.IsMicEnabled;
            CallStatusText = _realtimeCall.StatusText ?? CallStatusText;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toast.Error("麦克风切换失败：" + ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ToggleCameraAsync()
    {
        if (!IsInCall)
        {
            return;
        }

        try
        {
            var next = !IsCameraOn;
            await _realtimeCall.SetCameraEnabledAsync(next).ConfigureAwait(true);
            IsCameraOn = _realtimeCall.IsCameraEnabled;
            IsScreenSharing = _realtimeCall.IsScreenShareEnabled;
            LocalVideoBitmap = _realtimeCall.LocalVideo;
            CallStatusText = _realtimeCall.StatusText ?? CallStatusText;
            SyncCallParticipantsFromMedia();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toast.Error("摄像头切换失败：" + ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ToggleScreenShareAsync()
    {
        if (!IsInCall)
        {
            return;
        }

        try
        {
            var next = !IsScreenSharing;
            await _realtimeCall.SetScreenShareEnabledAsync(next).ConfigureAwait(true);
            IsScreenSharing = _realtimeCall.IsScreenShareEnabled;
            IsCameraOn = _realtimeCall.IsCameraEnabled;
            CallStatusText = _realtimeCall.StatusText ?? CallStatusText;
            SyncCallParticipantsFromMedia();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toast.Error("屏幕共享失败：" + ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ToggleSidetoneAsync()
    {
        if (!IsInCall)
        {
            return;
        }

        try
        {
            var next = !IsSidetoneOn;
            await _realtimeCall.SetSidetoneEnabledAsync(next).ConfigureAwait(true);
            IsSidetoneOn = _realtimeCall.IsSidetoneEnabled;
            CallStatusText = _realtimeCall.StatusText ?? CallStatusText;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toast.Error("耳返切换失败：" + ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ApplyMicDeviceAsync()
    {
        if (SelectedMicDeviceIndex < 0)
        {
            return;
        }

        try
        {
            await _realtimeCall.SelectMicrophoneAsync(SelectedMicDeviceIndex).ConfigureAwait(true);
            CallStatusText = _realtimeCall.StatusText ?? CallStatusText;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toast.Error("切换麦克风失败：" + ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ApplySpeakerDeviceAsync()
    {
        if (SelectedSpeakerDeviceIndex < 0)
        {
            return;
        }

        try
        {
            await _realtimeCall.SelectSpeakerAsync(SelectedSpeakerDeviceIndex).ConfigureAwait(true);
            CallStatusText = _realtimeCall.StatusText ?? CallStatusText;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toast.Error("切换扬声器失败：" + ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ApplyCameraDeviceAsync()
    {
        if (SelectedCameraDeviceIndex < 0)
        {
            return;
        }

        try
        {
            await _realtimeCall.SelectCameraAsync(SelectedCameraDeviceIndex).ConfigureAwait(true);
            CallStatusText = _realtimeCall.StatusText ?? CallStatusText;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toast.Error("切换摄像头失败：" + ex.Message);
        }
    }

    [RelayCommand]
    private void FocusVideoTile(CallVideoTile? tile)
    {
        if (tile is null)
        {
            return;
        }

        _realtimeCall.SetFocusedIdentity(tile.IsLocal ? null : tile.Identity);
        RemoteVideoBitmap = _realtimeCall.FocusedRemoteVideo;
        LocalVideoBitmap = _realtimeCall.LocalVideo;
    }

    /// <summary>Join after accepting a global incoming-call banner.</summary>
    public async Task AcceptIncomingAndJoinAsync(Guid roomId, string? title)
    {
        if (roomId == Guid.Empty)
        {
            return;
        }

        if (RoomId != roomId)
        {
            Initialize(roomId, title);
            StartPolling();
            if (LoadInitialCommand.CanExecute(null))
            {
                await LoadInitialCommand.ExecuteAsync(null).ConfigureAwait(true);
            }
        }

        IsCallPanelOpen = true;
        if (JoinVoiceCommand.CanExecute(null))
        {
            await JoinVoiceCommand.ExecuteAsync(null).ConfigureAwait(true);
        }
    }

    private async Task HangUpInternalAsync(bool showToast)
    {
        try
        {
            await _realtimeCall.DisconnectAsync().ConfigureAwait(true);
        }
        catch
        {
            // ignore
        }

        _activeCall = null;
        IsInCall = false;
        IsCallConnecting = false;
        IsCallReconnecting = false;
        IsMicOn = true;
        IsCameraOn = false;
        IsScreenSharing = false;
        IsSidetoneOn = false;
        RemoteVideoBitmap = null;
        LocalVideoBitmap = null;
        ConnectionQualityText = "未知";
        CallStatusText = "未加入通话";
        CallEndpointText = string.Empty;
        if (showToast)
        {
            _toast.Show("已挂断");
        }
    }

    private void HookRealtimeCallEvents()
    {
        if (_callEventsHooked)
        {
            return;
        }

        _callEventsHooked = true;
        _realtimeCall.StateChanged += _callStateHandler;
        _realtimeCall.ParticipantsChanged += _callParticipantsHandler;
        _realtimeCall.DevicesChanged += _callDevicesHandler;
        _realtimeCall.VideoFrameUpdated += _callVideoHandler;
    }

    /// <summary>
    /// Detach from singleton services (voice recorder / realtime call / chat WebSocket)
    /// so this transient VM — and its whole Messages collection incl. bitmaps — can be
    /// garbage collected after leaving the page. Idempotent; Initialize re-hooks.
    /// </summary>
    public void Unhook()
    {
        DetachOutgoingState();
        if (_voiceHooked)
        {
            _voiceHooked = false;
            _voiceRecorder.ElapsedChanged -= OnVoiceElapsedChanged;
        }

        if (_callEventsHooked)
        {
            _callEventsHooked = false;
            _realtimeCall.StateChanged -= _callStateHandler;
            _realtimeCall.ParticipantsChanged -= _callParticipantsHandler;
            _realtimeCall.DevicesChanged -= _callDevicesHandler;
            _realtimeCall.VideoFrameUpdated -= _callVideoHandler;
        }

        if (_wsHooked)
        {
            _wsHooked = false;
            _ws.OrderedPacketReceived -= OnRoomWsPacketAsync;
            _ws.StateChanged -= OnWsStateChanged;
        }

        try
        {
            _suggestCts?.Cancel();
        }
        catch
        {
            // ignore
        }
    }

    private void RefreshDeviceNameLists()
    {
        MicDeviceNames.Clear();
        foreach (var d in _realtimeCall.Microphones)
        {
            MicDeviceNames.Add(d.Name);
        }

        SpeakerDeviceNames.Clear();
        foreach (var d in _realtimeCall.Speakers)
        {
            SpeakerDeviceNames.Add(d.Name);
        }

        CameraDeviceNames.Clear();
        foreach (var d in _realtimeCall.Cameras)
        {
            CameraDeviceNames.Add(d.Name);
        }

        SelectedMicDeviceIndex = _realtimeCall.SelectedMicIndex;
        SelectedSpeakerDeviceIndex = _realtimeCall.SelectedSpeakerIndex;
        SelectedCameraDeviceIndex = _realtimeCall.SelectedCameraIndex;
    }

    private static void EnqueueUi(Action action)
    {
        var q = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()
                ?? App.Window?.DispatcherQueue;
        if (q is null)
        {
            try
            {
                action();
            }
            catch
            {
                // ignore
            }

            return;
        }

        q.TryEnqueue(() =>
        {
            try
            {
                action();
            }
            catch
            {
                // ignore
            }
        });
    }

    private void SyncCallUiFromService()
    {
        IsInCall = _realtimeCall.IsConnected;
        IsCallConnecting = _realtimeCall.IsConnecting;
        IsCallReconnecting = _realtimeCall.IsReconnecting;
        IsMicOn = _realtimeCall.IsMicEnabled;
        IsCameraOn = _realtimeCall.IsCameraEnabled;
        IsScreenSharing = _realtimeCall.IsScreenShareEnabled;
        IsSidetoneOn = _realtimeCall.IsSidetoneEnabled;
        ConnectionQualityText = _realtimeCall.ConnectionQualityText;
        if (!string.IsNullOrWhiteSpace(_realtimeCall.StatusText))
        {
            CallStatusText = _realtimeCall.StatusText!;
        }

        RemoteVideoBitmap = _realtimeCall.FocusedRemoteVideo;
        LocalVideoBitmap = _realtimeCall.LocalVideo;
    }

    private void SyncCallParticipantsFromMedia()
    {
        var media = _realtimeCall.Participants;
        if (media.Count == 0)
        {
            return;
        }

        CallParticipants.Clear();
        foreach (var p in media)
        {
            var label = p.IsLocal ? $"{p.DisplayName}（我）" : p.DisplayName;
            if (p.HasVideo)
            {
                label += p.IsScreenShare ? " · 屏幕" : " · 视频";
            }

            if (p.HasAudio)
            {
                label += " · 音频";
            }

            if (!string.IsNullOrWhiteSpace(p.QualityText))
            {
                label += " · " + p.QualityText;
            }

            CallParticipants.Add(new CallParticipantItemViewModel(new CallParticipant
            {
                Identity = p.Identity,
                Name = label,
            }));
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task RefreshCallAsync()
    {
        var roomId = RoomId;
        var generation = _loadGeneration;
        if (roomId == Guid.Empty)
        {
            return;
        }

        try
        {
            var parts = await _api.GetRealtimeParticipantsAsync(roomId).ConfigureAwait(true);
            if (IsStaleLoad(generation, roomId))
            {
                return;
            }

            CallParticipants.Clear();
            foreach (var p in parts)
            {
                CallParticipants.Add(new CallParticipantItemViewModel(p));
            }

            if (CallParticipants.Count > 0 && CallStatusText.StartsWith("未加入", StringComparison.Ordinal))
            {
                CallStatusText = $"进行中 · 参与者 {CallParticipants.Count}";
            }
        }
        catch
        {
            // optional
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task InviteToCallAsync()
    {
        if (RoomId == Guid.Empty || !Guid.TryParse(InviteAccountIdText.Trim(), out var accountId))
        {
            _toast.Show("请填写要邀请的账号 UUID");
            return;
        }

        try
        {
            await _api.InviteToRealtimeCallAsync(RoomId, accountId).ConfigureAwait(true);
            _toast.Success("已发送通话邀请");
            InviteAccountIdText = string.Empty;
            await RefreshCallAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"邀请失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task KickFromCallAsync(CallParticipantItemViewModel? item)
    {
        if (item is null || item.AccountId == Guid.Empty || RoomId == Guid.Empty)
        {
            return;
        }

        try
        {
            await _api.KickFromRealtimeCallAsync(RoomId, item.AccountId).ConfigureAwait(true);
            CallParticipants.Remove(item);
            _toast.Success($"已踢出 {item.DisplayName}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"踢出失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task MuteInCallAsync(CallParticipantItemViewModel? item)
    {
        if (item is null || item.AccountId == Guid.Empty || RoomId == Guid.Empty)
        {
            return;
        }

        try
        {
            await _api.MuteRealtimeParticipantAsync(RoomId, item.AccountId).ConfigureAwait(true);
            _toast.Success($"已静音 {item.DisplayName}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"静音失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task UnmuteInCallAsync(CallParticipantItemViewModel? item)
    {
        if (item is null || item.AccountId == Guid.Empty || RoomId == Guid.Empty)
        {
            return;
        }

        try
        {
            await _api.UnmuteRealtimeParticipantAsync(RoomId, item.AccountId).ConfigureAwait(true);
            _toast.Success($"已取消静音 {item.DisplayName}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"取消静音失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    private bool CanChangeEncryption() => RoomId != Guid.Empty && !IsEncryptionBusy;

    private bool CanEnableMls() => CanChangeEncryption() && _room?.EncryptionMode != ChatRoomEncryptionMode.Mls;

    private bool CanRecoverMls() => CanChangeEncryption() && _room?.EncryptionMode == ChatRoomEncryptionMode.Mls;

    [RelayCommand(CanExecute = nameof(CanEnableMls), FlowExceptionsToTaskScheduler = true)]
    private async Task EnableMlsAsync()
    {
        if (RoomId == Guid.Empty)
        {
            return;
        }

        try
        {
            IsEncryptionBusy = true;
            E2eeStatusText = "MLS E2EE: 正在启用…";
            var room = await _mls.EnableRoomAsync(RoomId).ConfigureAwait(true);
            ApplyRoomEncryptionState(room);
            _mlsReady = true;
            E2eeStatusText = $"MLS E2EE: 已就绪 · {room.MlsGroupId}";
            UpdateCanSend();
            _toast.Success("已启用 MLS 端到端加密");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is SolarApiException or MlsClientException or MlsNativeException)
        {
            E2eeStatusText = $"MLS E2EE: 启用失败 · {ex.Message}";
            _toast.Error($"MLS 失败：{ex.Message}");
        }
        finally
        {
            IsEncryptionBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRecoverMls), FlowExceptionsToTaskScheduler = true)]
    private async Task RecoverMlsAsync()
    {
        if (_room?.EncryptionMode != ChatRoomEncryptionMode.Mls || IsEncryptionBusy) return;
        try
        {
            IsEncryptionBusy = true;
            _mlsReady = false;
            E2eeStatusText = "MLS E2EE: 正在恢复 / 重建…";
            UpdateCanSend();
            await _mls.ResetAndRebootstrapAsync(_room).ConfigureAwait(true);
            _mlsReady = true;
            E2eeStatusText = $"MLS E2EE: 已恢复 · {_room.MlsGroupId}";
            UpdateCanSend();
            _toast.Success("MLS 群组已重建并请求成员重新共享");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is SolarApiException or MlsClientException or MlsNativeException)
        {
            E2eeStatusText = $"MLS E2EE: 恢复失败 · {ex.Message}";
            _toast.Error($"MLS 恢复失败：{ex.Message}");
        }
        finally
        {
            IsEncryptionBusy = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SendTypingPlaceholderAsync()
    {
        if (RoomId == Guid.Empty || RejectPlaintextSendWhenEncrypted())
        {
            return;
        }

        try
        {
            var msg = await _api.SendPlaceholderMessageAsync(RoomId, "typing").ConfigureAwait(true);
            await AddMessageInternalAsync(msg, playSendAnimation: true);
            _toast.Success("已发送 placeholder(typing)");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"placeholder 失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task RedirectMessagesAsync()
    {
        if (RoomId == Guid.Empty || RejectPlaintextSendWhenEncrypted())
        {
            return;
        }

        var ids = new List<Guid>();
        foreach (var part in RedirectMessageIdsText.Split([',', ' ', ';', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (Guid.TryParse(part.Trim(), out var id))
            {
                ids.Add(id);
            }
        }

        if (ids.Count == 0)
        {
            // fallback: last mine message
            var last = Messages.LastOrDefault(m => m.IsMine && m.Message.Id != Guid.Empty);
            if (last is not null)
            {
                ids.Add(last.Message.Id);
            }
        }

        if (ids.Count == 0)
        {
            _toast.Show("请填写 message id，或先发送一条自己的消息");
            return;
        }

        try
        {
            var msg = await _api.RedirectMessagesAsync(RoomId, ids).ConfigureAwait(true);
            await AddMessageInternalAsync(msg, playSendAnimation: true);
            RedirectMessageIdsText = string.Empty;
            _toast.Success($"已 redirect {ids.Count} 条");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"redirect 失败：{ex.ApiMessage ?? ex.Message}");
        }
    }

    private void HookWebSocket()
    {
        if (_wsHooked)
        {
            return;
        }

        _wsHooked = true;
        _ws.OrderedPacketReceived += OnRoomWsPacketAsync;
        _ws.StateChanged += OnWsStateChanged;
        ApplyWebSocketState(_ws.State);
    }

    private void OnWsStateChanged(object? sender, ChatWsConnectionState state)
    {
        void Apply() => ApplyWebSocketState(state);
        if (App.DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(Apply);
        }
        else
        {
            Apply();
        }
    }

    private void ApplyWebSocketState(ChatWsConnectionState state)
    {
        RealtimeModeText = state == ChatWsConnectionState.Connected ? "实时: WebSocket" : "实时: 轮询";
        if (!_realtimeSyncActive)
        {
            return;
        }

        if (state == ChatWsConnectionState.Connected)
        {
            StopFallbackPolling();
            // Fill the small disconnect/reconnect gap once, without starting a poll loop.
            _ = CompensateAfterResumeAsync();
        }
        else
        {
            EnsureFallbackPolling();
        }
    }

    private async Task OnRoomWsPacketAsync(ChatWsPacket packet, CancellationToken cancellationToken)
    {
        var roomId = RoomId;
        var generation = _loadGeneration;
        var accountId = _authService.CurrentAccount?.Id;
        if (roomId == Guid.Empty || accountId is null || accountId != _roomAccountId)
        {
            return;
        }

        bool IsCurrent() => !IsStaleLoad(generation, roomId, cancellationToken);

        var type = packet.Type?.ToLowerInvariant() ?? string.Empty;
        if (type is "system.e2ee.enabled" or "messages.read" or "message.read" or "messages.typing" or "message.typing")
        {
            await RunOnUiAsync(() =>
            {
                if (!IsCurrent())
                {
                    return;
                }

                switch (type)
                {
                    case "system.e2ee.enabled":
                        _roomEncryptionStateKnown = true;
                        _requiresUnavailableMlsState = true;
                        _mlsReady = false;
                        E2eeStatusText = "MLS E2EE: 服务端已启用，正在同步 Welcome/Commit…";
                        UpdateCanSend();
                        _ = LoadRoomMetaAsync();
                        break;
                    case "messages.read" when packet.Data is { ValueKind: System.Text.Json.JsonValueKind.Object } receiptData:
                        var receipt = receiptData.Deserialize<ChatReadReceipt>(JsonDefaults.Options);
                        if (receipt?.ChatRoomId == roomId && receipt.AccountId != accountId)
                        {
                            var member = Members.FirstOrDefault(x => x.AccountId == receipt.AccountId);
                            ReadReceiptStatusText = member is null ? "有人已读" : $"{member.DisplayName} 已读";
                        }
                        break;
                    case "messages.typing" when packet.Data is { ValueKind: System.Text.Json.JsonValueKind.Object } typingData:
                        ApplyTypingPacket(typingData);
                        break;
                }
            }).WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (type is not (
            "messages.new" or "message.new" or "messages.created" or "message.created"
            or "messages.update" or "messages.updated" or "message.update" or "message.updated"
            or "messages.edit" or "messages.edited"
            or "messages.delete" or "message.delete"))
        {
            return;
        }

        if (!TryReadRealtimeMessage(packet, out var message) || message is null)
        {
            return;
        }

        if (message.ChatRoomId != Guid.Empty && message.ChatRoomId != roomId)
        {
            return;
        }

        message.ChatRoomId = roomId;
        if (packet.TryGetRetraction(out var packetRoomId, out var targetId, out var deletedAt))
        {
            if (!IsCurrent())
            {
                return;
            }

            // The socket handles packets with an explicit room even when no detail page is open.
            if (packetRoomId == Guid.Empty)
            {
                await _cache.RetractRoomMessageAsync(roomId, targetId, deletedAt).ConfigureAwait(false);
            }

            await RunOnUiAsync(() =>
            {
                if (!IsCurrent())
                {
                    return;
                }

                var index = FindMessageIndex(item => item.Message.Id == targetId);
                if (index >= 0)
                {
                    var removed = ChatMessageMapper.RetractedMessage(Messages[index].Message, deletedAt);
                    Messages[index] = new MessageItemViewModel(removed, accountId, _imageLoader);
                }
            }).WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (type is "messages.delete" or "message.delete")
        {
            return;
        }

        if (message.Id == Guid.Empty || !IsCurrent())
        {
            return;
        }

        if (message.GetEncryptionMeta() is not null)
        {
            await HandleEncryptedRealtimeMessageAsync(message, IsCurrent, cancellationToken).ConfigureAwait(false);
            return;
        }

        await RunOnUiWorkAsync(async () =>
        {
            if (IsCurrent() && await AddMessageInternalAsync(message) && IsCurrent())
            {
                IncomingMessageScrollRequested?.Invoke(this, EventArgs.Empty);
            }
        }).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleEncryptedRealtimeMessageAsync(
        SnChatMessage message, Func<bool> isCurrent, CancellationToken cancellationToken)
    {
        var room = _room;
        var writer = _cache.CaptureWriter();
        if (room is null || room.Id != message.ChatRoomId || !isCurrent()) return;
        try
        {
            await _mls.TryDecryptMessageAsync(room, message, cancellationToken, _roomAccountId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!isCurrent())
        {
            return;
        }
        catch (Exception ex) when (ex is MlsClientException or MlsNativeException or SolarApiException)
        {
            System.Diagnostics.Debug.WriteLine($"[Chat] MLS decrypt unavailable: {ex.GetType().Name}");
        }

        await RunOnUiWorkAsync(async () =>
        {
            if (!isCurrent()) return;
            if (await AddMessageInternalAsync(message, persist: writer is not null, expectedWriter: writer)
                && isCurrent())
            {
                IncomingMessageScrollRequested?.Invoke(this, EventArgs.Empty);
            }
        }).ConfigureAwait(false);
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ToggleVoiceRecordAsync()
    {
        if (RoomId == Guid.Empty || IsSendingVoice || RejectPlaintextSendWhenEncrypted())
        {
            return;
        }

        if (!IsRecording)
        {
            try
            {
                await _voiceRecorder.StartAsync().ConfigureAwait(true);
                _voiceLimitStopRequested = 0;
                IsRecording = true;
                RecordingElapsedText = "0:00";
                UpdateCanSend();
                _toast.Show($"正在录音… 最长 {_voiceRecorder.MaxDuration.TotalSeconds:0} 秒");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _toast.Error($"无法开始录音：{ex.Message}（请检查麦克风权限）");
            }

            return;
        }

        // Stop + send
        try
        {
            IsSendingVoice = true;
            IsRecording = false;
            UpdateCanSend();

            using var clip = await _voiceRecorder.StopAsync().ConfigureAwait(true);
            if (clip is null)
            {
                _toast.Show("录音太短或未采集到声音");
                return;
            }

            var sent = await _api.SendVoiceMessageAsync(
                    RoomId,
                    clip.WavStream,
                    clip.FileName,
                    clip.ContentType,
                    clip.DurationMs)
                .ConfigureAwait(true);

            await AddMessageInternalAsync(sent, playSendAnimation: true);
            IsVoiceComposeMode = false;
            _toast.Success($"语音已发送（{clip.DurationMs / 1000.0:0.0}s）");
        }
        catch (OperationCanceledException)
        {
            await _voiceRecorder.CancelAsync().ConfigureAwait(true);
        }
        catch (SolarApiException ex)
        {
            _toast.Error($"发送语音失败：{ex.ApiMessage ?? ex.Message}");
            await _voiceRecorder.CancelAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _toast.Error($"发送语音失败：{ex.Message}");
            await _voiceRecorder.CancelAsync().ConfigureAwait(true);
        }
        finally
        {
            _voiceLimitStopRequested = 0;
            IsSendingVoice = false;
            IsRecording = false;
            RecordingElapsedText = "0:00";
            UpdateCanSend();
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task CancelVoiceRecordAsync()
    {
        if (!IsRecording)
        {
            return;
        }

        try
        {
            await _voiceRecorder.CancelAsync().ConfigureAwait(true);
            _voiceLimitStopRequested = 0;
            IsRecording = false;
            RecordingElapsedText = "0:00";
            UpdateCanSend();
            _toast.Show("已取消录音");
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private void ToggleBotPanel()
    {
        IsBotPanelOpen = !IsBotPanelOpen;
        if (IsBotPanelOpen)
        {
            IsStickerPanelOpen = false;
        }

        if (IsBotPanelOpen && BotCommands.Count == 0)
        {
            _ = LoadBotCommandsAsync();
        }
    }

    [RelayCommand]
    private void ToggleStickerPanel()
    {
        if (IsComposerDrawerOpen && ComposerDrawerTabIndex == 2)
        {
            IsComposerDrawerOpen = false;
            IsStickerPanelOpen = false;
            return;
        }

        IsBotPanelOpen = false;
        IsVoiceComposeMode = false;
        ComposerDrawerTabIndex = 2;
        IsComposerDrawerOpen = true;
    }

    private async Task LoadStickerPacksAsync()
    {
        var epoch = Interlocked.Increment(ref _stickerPackEpoch);
        var generation = _loadGeneration;
        var roomId = RoomId;
        try
        {
            StickerPanelStatus = "加载贴纸包…";
            var ownerships = await _api.GetMyStickerPacksAsync().ConfigureAwait(true);
            if (epoch != Volatile.Read(ref _stickerPackEpoch) || IsStaleLoad(generation, roomId))
            {
                return;
            }

            _stickerPackCache.Clear();
            StickerPacks.Clear();
            StickerGrid.Clear();

            foreach (var o in ownerships)
            {
                if (epoch != Volatile.Read(ref _stickerPackEpoch) || IsStaleLoad(generation, roomId))
                {
                    return;
                }

                var pack = o.Pack;
                if (pack is null || pack.Id == Guid.Empty)
                {
                    if (o.PackId == Guid.Empty)
                    {
                        continue;
                    }

                    pack = new StickerPack { Id = o.PackId, Name = "贴纸包" };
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
                        stickers = await _api.GetStickerPackContentAsync(pack.Id).ConfigureAwait(true);
                    }
                    catch
                    {
                        stickers = [];
                    }

                    if (epoch != Volatile.Read(ref _stickerPackEpoch) || IsStaleLoad(generation, roomId))
                    {
                        return;
                    }
                }

                if (string.IsNullOrWhiteSpace(pack.Prefix) && stickers.Count == 0)
                {
                    continue;
                }

                _stickerPackCache.Add((pack, stickers));
                StickerLookupCache.RememberPack(pack, stickers);
                StickerPacks.Add(new StickerPackTabItem
                {
                    PackId = pack.Id,
                    Title = pack.Name ?? pack.Prefix ?? "贴纸包",
                    Prefix = pack.Prefix ?? string.Empty,
                });
            }

            if (StickerPacks.Count == 0)
            {
                StickerPanelStatus = "暂无贴纸包，请到探索页添加";
                SelectedStickerPackIndex = -1;
                return;
            }

            if (SelectedStickerPackIndex == 0)
            {
                await ShowStickerPackAsync(0).ConfigureAwait(true);
            }
            else
            {
                SelectedStickerPackIndex = 0;
            }
            if (epoch != Volatile.Read(ref _stickerPackEpoch) || IsStaleLoad(generation, roomId))
            {
                return;
            }

            StickerPanelStatus = $"贴纸包 {StickerPacks.Count} 个";
        }
        catch (SolarApiException ex)
        {
            if (epoch != Volatile.Read(ref _stickerPackEpoch) || IsStaleLoad(generation, roomId))
            {
                return;
            }

            StickerPanelStatus = ex.ApiMessage ?? ex.Message;
            _toast.Error("贴纸加载失败");
        }
    }

    partial void OnSelectedStickerPackIndexChanged(int value)
    {
        if (value >= 0 && value < _stickerPackCache.Count)
        {
            _ = ShowStickerPackAsync(value);
        }
    }

    private async Task ShowStickerPackAsync(int index)
    {
        if (index < 0 || index >= _stickerPackCache.Count)
        {
            return;
        }

        var (pack, stickers) = _stickerPackCache[index];
        var items = new List<StickerPickItem>(stickers.Count);
        foreach (var s in stickers.OrderBy(x => x.Order).ThenBy(x => x.Name))
        {
            var fileId = CloudFileUrlHelper.ResolveFileId(s.Image)
                ?? CloudFileUrlHelper.Resolve(s.Image);
            items.Add(new StickerPickItem
            {
                PackPrefix = pack.Prefix ?? string.Empty,
                Slug = s.Slug ?? s.Id.ToString("N")[..8],
                Title = s.Name ?? s.Slug ?? "贴纸",
                Mode = s.Mode,
                ImageFileId = fileId,
            });
            // Thumbs paint via FastWin2DImage.Source = ImageFileId (GPU).
        }

        StickerGrid.ReplaceAll(items);

        await Task.CompletedTask.ConfigureAwait(true);
    }

    /// <summary>
    /// Solian: stickers send as text placeholder <c>:{prefix}+{slug}:</c>.
    /// mode 0 = send immediately as sticker-only; mode 1 = insert into draft as emote.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true, FlowExceptionsToTaskScheduler = true)]
    private async Task SendStickerAsync(StickerPickItem? item)
    {
        if (item is null || RoomId == Guid.Empty || RejectPlaintextSendWhenEncrypted())
        {
            return;
        }

        var prefix = item.PackPrefix?.Trim() ?? string.Empty;
        var slug = item.Slug?.Trim() ?? string.Empty;
        if (prefix.Length == 0 || slug.Length == 0)
        {
            _toast.Show("贴纸数据不完整");
            return;
        }

        var placeholder = $":{prefix}+{slug}:";

        // Emote mode: insert into draft
        if (item.Mode == 1)
        {
            Draft = string.IsNullOrEmpty(Draft) ? placeholder : Draft + placeholder;
            return;
        }

        // Sticker mode: send as message content immediately
        try
        {
            var message = CreateLocalEcho(placeholder, null, null, null, ReplyTarget, RoomId);
            await QueueOutgoingAsync(message, stickerFileId: item.ImageFileId);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void RememberStickerFileId(string placeholder, string fileId)
    {
        if (string.IsNullOrWhiteSpace(placeholder) || string.IsNullOrWhiteSpace(fileId))
        {
            return;
        }

        StickerFileIdCache[placeholder] = fileId;
        var key = placeholder.Trim();
        if (key.StartsWith(':') && key.EndsWith(':') && key.Length > 2)
        {
            StickerFileIdCache[key[1..^1]] = fileId;
        }

        StickerLookupCache.Remember(placeholder, fileId);
        TrimStickerFileIdCacheIfNeeded();
    }

    /// <summary>Drop ~half of entries when over cap (no true LRU; bounds process lifetime growth).</summary>
    private static void TrimStickerFileIdCacheIfNeeded()
    {
        var count = StickerFileIdCache.Count;
        if (count <= MaxStickerCacheEntries)
        {
            return;
        }

        var remove = count - (MaxStickerCacheEntries / 2);
        foreach (var k in StickerFileIdCache.Keys)
        {
            if (remove-- <= 0)
            {
                break;
            }

            StickerFileIdCache.TryRemove(k, out _);
        }
    }

    private static bool TryGetCachedStickerFileId(string placeholder, out string? fileId)
    {
        if (StickerFileIdCache.TryGetValue(placeholder, out fileId))
        {
            return true;
        }

        var key = placeholder.Trim();
        if (key.StartsWith(':') && key.EndsWith(':') && key.Length > 2
            && StickerFileIdCache.TryGetValue(key[1..^1], out fileId))
        {
            return true;
        }

        if (StickerLookupCache.TryGet(placeholder, out var shared))
        {
            fileId = shared.FileId;
            return true;
        }

        fileId = null;
        return false;
    }

    [RelayCommand]
    private void ApplyBotCommand(ChatBotCommandItem? item)
    {
        if (item is null)
        {
            return;
        }

        Draft = item.InsertText;
        IsBotPanelOpen = false;
        Suggestions.Clear();
        HasSuggestions = false;
        SelectedSuggestionIndex = -1;
    }

    [RelayCommand]
    private void ApplySuggestion(ChatSuggestionItem? item)
    {
        if (item is null)
        {
            return;
        }

        ApplyInsertText(item.InsertText, item.Kind);
        Suggestions.Clear();
        HasSuggestions = false;
        SelectedSuggestionIndex = -1;
    }

    /// <summary>Keyboard: move highlight in suggestion list. Returns true if handled.</summary>
    public bool MoveSuggestionSelection(int delta)
    {
        if (!HasSuggestions || Suggestions.Count == 0)
        {
            return false;
        }

        var next = SelectedSuggestionIndex + delta;
        if (SelectedSuggestionIndex < 0)
        {
            next = delta > 0 ? 0 : Suggestions.Count - 1;
        }

        next = Math.Clamp(next, 0, Suggestions.Count - 1);
        SelectedSuggestionIndex = next;
        for (var i = 0; i < Suggestions.Count; i++)
        {
            Suggestions[i].IsSelected = i == next;
        }

        return true;
    }

    /// <summary>Keyboard: Tab/Enter apply highlighted suggestion. Returns true if applied.</summary>
    public bool TryApplySelectedSuggestion()
    {
        if (!HasSuggestions || Suggestions.Count == 0)
        {
            return false;
        }

        var idx = SelectedSuggestionIndex >= 0 ? SelectedSuggestionIndex : 0;
        if (idx >= Suggestions.Count)
        {
            return false;
        }

        ApplySuggestion(Suggestions[idx]);
        return true;
    }

    public bool DismissSuggestions()
    {
        if (!HasSuggestions && !IsBotPanelOpen)
        {
            return false;
        }

        Suggestions.Clear();
        HasSuggestions = false;
        SelectedSuggestionIndex = -1;
        IsBotPanelOpen = false;
        return true;
    }

    private void ApplyInsertText(string insert, string kind)
    {
        var draft = Draft ?? string.Empty;
        var trimmedInsert = insert ?? string.Empty;
        if (trimmedInsert.Length == 0)
        {
            return;
        }

        // Slash command / bot: replace whole draft start token
        if (kind == "bot" || draft.TrimStart().StartsWith('/'))
        {
            // Keep leading spaces if any
            var lead = draft.Length - draft.TrimStart().Length;
            var prefix = lead > 0 ? draft[..lead] : string.Empty;
            Draft = prefix + (trimmedInsert.EndsWith(' ') ? trimmedInsert : trimmedInsert + " ");
            return;
        }

        // @mention: replace the trailing @token
        var at = draft.LastIndexOf('@');
        if (at >= 0 && (at == 0 || char.IsWhiteSpace(draft[at - 1])))
        {
            var after = draft[(at + 1)..];
            if (!after.Contains(' ', StringComparison.Ordinal) && !after.Contains('\n', StringComparison.Ordinal))
            {
                var mention = trimmedInsert.StartsWith('@') ? trimmedInsert : "@" + trimmedInsert.TrimStart('@');
                Draft = draft[..at] + mention + (mention.EndsWith(' ') ? string.Empty : " ");
                return;
            }
        }

        // Default: replace last whitespace-separated token
        var lastSpace = draft.LastIndexOfAny([' ', '\n', '\t']);
        if (lastSpace < 0)
        {
            Draft = trimmedInsert;
        }
        else
        {
            Draft = draft[..(lastSpace + 1)] + trimmedInsert;
        }

        if (!Draft.EndsWith(' ') && kind is "user" or "member" or "mention" or "account")
        {
            Draft += " ";
        }
    }

    private Task LoadBotCommandsAsync()
        => LoadBotCommandsAsync(CancellationToken.None, _loadGeneration, RoomId);

    private async Task LoadBotCommandsAsync(CancellationToken cancellationToken, int generation, Guid roomId)
    {
        if (roomId == Guid.Empty)
        {
            return;
        }

        try
        {
            await RunOnUiAsync(() =>
            {
                if (!IsStaleLoad(generation, roomId, cancellationToken))
                {
                    BotPanelStatusText = "加载机器人命令…";
                }
            }).ConfigureAwait(false);

            var cmds = await _api.GetBotCommandsAsync(roomId, cancellationToken).ConfigureAwait(false);
            if (IsStaleLoad(generation, roomId, cancellationToken))
            {
                return;
            }

            var ordered = cmds
                .OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(c => new ChatBotCommandItem(c))
                .ToList();
            var status = cmds.Count == 0
                ? "此房间暂无机器人命令"
                : $"共 {cmds.Count} 条命令 · 点选插入，或输入 / 筛选";

            await RunOnUiAsync(() =>
            {
                if (IsStaleLoad(generation, roomId, cancellationToken))
                {
                    return;
                }

                _botCommands.Clear();
                _botCommands.AddRange(cmds);
                BotCommands.Clear();
                foreach (var c in ordered)
                {
                    BotCommands.Add(c);
                }

                BotPanelStatusText = status;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // leave room
        }
        catch (Exception ex)
        {
            if (IsStaleLoad(generation, roomId, cancellationToken))
            {
                return;
            }

            var msg = "加载命令失败：" + (ex is SolarApiException se
                ? (se.ApiMessage ?? se.Message)
                : ex.Message);
            await RunOnUiAsync(() =>
            {
                if (!IsStaleLoad(generation, roomId, cancellationToken))
                {
                    BotPanelStatusText = msg;
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task RefreshSuggestionsAsync(string? draft)
    {
        _suggestCts?.Cancel();
        _suggestCts?.Dispose();
        _suggestCts = null;
        var text = ChatDraftCompletion.ActiveToken(draft);
        if (RoomId == Guid.Empty || text is null)
        {
            if (Suggestions.Count != 0) Suggestions.Clear();
            HasSuggestions = false;
            SelectedSuggestionIndex = -1;
            return;
        }

        _suggestCts = new CancellationTokenSource();
        var token = _suggestCts.Token;
        var generation = _loadGeneration;
        var roomId = RoomId;

        try
        {
            await Task.Delay(200, token).ConfigureAwait(true);
            if (IsStaleLoad(generation, roomId, token))
            {
                return;
            }
            if (token.IsCancellationRequested)
            {
                return;
            }

            var list = new List<ChatSuggestionItem>();

            // 1) Slash → local bot command filter
            if (text.StartsWith('/'))
            {
                var q = text[1..];
                // strip after first space for matching command name
                var qName = q.Split(' ', 2)[0];
                foreach (var cmd in _botCommands)
                {
                    if (list.Count == 16) break;
                    var name = (cmd.Name ?? string.Empty).TrimStart('/');
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    if (qName.Length == 0 ||
                        name.StartsWith(qName, StringComparison.OrdinalIgnoreCase) ||
                        name.Contains(qName, StringComparison.OrdinalIgnoreCase) ||
                        (cmd.Usage?.Contains(qName, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (cmd.Description?.Contains(qName, StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        list.Add(new ChatSuggestionItem
                        {
                            Kind = "bot",
                            Title = cmd.DisplayName,
                            Subtitle = cmd.DisplayDetail,
                            InsertText = cmd.DisplayName + " ",
                            Group = cmd.BotKey,
                        });
                    }
                }
            }

            // 2) @ → local members + server
            var mentionQ = text.StartsWith('@') ? text[1..] : null;
            if (mentionQ is not null)
            {
                foreach (var m in Members)
                {
                    if (list.Count == 16) break;
                    var handle = m.Member.Account?.Name
                        ?? m.Member.Username
                        ?? m.DisplayName;
                    if (string.IsNullOrWhiteSpace(handle))
                    {
                        continue;
                    }

                    if (mentionQ.Length == 0 ||
                        handle.Contains(mentionQ, StringComparison.OrdinalIgnoreCase) ||
                        m.DisplayName.Contains(mentionQ, StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(new ChatSuggestionItem
                        {
                            Kind = "member",
                            Title = "@" + handle.TrimStart('@'),
                            Subtitle = m.DisplayName == handle ? "房间成员" : m.DisplayName + " · 房间成员",
                            InsertText = "@" + handle.TrimStart('@'),
                            Group = "本地成员",
                        });
                    }
                }
            }

            if (list.Count < 16 && _room?.Id == roomId
                && ChatDraftCompletion.AllowsRemote(_roomEncryptionStateKnown, _room.EncryptionMode))
            {
                // 3) Server autocomplete (mentions, stickers, …)
                try
                {
                    // API requires minLength 1 content
                    var remote = await _api.AutocompleteChatAsync(roomId, text, token).ConfigureAwait(true);
                    foreach (var ac in remote)
                    {
                        if (list.Count == 16) break;
                        var insert = ac.ResolveInsertText();
                        if (string.IsNullOrWhiteSpace(insert))
                        {
                            continue;
                        }

                        if (list.Any(x => string.Equals(x.InsertText.Trim(), insert.Trim(), StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        var kind = (ac.Type ?? "suggest").ToLowerInvariant();
                        list.Add(new ChatSuggestionItem
                        {
                            Kind = kind,
                            Title = ac.ResolveTitle(),
                            Subtitle = ac.ResolveSubtitle(),
                            InsertText = insert,
                            Group = "服务端",
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    // keep local suggestions
                }
            }

            if (token.IsCancellationRequested || IsStaleLoad(generation, roomId, token))
            {
                return;
            }

            Suggestions.Clear();
            foreach (var s in list.Take(16))
            {
                Suggestions.Add(s);
            }

            HasSuggestions = Suggestions.Count > 0;
            SelectedSuggestionIndex = HasSuggestions ? 0 : -1;
            for (var i = 0; i < Suggestions.Count; i++)
            {
                Suggestions[i].IsSelected = i == 0;
            }

            SuggestionHintText = HasSuggestions
                ? $"↑↓ 选择 · Tab/Enter 填入 · Esc 关闭（{Suggestions.Count}）"
                : "输入 / 命令 · @ 提及 · : 贴纸";
        }
        catch (OperationCanceledException)
        {
            // debounce
        }
    }

    private async Task MarkRoomReadIfNeededAsync()
    {
        var roomId = RoomId;
        var generation = _loadGeneration;
        if (roomId == Guid.Empty || generation != _loadGeneration)
        {
            return;
        }

        int seen;
        do
        {
            seen = _markedReadGeneration;
            if (seen >= generation)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _markedReadGeneration, generation, seen) != seen);

        _ = _ws.TrySendReadReceiptAsync(roomId);
        try
        {
            await _chatList.MarkRoomReadAsync(roomId).ConfigureAwait(true);
        }
        catch
        {
            // local already cleared
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadMoreAsync()
    {
        // Phase 3: local keyset first, then REST offset backfill. First paint / UI trim unchanged.
        if (RoomId == Guid.Empty || IsLoadingMore || IsBusy || !_hasMoreOlder)
        {
            return;
        }

        var roomId = RoomId;
        var generation = _loadGeneration;
        var ct = _loadCts?.Token ?? CancellationToken.None;
        var currentAccountId = _authService.CurrentAccount?.Id;
        var olderThan = _oldestLoaded;
        var boundary = Messages.FirstOrDefault(static item => item.MessageId != Guid.Empty)?.Message;
        var displayed = new HashSet<Guid>(_knownMessageIds);
        var offset = Math.Max(_offset, displayed.Count);
        var operation = Interlocked.Increment(ref _loadMoreOperation);

        try
        {
            IsLoadingMore = true;

            // 1) Local SQLite keyset (ascending page, older than current oldest painted).
            IReadOnlyList<SnChatMessage> localPage = Array.Empty<SnChatMessage>();
            try
            {
                localPage = await _localStore
                    .GetOlderMessagesAsync(roomId, olderThan, PageSize, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ChatDetail] local LoadMore: {ex.Message}");
            }

            if (IsStaleLoad(generation, roomId, ct))
            {
                return;
            }

            // Cover all *unique* locally painted rows. Only fetch the server when
            // SQLite can't fill a page. A short local page can overlap the REST response.
            var ordered = ChatHistoryPage.Older(localPage, boundary, displayed);
            var nextOffset = offset + ordered.Count;
            var more = ordered.Count >= PageSize;
            SolarApiException? apiError = null;
            if (!more)
            {
                var cursor = offset;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    List<SnChatMessage> batch;
                    try
                    {
                        batch = await _api.GetMessagesAsync(roomId.ToString(), cursor, PageSize, ct)
                            .ConfigureAwait(false);
                    }
                    catch (SolarApiException ex)
                    {
                        apiError = ex;
                        more = true;
                        break;
                    }
                    if (IsStaleLoad(generation, roomId, ct)) return;
                    more = batch.Count >= PageSize;
                    if (batch.Count == 0) break;
                    cursor += batch.Count;
                    var before = ordered.Count;
                    ordered = ChatHistoryPage.Older(ordered.Concat(batch), boundary, displayed);
                    nextOffset = Math.Max(cursor, offset + ordered.Count);
                    // A burst of incoming messages may shift the server offset. Consume
                    // overlapping pages here rather than waiting for another scroll gesture.
                    if (!more || ordered.Count > before) break;
                }

                if (ordered.Count != 0 && !IsStaleLoad(generation, roomId, ct))
                    await _cache.UpsertHistoryPageAsync(roomId, ordered).ConfigureAwait(false);
            }

            if (IsStaleLoad(generation, roomId, ct)) return;
            await DecryptMessagesAsync(ordered, ct).ConfigureAwait(false);

            if (IsStaleLoad(generation, roomId, ct))
            {
                return;
            }

            var prepared = await BoundedPriorityWorkQueue.Shared
                .RunAsync(WorkPriority.High, () => MessagePrepPipeline.PrepareBatch(ordered), ct)
                .ConfigureAwait(false);
            if (IsStaleLoad(generation, roomId, ct))
            {
                return;
            }

            var paintedAny = false;
            await RunOnUiAsync(() =>
            {
                if (IsStaleLoad(generation, roomId, ct))
                {
                    return;
                }

                if (_oldestLoaded != olderThan || operation != Volatile.Read(ref _loadMoreOperation)) return;
                var fresh = new List<MessageItemViewModel>(ordered.Count);
                for (var i = 0; i < ordered.Count; i++)
                {
                    var message = ordered[i];
                    if (!_knownMessageIds.Add(message.Id)) continue;
                    ConfirmOutgoingMessage(message);
                    fresh.Add(new MessageItemViewModel(message, currentAccountId, _imageLoader, prepared[i]));
                }

                if (fresh.Count > 0)
                {
                    OlderMessagesInserting?.Invoke(this, EventArgs.Empty);
                    Messages.InsertRange(0, fresh);
                    paintedAny = true;
                    RefreshOldestLoadedCursor();
                    // Phase 5: cap UI — drop newest side so upward history can stay.
                    TrimUiTailIfNeeded();
                }

                _offset = nextOffset;
                _hasMoreOlder = more;
                _hasMore = _hasMoreOlder;
                PersistMessagesToCache();
                if (paintedAny)
                {
                    OlderMessagesLoaded?.Invoke(this, EventArgs.Empty);
                }

                // Only surface API error when we painted nothing (no offline history).
                if (apiError is not null && !paintedAny)
                {
                    ErrorMessage = apiError.ApiMessage ?? apiError.Message;
                }
            }).ConfigureAwait(false);

            if (paintedAny)
            {
                _ = LoadMediaAsync(ct, generation, roomId);
            }
        }
        catch (OperationCanceledException)
        {
            // left room / cancelled
        }
        catch (SolarApiException ex)
        {
            if (!IsStaleLoad(generation, roomId, ct))
            {
                await RunOnUiAsync(() =>
                {
                    if (!IsStaleLoad(generation, roomId, ct))
                    {
                        ErrorMessage = ex.Message;
                    }
                }).ConfigureAwait(false);
            }
        }
        finally
        {
            if (operation == Volatile.Read(ref _loadMoreOperation))
            {
                await RunOnUiAsync(() =>
                {
                    if (operation == Volatile.Read(ref _loadMoreOperation))
                    {
                        IsLoadingMore = false;
                    }
                }).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Sync <see cref="_oldestLoaded"/> from the oldest painted bubble (Messages[0]).</summary>
    private void RefreshOldestLoadedCursor()
    {
        var first = Messages.FirstOrDefault(static row => row.MessageId != Guid.Empty)?.Message;
        _oldestLoaded = first is null ? null : new MessageKeysetCursor(first.RoomSequence, first.Id);
    }

    private void DetachAfter(SnChatMessage boundary)
    {
        _detachedAfter = new MessageKeysetCursor(boundary.RoomSequence, boundary.Id);
        _hasDetachedNewer = true;
    }

    // Local echoes have no durable keyset cursor. Keep them available for retry/ack.
    private void TrimUiTailIfNeeded()
    {
        if (Messages.Count <= MaxUiMessages) return;
        var drop = Math.Max(UiTrimBatch, Messages.Count - MaxUiMessages);
        var boundary = Messages.Count - 1;
        for (; boundary >= 0; boundary--)
        {
            if (Messages[boundary].MessageId == Guid.Empty) continue;
            if (drop-- == 0) break;
        }
        if (boundary < 0)
            boundary = FindMessageIndex(static row => row.MessageId != Guid.Empty);
        if (boundary < 0) return;

        DetachAfter(Messages[boundary].Message);
        for (var i = Messages.Count - 1; i > boundary; i--)
        {
            var id = Messages[i].MessageId;
            if (id == Guid.Empty) continue;
            _knownMessageIds.Remove(id);
            Messages.RemoveAt(i);
        }
    }

    private void TrimUiHeadIfNeeded()
    {
        if (Messages.Count <= MaxUiMessages) return;
        var index = 0;
        while (Messages.Count > MaxUiMessages && index < Messages.Count)
        {
            var item = Messages[index];
            if (item.IsSendFailed || item.ShowPending)
            {
                index++;
                continue;
            }
            _knownMessageIds.Remove(item.MessageId);
            Messages.RemoveAt(index);
        }
        RefreshOldestLoadedCursor();
        _hasMoreOlder = true;
        _hasMore = true;
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task RehydrateDetachedTailAsync()
    {
        if (RoomId == Guid.Empty || !_hasDetachedNewer || _isRehydratingTail)
        {
            return;
        }

        var roomId = RoomId;
        var generation = _loadGeneration;
        var ct = _loadCts?.Token ?? CancellationToken.None;
        var currentAccountId = _authService.CurrentAccount?.Id;
        var after = _detachedAfter;

        _isRehydratingTail = true;
        try
        {
            // Pull enough to catch up; loop while full pages keep coming.
            var safety = 0;
            while (_hasDetachedNewer && safety++ < 20)
            {
                if (IsStaleLoad(generation, roomId, ct))
                {
                    return;
                }

                IReadOnlyList<SnChatMessage> newer;
                try
                {
                    newer = await _localStore
                        .GetNewerMessagesAsync(roomId, after, PageSize, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[ChatDetail] tail rehydrate: {ex.Message}");
                    break;
                }

                if (IsStaleLoad(generation, roomId, ct))
                {
                    return;
                }

                if (newer.Count == 0)
                {
                    await RunOnUiAsync(() =>
                    {
                        if (!IsStaleLoad(generation, roomId, ct))
                        {
                            _hasDetachedNewer = false;
                            _detachedAfter = null;
                        }
                    }).ConfigureAwait(false);
                    break;
                }

                var ordered = NormalizeOrder(newer as List<SnChatMessage> ?? newer.ToList());
                await DecryptMessagesAsync(ordered, ct).ConfigureAwait(false);
                var prepared = await BoundedPriorityWorkQueue.Shared
                    .RunAsync(WorkPriority.High, () => MessagePrepPipeline.PrepareBatch(ordered), ct)
                    .ConfigureAwait(false);

                await RunOnUiAsync(() =>
                {
                    if (IsStaleLoad(generation, roomId, ct))
                    {
                        return;
                    }

                    var items = BuildMessageItems(ordered, prepared, currentAccountId);
                    var fresh = new List<MessageItemViewModel>(items.Count);
                    foreach (var item in items)
                    {
                        var id = item.Message.Id;
                        if (id != Guid.Empty && !_knownMessageIds.Add(id))
                        {
                            continue;
                        }

                        fresh.Add(item);
                    }

                    if (fresh.Count > 0)
                    {
                        Messages.AddRange(fresh);
                        TrimUiHeadIfNeeded();
                    }
                    // Advance even if every row was already delivered by the socket.
                    var last = ordered[^1];
                    after = new MessageKeysetCursor(last.RoomSequence, last.Id);
                    _detachedAfter = after;

                    if (newer.Count < PageSize)
                    {
                        _hasDetachedNewer = false;
                        _detachedAfter = null;
                    }
                }).ConfigureAwait(false);

                if (newer.Count < PageSize)
                {
                    break;
                }
            }

            await RunOnUiAsync(() =>
            {
                if (!IsStaleLoad(generation, roomId, ct) && Messages.Count > 0)
                {
                    ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
                }
            }).ConfigureAwait(false);

            _ = LoadMediaAsync(ct, generation, roomId);
        }
        catch (OperationCanceledException)
        {
            // leave room
        }
        finally
        {
            _isRehydratingTail = false;
        }
    }

    /// <summary>
    /// Called when the user scrolls near the bottom or ScrollToBottom is requested while detached.
    /// </summary>
    public void NotifyNearBottom()
    {
        if (_hasDetachedNewer && RehydrateDetachedTailCommand.CanExecute(null))
        {
            RehydrateDetachedTailCommand.Execute(null);
        }
    }

    [RelayCommand]
    private void ReplyToMessage(MessageItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        // Prefer real server id; empty id (local echo) cannot be replied to.
        if (item.MessageId == Guid.Empty && item.Message.Id == Guid.Empty)
        {
            _toast.Show("该消息尚未同步，稍后再回复");
            return;
        }

        ReplyTarget = item;
        OnPropertyChanged(nameof(HasReplyTarget));
        OnPropertyChanged(nameof(ReplyTargetVisibility));
        OnPropertyChanged(nameof(ReplyBannerText));
    }

    [RelayCommand]
    private void CancelReply()
    {
        ReplyTarget = null;
    }

    private async Task<SendMessageRequest> CreateOutgoingRequestAsync(
        string? text,
        IReadOnlyList<string> attachmentIds,
        Guid? replyId,
        Guid? threadId,
        bool isThreadRoot,
        string clientMessageId,
        string nonce,
        SnChatMessage? sourceMessage = null,
        CancellationToken cancellationToken = default)
    {
        if (_requiresUnavailableMlsState)
        {
            if (!_mlsReady || _room is null)
            {
                throw new MlsClientException("MLS 群组状态尚未就绪。", recoverable: true);
            }

            var outgoing = await _mls.EncryptMessageAsync(_room, text, attachmentIds, replyId,
                cancellationToken: cancellationToken, clientMessageId: clientMessageId).ConfigureAwait(true);
            return ChatOutgoingRequest.Seal(outgoing.Request, threadId, isThreadRoot);
        }

        var request = new SendMessageRequest
        {
            Content = string.IsNullOrWhiteSpace(text) ? null : text,
            ClientMessageId = clientMessageId,
            Nonce = nonce,
            AttachmentsId = attachmentIds.Count == 0 ? null : attachmentIds.ToList(),
            RepliedMessageId = replyId,
            ThreadId = threadId,
            IsThreadRoot = isThreadRoot,
        };

        if (sourceMessage is not null)
        {
            PopulateSendRequestEmbedsFromMessage(sourceMessage, request);
        }

        return request;
    }

    private static string TruncatePreview(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "[消息]";
        }

        var t = text.Trim().Replace('\n', ' ');
        return t.Length <= 48 ? t : t[..48] + "…";
    }

    private async Task ReconcileAfterSendAsync(int generation, Guid roomId)
    {
        var cancellationToken = _loadCts?.Token ?? CancellationToken.None;
        try
        {
            // Coalesce bursts, giving socket acknowledgements time to replace local echoes.
            await Task.Delay(_ws.State == ChatWsConnectionState.Connected ? 300 : 100, cancellationToken);
            await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(true);
            try
            {
                if (IsStaleLoad(generation, roomId, cancellationToken)) return;
                foreach (var row in Messages)
                    if (row.MessageId != Guid.Empty && row.Message.ClientMessageId is { } id)
                        _unconfirmedSends.Remove(id);
                var needsSync = _unconfirmedSends.Count > 0 || _cache.FindPendingRepair(roomId) is not null;
                _unconfirmedSends.Clear();
                _sendSyncScheduled = false;
                if (!needsSync) return;
                await SyncOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _syncGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // The room load that owned this send was cancelled.
        }
        catch
        {
            // Poll loop retries; the echo stays until the server copy arrives.
        }
    }

    /// <summary>Upload local image/video to DysonFS, using chunks for large media.</summary>
    public async Task AttachLocalMediaAsync(Stream stream, string fileName, string contentType, long size)
    {
        var roomId = RoomId;
        var generation = _loadGeneration;
        if (roomId == Guid.Empty)
        {
            return;
        }

        if (_requiresUnavailableMlsState)
        {
            ErrorMessage = "当前 DysonFS C# 上传契约没有 Solian 的 encryptPassword 参数；已阻止在 MLS 房间上传未加密附件。";
            _toast.Error(ErrorMessage);
            return;
        }

        var uploadEpoch = Interlocked.Increment(ref _uploadEpoch);
        bool StillCurrent()
            => uploadEpoch == Volatile.Read(ref _uploadEpoch)
               && !IsStaleLoad(generation, roomId, CancellationToken.None);

        try
        {
            IsUploadingImage = true;
            UploadProgress = 0;
            ErrorMessage = null;
            PendingImageName = fileName;
            PendingImageFileId = null;
            PendingAttachmentMimeType = contentType;

            var progress = new Progress<double>(p =>
            {
                if (StillCurrent())
                {
                    UploadProgress = p;
                }
            });
            const long chunkedUploadThreshold = 5L * 1024 * 1024;
            var file = size >= chunkedUploadThreshold
                ? await _api.UploadFileChunkedAsync(
                    stream, fileName, contentType, size, parentId: null, progress, CancellationToken.None).ConfigureAwait(true)
                : await _api.UploadFileDirectAsync(
                    stream, fileName, contentType, size, parentId: null, progress, CancellationToken.None).ConfigureAwait(true);

            if (!StillCurrent())
            {
                return;
            }

            var id = file.Id ?? CloudFileUrlHelper.ResolveFileId(file);
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new SolarApiException("上传成功但未返回文件 id。");
            }

            var resolvedName = file.Name ?? fileName;
            var resolvedMime = file.MimeType ?? contentType;
            AddOrUpdatePendingAttachment(new ChatPendingAttachmentItem
            {
                FileId = id,
                Name = resolvedName,
                MimeType = resolvedMime,
                Size = file.Size > 0 ? file.Size : size,
                IsCloudLink = false,
            });
            UploadProgress = 1;
            UpdateCanSend();
        }
        catch (SolarApiException ex)
        {
            if (StillCurrent())
            {
                ErrorMessage = ex.Message;
                if (PendingAttachments.Count == 0)
                {
                    ClearPendingImage();
                }
            }
        }
        catch (Exception ex)
        {
            if (StillCurrent())
            {
                ErrorMessage = ex.Message;
                if (PendingAttachments.Count == 0)
                {
                    ClearPendingImage();
                }
            }
        }
        finally
        {
            if (uploadEpoch == Volatile.Read(ref _uploadEpoch))
            {
                IsUploadingImage = false;
                if (!IsStaleLoad(generation, roomId, CancellationToken.None))
                {
                    UpdateCanSend();
                }
            }
        }
    }

    [RelayCommand]
    private void ClearPendingImage()
    {
        if (PendingAttachments.Count > 0)
        {
            PendingAttachments.Clear();
            OnPropertyChanged(nameof(HasPendingAttachments));
            OnPropertyChanged(nameof(PendingAttachmentsVisibility));
            OnPropertyChanged(nameof(AttachmentsTabHeaderText));
        }

        PendingImageName = null;
        PendingImagePath = null;
        PendingImageFileId = null;
        PendingAttachmentMimeType = null;
        UploadProgress = 0;
        UpdateCanSend();
    }

    public void RequestOpenImage(MessageAttachmentViewModel attachment)
        => OpenImageRequested?.Invoke(this, attachment);

    public void StartPolling()
    {
        _realtimeSyncActive = true;
        EnsurePresencePolling();
        if (_ws.State == ChatWsConnectionState.Connected)
        {
            StopFallbackPolling();
            return;
        }

        EnsureFallbackPolling();
    }

    /// <summary>Cancel in-flight message loads when leaving the detail page.</summary>
    public void CancelPendingLoads() => CancelMessageLoad();

    public void StopPolling()
    {
        _realtimeSyncActive = false;
        StopPresencePolling();
        // Leaving conversation → allow notifications for this room again
        if (_messageNotifier.ActiveRoomId == RoomId)
        {
            _messageNotifier.ActiveRoomId = null;
        }

        if (IsRecording)
        {
            _ = _voiceRecorder.CancelAsync();
            IsRecording = false;
        }

        if (IsInCall
            || IsCallConnecting
            || _realtimeCall.IsConnected
            || _realtimeCall.IsConnecting)
        {
            lock (_mediaStopGate)
            {
                if (_mediaStopTask.IsCompleted)
                {
                    _mediaStopTask = HangUpInternalAsync(showToast: false);
                }
            }
        }

        _suggestCts?.Cancel();

        StopFallbackPolling();
    }

    private void EnsurePresencePolling()
    {
        if (!_realtimeSyncActive || RoomId == Guid.Empty || _presenceCts is not null)
        {
            return;
        }

        _presenceCts = new CancellationTokenSource();
        _ = PresencePollingLoopAsync(_presenceCts.Token);
    }

    private void StopPresencePolling()
    {
        var cts = Interlocked.Exchange(ref _presenceCts, null);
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

    private async Task PresencePollingLoopAsync(CancellationToken cancellationToken)
    {
        // Refresh once immediately, then keep the title/member presence current
        // while the detail page remains open.
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await RefreshOnlineStatusAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task RefreshOnlineStatusAsync(CancellationToken cancellationToken)
    {
        var roomId = RoomId;
        if (roomId == Guid.Empty)
        {
            return;
        }

        var online = await _api.GetOnlineMembersAsync(roomId, cancellationToken).ConfigureAwait(false);
        var text = online.OnlineCount > 0 ? $"在线 {online.OnlineCount} 人" : "无人在线";
        if (_room?.Type == ChatRoomType.Direct)
        {
            var me = _authService.CurrentAccount?.Id;
            var peerIds = Members
                .Where(member => me is null || member.AccountId != me.Value)
                .Select(member => member.AccountId)
                .Where(id => id != Guid.Empty)
                .ToHashSet();
            var peerOnline = online.OnlineAccounts is { Count: > 0 }
                && online.OnlineAccounts.Any(account => peerIds.Contains(account.Id));
            text = peerIds.Count == 0
                ? (online.OnlineCount > 0 ? "对方在线" : "对方离线")
                : (peerOnline ? "对方在线" : "对方离线");
        }

        await RunOnUiAsync(() =>
        {
            if (RoomId == roomId && _realtimeSyncActive)
            {
                OnlineStatusText = text;
                UpdatePeerStatusBanner(online.DirectMessageStatus, Members.Select(static m => m.Member));
            }
        }).ConfigureAwait(false);
    }

    private void EnsureFallbackPolling()
    {
        if (!_realtimeSyncActive
            || _ws.State == ChatWsConnectionState.Connected
            || _syncCts is not null)
        {
            return;
        }

        _syncCts = new CancellationTokenSource();
        _ = PollLoopAsync(_syncCts.Token);
    }

    private void StopFallbackPolling()
    {
        if (_syncCts is null)
        {
            return;
        }

        try
        {
            _syncCts.Cancel();
        }
        catch
        {
            // ignore
        }

        _syncCts.Dispose();
        _syncCts = null;
    }

    /// <summary>Window returned to the foreground or WebSocket just recovered.</summary>
    public async Task CompensateAfterResumeAsync()
    {
        if (!_realtimeSyncActive || RoomId == Guid.Empty)
        {
            return;
        }

        if (_ws.State == ChatWsConnectionState.Connected)
        {
            StopFallbackPolling();
        }
        else
        {
            EnsureFallbackPolling();
        }

        try
        {
            await SyncOnceSerializedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // The fallback loop will retry while WebSocket is unavailable.
        }
    }

    private async Task PollLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(SyncInterval, cancellationToken).ConfigureAwait(false);
                await SyncOnceSerializedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // keep polling
            }
        }
    }

    private async Task SyncOnceSerializedAsync(CancellationToken cancellationToken)
    {
        if (!await _syncGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await SyncOnceAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task SyncOnceAsync(CancellationToken cancellationToken = default)
    {
        if (RoomId == Guid.Empty)
        {
            return;
        }

        var roomId = RoomId;
        var generation = _loadGeneration;
        var pendingRepair = _cache.FindPendingRepair(roomId);
        var request = new SyncRequest
        {
            LastSyncTimestamp = pendingRepair.HasValue ? 0 : _lastSyncTimestamp,
            LastSyncMessageId = pendingRepair.HasValue ? null : _lastSyncMessageId,
        };

        var response = await _api.SyncRoomMessagesAsync(roomId.ToString(), request, cancellationToken)
            .ConfigureAwait(false);

        if (IsStaleLoad(generation, roomId, cancellationToken))
        {
            return;
        }

        var incoming = response.Messages?.Select(ChatMessageMapper.NormalizeRetraction).ToList() ?? [];
        var completeResponse = response.Messages is not null && response.TotalCount == incoming.Count;
        if (pendingRepair?.Retractions is { } retractions)
        {
            foreach (var (messageId, deletionTime) in retractions)
            {
                incoming.Add(ChatMessageMapper.RetractedMessage(
                    new SnChatMessage { Id = messageId, ChatRoomId = roomId }, deletionTime));
            }
        }

        // Pure data sort only — BitmapImage/WinRT VMs must be created on the UI thread.
        var ordered = incoming.Count <= 1 ? incoming : NormalizeOrder(incoming);
        await DecryptMessagesAsync(ordered, cancellationToken).ConfigureAwait(false);

        if (IsStaleLoad(generation, roomId, cancellationToken))
        {
            return;
        }

        var prepared = await MessagePrepPipeline
            .PrepareBatchAsync(ordered, WorkPriority.High, cancellationToken)
            .ConfigureAwait(false);
        if (IsStaleLoad(generation, roomId, cancellationToken))
        {
            return;
        }

        await RunOnUiWorkAsync(async () =>
        {
            if (IsStaleLoad(generation, roomId, cancellationToken))
            {
                return;
            }

            var appended = false;
            for (var i = 0; i < ordered.Count; i++)
            {
                appended |= await AddMessageInternalAsync(
                    ordered[i],
                    persist: false,
                    source: ChatMessageSource.Api,
                    precomputed: i < prepared.Length ? prepared[i] : null);
            }
            if (appended)
            {
                IncomingMessageScrollRequested?.Invoke(this, EventArgs.Empty);
            }

            var completedRepair = completeResponse ? pendingRepair : null;
            await _cache.UpsertHistoryPageAsync(roomId, ordered, completedRepair);
            if (IsStaleLoad(generation, roomId, cancellationToken))
            {
                return;
            }

            if (response.CurrentTimestamp is { } serverTs)
            {
                _lastSyncTimestamp = serverTs.ToUnixTimeMilliseconds();
                _cache.UpdateRoomSyncCursor(roomId, _lastSyncTimestamp, _lastSyncMessageId);
            }
            else if (incoming.Count > 0)
            {
                UpdateSyncCursorFromMessages();
            }
        }).ConfigureAwait(false);
    }

    /// <returns>True only for a newly appended row. Acknowledgements and edits never request a scroll.</returns>
    private async Task<bool> AddMessageInternalAsync(
        SnChatMessage message,
        bool playSendAnimation = false,
        bool persist = true,
        IChatAccountWriter? expectedWriter = null,
        ChatMessageSource source = ChatMessageSource.Ws,
        PreparedMessageText? precomputed = null)
    {
        var currentId = _authService.CurrentAccount?.Id;
        var targetRoom = message.ChatRoomId != Guid.Empty ? message.ChatRoomId : RoomId;
        if (currentId != _roomAccountId || targetRoom != RoomId)
        {
            return false;
        }

        // Fast sync inline path for short plain text; offload heavy/code/link/sticker messages
        // off the UI thread BEFORE reconciling indexes so concurrent socket events cannot race.
        PreparedMessageText prepared;
        if (precomputed is { } supplied)
        {
            prepared = supplied;
        }
        else if (MessagePrepPipeline.CanPrepareSynchronously(message))
        {
            prepared = MessagePrepPipeline.PrepareSingle(message);
        }
        else
        {
            prepared = await MessagePrepPipeline
                .PrepareSingleAsync(message, WorkPriority.High)
                .ConfigureAwait(true);

            currentId = _authService.CurrentAccount?.Id;
            if (currentId != _roomAccountId || targetRoom != RoomId)
            {
                return false;
            }
        }

        // Reconcile before constructing a bubble. The socket and a catch-up page often carry
        // the same message, and either can arrive before the HTTP send has returned.
        var known = message.Id != Guid.Empty && _knownMessageIds.Contains(message.Id);
        var index = known ? FindMessageIndex(item => item.MessageId == message.Id) : -1;
        if (index < 0 && message.Id != Guid.Empty && !string.IsNullOrWhiteSpace(message.ClientMessageId))
        {
            index = FindMessageIndex(item => item.MessageId == Guid.Empty
                && ChatMessageReconciliation.HasSameClientMessageId(item.Message, message));
        }

        // Freeze a full history window instead of moving the reader's anchor.
        // Only detach when the local store can supply the missing tail.
        if (index < 0 && !known && !playSendAnimation && !FollowingLatest && !_hasDetachedNewer
            && Messages.Count >= MaxUiMessages && (persist || source == ChatMessageSource.Api) && message.Id != Guid.Empty
            && (expectedWriter ?? _cache.CaptureWriter()) is not null
            && Messages.LastOrDefault(static row => row.MessageId != Guid.Empty)?.Message is { } boundary
            && message.RoomSequence > boundary.RoomSequence)
            DetachAfter(boundary);

        var appended = false;
        if (index >= 0)
        {
            var confirming = Messages[index].MessageId == Guid.Empty && message.Id != Guid.Empty;
            message = await UpdateMessageAtAsync(
                index,
                message,
                source,
                precomputed: prepared,
                precomputedFor: message).ConfigureAwait(true);
            if (confirming) PositionConfirmedEcho(message);
        }
        else if (!known && (!_hasDetachedNewer || playSendAnimation))
        {
            if (message.Id != Guid.Empty) _knownMessageIds.Add(message.Id);
            var item = new MessageItemViewModel(message, currentId, _imageLoader, prepared, playSendAnimation);
            var insertAt = Messages.Count;
            if (message.RoomSequence > 0)
            {
                while (insertAt > 0 && Messages[insertAt - 1].RoomSequence > message.RoomSequence)
                    insertAt--;
            }

            appended = insertAt == Messages.Count;
            Messages.Insert(insertAt, item);
            TrimUiHeadIfNeeded();
            if (playSendAnimation) ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
            if (item.NeedsStickerLookup) QueueStickerLookup();
        }

        // Detached newer rows stay in cache until the reader returns to the live tail.
        ConfirmOutgoingMessage(message);
        if (persist)
        {
            await _cache.UpsertRoomMessageAsync(targetRoom, message, source, expectedWriter);
        }

        return appended;
    }

    // A retry can be acknowledged hundreds of messages after its original echo.
    // Keep its new sequence near the latest rows instead of trimming it as history.
    private void PositionConfirmedEcho(SnChatMessage message)
    {
        var index = FindMessageIndex(item => item.MessageId == message.Id);
        if (index < 0 || message.Id == Guid.Empty) return;
        var destination = index;
        if (message.RoomSequence > 0)
        {
            for (var i = index + 1; i < Messages.Count; i++)
            {
                if (Messages[i].RoomSequence <= 0) continue;
                if (Messages[i].RoomSequence >= message.RoomSequence) break;
                destination = i;
            }
        }
        if (destination != index) Messages.Move(index, destination);
        if (index == 0 || _oldestLoaded is null || destination != index) RefreshOldestLoadedCursor();
        TrimUiHeadIfNeeded();
    }

    private async Task<SnChatMessage> UpdateMessageAtAsync(
        int index,
        SnChatMessage message,
        ChatMessageSource source,
        PreparedMessageText? precomputed = null,
        SnChatMessage? precomputedFor = null,
        CancellationToken cancellationToken = default)
    {
        if ((uint)index >= (uint)Messages.Count)
        {
            return message;
        }

        var existing = Messages[index];
        var current = existing.Message;
        var merged = ChatMessageMapper.MergeExistingMessage(current, message, source);
        if (ReferenceEquals(merged, current)) return current;

        if (merged.Id != Guid.Empty) _knownMessageIds.Add(merged.Id);
        var accountId = _authService.CurrentAccount?.Id;
        if (!existing.TryApplyUpdate(merged, accountId))
        {
            // A real edit, retraction or changed attachment only invalidates this one row.
            PreparedMessageText prepared;
            if (precomputed is { } supplied
                && precomputedFor is not null
                && MessagePrepPipeline.MatchesPreparedSource(precomputedFor, merged))
            {
                prepared = supplied;
            }
            else if (MessagePrepPipeline.CanPrepareSynchronously(merged))
            {
                prepared = MessagePrepPipeline.PrepareSingle(merged);
            }
            else
            {
                var targetRoom = RoomId;
                prepared = await MessagePrepPipeline
                    .PrepareSingleAsync(merged, WorkPriority.High, cancellationToken)
                    .ConfigureAwait(true);

                accountId = _authService.CurrentAccount?.Id;
                if (accountId != _roomAccountId || targetRoom != RoomId)
                {
                    return merged;
                }

                // Re-locate the target row after yielding off the UI thread.
                if ((uint)index >= (uint)Messages.Count || !ReferenceEquals(Messages[index], existing))
                {
                    index = FindMessageIndex(item => ReferenceEquals(item, existing)
                        || (merged.Id != Guid.Empty && item.MessageId == merged.Id));
                    if (index < 0)
                    {
                        return merged;
                    }

                    existing = Messages[index];
                }
            }

            var replacement = new MessageItemViewModel(
                merged,
                accountId,
                _imageLoader,
                prepared,
                existing.TakePendingSendAnimation());
            replacement.CopyResolvedStickersFrom(existing);
            Messages[index] = replacement;
            if (replacement.NeedsStickerLookup) QueueStickerLookup();
        }

        return merged;
    }

    private static bool TryReadRealtimeMessage(ChatWsPacket packet, out SnChatMessage? message)
    {
        message = null;
        if (packet.Data is not { } data || data.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return false;
        }

        try
        {
            message = data.Deserialize<SnChatMessage>(JsonDefaults.Options);
            return message is not null;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private void UpdateSyncCursorFromMessages()
    {
        if (Messages.Count == 0)
        {
            return;
        }

        var last = Messages[^1].Message;
        _lastSyncMessageId = last.Id == Guid.Empty ? null : last.Id;
        if (last.CreatedAt is { } created)
        {
            _lastSyncTimestamp = created.ToUnixTimeMilliseconds();
        }
        else if (last.RoomSequence > _lastSyncTimestamp)
        {
            _lastSyncTimestamp = last.RoomSequence;
        }

        _cache.UpdateRoomSyncCursor(RoomId, _lastSyncTimestamp, _lastSyncMessageId);
    }

    private async Task<bool> TryPaintMessagesFromCacheAsync(
        Guid roomId,
        int generation,
        CancellationToken cancellationToken,
        Guid? currentAccountId)
    {
        if (!_cache.TryGetRoomMessages(roomId, out var entry) || entry.Messages.Count == 0)
        {
            return false;
        }

        // Never dump the entire historical cache onto the UI — slice one page without LINQ.
        var source = entry.Messages;
        var start = Math.Max(0, source.Count - PageSize);
        var count = source.Count - start;
        IReadOnlyList<SnChatMessage> window;
        if (start == 0)
        {
            window = source;
        }
        else
        {
            var slice = new SnChatMessage[count];
            for (var i = 0; i < count; i++)
            {
                slice[i] = source[start + i];
            }

            window = slice;
        }

        var prepared = await MessagePrepPipeline
            .PrepareBatchAsync(window, WorkPriority.High, cancellationToken)
            .ConfigureAwait(false);
        if (IsStaleLoad(generation, roomId, cancellationToken))
        {
            return false;
        }

        var painted = false;
        await RunOnUiAsync(() =>
        {
            if (IsStaleLoad(generation, roomId, cancellationToken))
            {
                return;
            }

            var items = BuildMessageItems(window, prepared, currentAccountId);
            ApplyMessagePage(
                items,
                paintedCount: window.Count,
                hasMore: entry.HasMore || source.Count > PageSize,
                replace: true);

            // Only the painted tail is covered. An older window's offset would skip history.
            _offset = window.Count;
            _lastSyncTimestamp = entry.LastSyncTimestamp;
            _lastSyncMessageId = entry.LastSyncMessageId;
            painted = true;
        }).ConfigureAwait(false);

        return painted;
    }

    /// <summary>
    /// Must run on the UI thread: binds precomputed <see cref="PreparedMessageText"/>
    /// payloads into lightweight <see cref="MessageItemViewModel"/> rows.
    /// </summary>
    private List<MessageItemViewModel> BuildMessageItems(
        IReadOnlyList<SnChatMessage> messages,
        PreparedMessageText[] prepared,
        Guid? currentAccountId)
    {
        var items = new List<MessageItemViewModel>(messages.Count);
        var loader = _imageLoader;
        for (var i = 0; i < messages.Count; i++)
        {
            ConfirmOutgoingMessage(messages[i]);
            items.Add(new MessageItemViewModel(messages[i], currentAccountId, loader, prepared[i]));
        }

        return items;
    }

    /// <summary>Apply a prepared page of messages with a single collection Reset.</summary>
    private void ApplyMessagePage(
        IReadOnlyList<MessageItemViewModel> items,
        int paintedCount,
        bool hasMore,
        bool replace)
    {
        _knownMessageIds.Clear();
        foreach (var item in items)
        {
            if (item.Message.Id != Guid.Empty)
            {
                _knownMessageIds.Add(item.Message.Id);
            }
        }

        if (replace)
        {
            Messages.ReplaceAll(items);
        }
        else
        {
            Messages.AddRange(items);
        }

        RestoreOutgoingMessages();
        _offset = paintedCount;
        _hasMore = hasMore;
        _hasMoreOlder = hasMore;
        TrimUiHeadIfNeeded();
        UpdateSyncCursorFromMessages();
        RefreshOldestLoadedCursor();
    }

    private int FindMessageIndex(Func<MessageItemViewModel, bool> match)
    {
        for (var i = 0; i < Messages.Count; i++)
        {
            if (match(Messages[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static async Task RunOnUiWorkAsync(Func<Task> work)
    {
        Task? pending = null;
        await RunOnUiAsync(() => pending = work()).ConfigureAwait(false);
        await pending!.ConfigureAwait(false);
    }

    private static Task RunOnUiAsync(
        Action action,
        Microsoft.UI.Dispatching.DispatcherQueuePriority priority =
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal)
    {
        var dq = App.DispatcherQueue;
        if (dq is null || dq.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dq.TryEnqueue(priority, () =>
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

    /// <summary>
    /// Phase 7: refresh L1 window only (no full-list SQLite dual-write).
    /// Rows already dual-written via <see cref="IChatDataCache.UpsertRoomMessageAsync"/>.
    /// </summary>
    private void PersistMessagesToCache()
    {
        if (_hasDetachedNewer || RoomId == Guid.Empty)
        {
            return;
        }

        var list = new List<SnChatMessage>(Messages.Count);
        for (var i = 0; i < Messages.Count; i++)
        {
            list.Add(Messages[i].Message);
        }
        // L1 snapshot for instant re-entry; SQLite is updated incrementally elsewhere.
        _cache.SetRoomMessages(
            RoomId,
            list,
            _lastSyncTimestamp,
            _lastSyncMessageId,
            _hasMore,
            _offset);
    }

    private int _mediaEpoch;

    private bool _stickerLookupQueued;

    // Called on the UI thread. Batch all new placeholders in a sync page into one lookup.
    private void QueueStickerLookup()
    {
        if (_stickerLookupQueued) return;
        var generation = _loadGeneration;
        var roomId = RoomId;
        var ct = _loadCts?.Token ?? CancellationToken.None;
        var epoch = Volatile.Read(ref _mediaEpoch);
        _stickerLookupQueued = App.DispatcherQueue.TryEnqueue(() =>
        {
            _stickerLookupQueued = false;
            if (epoch == Volatile.Read(ref _mediaEpoch) && !IsStaleLoad(generation, roomId, ct))
                _ = LoadMediaAsync(ct, generation, roomId);
        });
    }

    /// <summary>
    /// Resolve sticker placeholders → file ids. Bitmap paint is owned by <c>FastWin2DImage</c>
    /// (GPU lease, viewport cancel, Unloaded release). A newer room replaces an in-flight load
    /// instead of being dropped by a single-flight flag.
    /// </summary>
    private Task LoadMediaAsync(CancellationToken cancellationToken, int generation, Guid roomId)
        => LoadMediaCoreAsync(
            cancellationToken,
            generation,
            roomId,
            Interlocked.Increment(ref _mediaEpoch));

    private async Task LoadMediaCoreAsync(
        CancellationToken cancellationToken,
        int generation,
        Guid roomId,
        int epoch)
    {
        if (epoch != Volatile.Read(ref _mediaEpoch) || IsStaleLoad(generation, roomId, cancellationToken))
        {
            return;
        }

        try
        {
            await ResolveStickerFileIdsAsync(cancellationToken, generation, roomId, epoch).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // leave room
        }
    }

    private async Task DecryptMessagesAsync(IEnumerable<SnChatMessage> messages, CancellationToken cancellationToken)
    {
        var room = _room;
        var accountId = _roomAccountId;
        if (room?.EncryptionMode != ChatRoomEncryptionMode.Mls || !_mlsReady || accountId is null) return;

        List<SnChatMessage>? encrypted = null;
        foreach (var message in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (message.GetEncryptionMeta() is null) continue;
            encrypted ??= [];
            encrypted.Add(message);
        }

        if (encrypted is null || encrypted.Count == 0) return;

        try
        {
            await _mls.TryDecryptMessagesBatchAsync(room, encrypted, cancellationToken, accountId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MlsClientException or MlsNativeException or SolarApiException)
        {
            System.Diagnostics.Debug.WriteLine($"[Chat] MLS batch decrypt unavailable: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Fill sticker slots with DysonFS file ids from cache / owned packs / API batch lookup.
    /// </summary>
    private Task ResolveStickerFileIdsAsync()
        => ResolveStickerFileIdsAsync(CancellationToken.None, _loadGeneration, RoomId, Volatile.Read(ref _mediaEpoch));

    private bool IsCurrentMedia(int epoch, int generation, Guid roomId, CancellationToken cancellationToken)
        => epoch == Volatile.Read(ref _mediaEpoch)
           && !IsStaleLoad(generation, roomId, cancellationToken);

    private async Task ResolveStickerFileIdsAsync(
        CancellationToken cancellationToken,
        int generation,
        Guid roomId,
        int epoch)
    {
        if (!IsCurrentMedia(epoch, generation, roomId, cancellationToken))
        {
            return;
        }

        var pending = new List<(MessageItemViewModel Msg, string Placeholder)>();
        await RunOnUiAsync(() =>
        {
            if (!IsCurrentMedia(epoch, generation, roomId, cancellationToken))
            {
                return;
            }

            for (var i = 0; i < Messages.Count; i++)
            {
                var msg = Messages[i];
                if (msg.StickerPlaceholders.Count == 0)
                {
                    continue;
                }

                var large = msg.IsStickerOnly || msg.StickerPlaceholders.Count <= 1;
                foreach (var ph in msg.StickerPlaceholders)
                {
                    // Already have a slot with a file id
                    var existing = msg.Stickers.FirstOrDefault(s =>
                        string.Equals(s.Placeholder, ph, StringComparison.OrdinalIgnoreCase));
                    if (existing is { FileId: { Length: > 0 } })
                    {
                        continue;
                    }

                    // Session / local pack cache
                    if (TryGetCachedStickerFileId(ph, out var cached) && !string.IsNullOrWhiteSpace(cached))
                    {
                        msg.EnsureStickerSlot(ph, cached, large);
                        continue;
                    }

                    var fromPack = TryResolveFromOwnedPacks(ph);
                    if (!string.IsNullOrWhiteSpace(fromPack))
                    {
                        RememberStickerFileId(ph, fromPack!);
                        msg.EnsureStickerSlot(ph, fromPack, large);
                        continue;
                    }

                    msg.EnsureStickerSlot(ph, fileId: null, large);
                    pending.Add((msg, ph));
                }
            }
        }).ConfigureAwait(false);

        if (pending.Count == 0 || !IsCurrentMedia(epoch, generation, roomId, cancellationToken))
        {
            return;
        }

        try
        {
            var placeholders = pending.Select(p => p.Placeholder).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var hits = await _api.LookupStickersBatchAsync(placeholders, cancellationToken).ConfigureAwait(false);
            if (!IsCurrentMedia(epoch, generation, roomId, cancellationToken))
            {
                return;
            }

            await RunOnUiAsync(() =>
            {
                if (!IsCurrentMedia(epoch, generation, roomId, cancellationToken))
                {
                    return;
                }

                foreach (var hit in hits)
                {
                    if (hit.Sticker is null)
                    {
                        continue;
                    }

                    var fileId = CloudFileUrlHelper.ResolveFileId(hit.Sticker.Image)
                        ?? CloudFileUrlHelper.Resolve(hit.Sticker.Image);
                    if (string.IsNullOrWhiteSpace(fileId))
                    {
                        continue;
                    }

                    // Match keys: returned placeholder, resource_identifier, or normalized form
                    var keySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    void AddKey(string? k)
                    {
                        if (string.IsNullOrWhiteSpace(k))
                        {
                            return;
                        }

                        keySet.Add(k);
                        keySet.Add(NormalizeStickerKey(k));
                        if (!k.StartsWith(':'))
                        {
                            keySet.Add($":{NormalizeStickerKey(k)}:");
                        }
                    }

                    AddKey(hit.Placeholder);
                    AddKey(hit.Sticker.ResourceIdentifier);

                    foreach (var key in keySet)
                    {
                        RememberStickerFileId(key, fileId);
                    }

                    foreach (var (msg, ph) in pending)
                    {
                        var nk = NormalizeStickerKey(ph);
                        if (!keySet.Contains(ph) && !keySet.Contains(nk))
                        {
                            continue;
                        }

                        RememberStickerFileId(ph, fileId);
                        msg.EnsureStickerSlot(ph, fileId, msg.IsStickerOnly || msg.StickerPlaceholders.Count <= 1);
                    }
                }
            }).ConfigureAwait(false);

            // Any remaining: single lookup (batch may omit unmatched)
            foreach (var (msg, ph) in pending)
            {
                if (!IsCurrentMedia(epoch, generation, roomId, cancellationToken))
                {
                    return;
                }

                var needsLookup = false;
                await RunOnUiAsync(() =>
                {
                    if (!IsCurrentMedia(epoch, generation, roomId, cancellationToken))
                    {
                        return;
                    }

                    var slot = msg.Stickers.FirstOrDefault(s =>
                        string.Equals(s.Placeholder, ph, StringComparison.OrdinalIgnoreCase));
                    if (slot is { FileId: { Length: > 0 } })
                    {
                        return;
                    }

                    if (TryGetCachedStickerFileId(ph, out var cached2) && !string.IsNullOrWhiteSpace(cached2))
                    {
                        msg.EnsureStickerSlot(ph, cached2, msg.IsStickerOnly);
                        return;
                    }

                    needsLookup = true;
                }).ConfigureAwait(false);

                if (!needsLookup)
                {
                    continue;
                }

                var sticker = await _api.LookupStickerAsync(ph, cancellationToken).ConfigureAwait(false);
                if (sticker is null || !IsCurrentMedia(epoch, generation, roomId, cancellationToken))
                {
                    continue;
                }

                var fileId = CloudFileUrlHelper.ResolveFileId(sticker.Image)
                    ?? CloudFileUrlHelper.Resolve(sticker.Image);
                if (string.IsNullOrWhiteSpace(fileId))
                {
                    continue;
                }

                RememberStickerFileId(ph, fileId);
                await RunOnUiAsync(() =>
                {
                    if (IsCurrentMedia(epoch, generation, roomId, cancellationToken))
                    {
                        msg.EnsureStickerSlot(ph, fileId, msg.IsStickerOnly || msg.StickerPlaceholders.Count <= 1);
                    }
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // leave room
        }
        catch
        {
            // Stickers stay as blank slots; raw placeholder already stripped from text.
        }
    }

    private string? TryResolveFromOwnedPacks(string placeholder)
    {
        var key = NormalizeStickerKey(placeholder);
        var plus = key.IndexOf('+');
        if (plus <= 0 || plus >= key.Length - 1)
        {
            return null;
        }

        var prefix = key[..plus];
        var slug = key[(plus + 1)..];

        foreach (var (pack, stickers) in _stickerPackCache)
        {
            if (!string.Equals(pack.Prefix, prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var s in stickers)
            {
                if (!string.Equals(s.Slug, slug, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return CloudFileUrlHelper.ResolveFileId(s.Image)
                    ?? CloudFileUrlHelper.Resolve(s.Image);
            }
        }

        return null;
    }

    private static string NormalizeStickerKey(string placeholder)
    {
        var key = placeholder.Trim();
        if (key.StartsWith(':') && key.EndsWith(':') && key.Length > 2)
        {
            key = key[1..^1];
        }

        return key;
    }

    private static List<SnChatMessage> NormalizeOrder(List<SnChatMessage> batch)
    {
        if (batch.Count <= 1)
        {
            return batch;
        }

        var first = batch[0];
        var last = batch[^1];

        var firstKey = first.RoomSequence != 0
            ? first.RoomSequence
            : first.CreatedAt?.ToUnixTimeMilliseconds() ?? 0;
        var lastKey = last.RoomSequence != 0
            ? last.RoomSequence
            : last.CreatedAt?.ToUnixTimeMilliseconds() ?? 0;

        if (firstKey > lastKey)
        {
            batch.Reverse();
            return batch;
        }

        var hasSequence = false;
        for (var i = 0; i < batch.Count; i++)
        {
            if (batch[i].RoomSequence != 0)
            {
                hasSequence = true;
                break;
            }
        }

        // Fast path: SQLite/API pages are typically already in ascending order — avoid any sort work.
        var sorted = true;
        if (hasSequence)
        {
            for (var i = 1; i < batch.Count; i++)
            {
                var cmp = CompareBySequenceThenCreatedAt(batch[i - 1], batch[i]);
                if (cmp > 0)
                {
                    sorted = false;
                    break;
                }
            }

            if (!sorted)
            {
                batch.Sort(CompareBySequenceThenCreatedAt);
            }
        }
        else
        {
            for (var i = 1; i < batch.Count; i++)
            {
                if (Nullable.Compare(batch[i - 1].CreatedAt, batch[i].CreatedAt) > 0)
                {
                    sorted = false;
                    break;
                }
            }

            if (!sorted)
            {
                batch.Sort(static (a, b) => Nullable.Compare(a.CreatedAt, b.CreatedAt));
            }
        }

        return batch;
    }

    private static int CompareBySequenceThenCreatedAt(SnChatMessage a, SnChatMessage b)
    {
        var seqCmp = a.RoomSequence.CompareTo(b.RoomSequence);
        return seqCmp != 0 ? seqCmp : Nullable.Compare(a.CreatedAt, b.CreatedAt);
    }
}

/// <summary>Bot command row for the room command panel.</summary>
public sealed class ChatBotCommandItem
{
    public ChatBotCommandItem(ChatBotCommand command)
    {
        Command = command;
        Title = command.DisplayName;
        Subtitle = command.DisplayDetail;
        InsertText = command.DisplayName + " ";
    }

    public ChatBotCommand Command { get; }

    public string Title { get; }

    public string Subtitle { get; }

    public string InsertText { get; }
}

/// <summary>Pack tab in sticker picker.</summary>
public sealed class StickerPackTabItem
{
    public Guid PackId { get; init; }

    public string Title { get; init; } = string.Empty;

    public string Prefix { get; init; } = string.Empty;
}

/// <summary>Sticker cell — send as <c>:{prefix}+{slug}:</c>.</summary>
public partial class StickerPickItem : ObservableObject
{
    public string PackPrefix { get; init; } = string.Empty;

    public string Slug { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    /// <summary>0 = sticker (send alone), 1 = emote (insert into draft).</summary>
    public int Mode { get; init; }

    public string? ImageFileId { get; init; }

    [ObservableProperty]
    public partial BitmapImage? Image { get; set; }
}
