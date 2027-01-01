using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using SolarWin.Data;
using SolarWin.Helpers;
using SolarWin.Services;

namespace SolarWin.ViewModels;

/// <summary>
/// User-configured OpenAI-compatible AI chat: no default model, SSE streaming, optional 1M context.
/// With the local-chat switch on, the model may also call read-only local tools; quick actions
/// (summary / translate) send a prepared local transcript instead. Nothing local is read while
/// the switch is off.
/// </summary>
public partial class AiViewModel : ObservableObject
{
    /// <summary>Session caps — singleton VM lives for the whole process; text is cheap but unbounded isn't.</summary>
    private const int MaxHistoryTurns = 160;
    private const int MaxBubbles = 160;
    private const string ConversationCachePrefix = "ai_conversation_v1_";
    private static readonly TimeSpan ConversationCacheTtl = TimeSpan.FromDays(7);

    private readonly AiToolOrchestrator _orchestrator;
    private readonly IRoomLocalStore _rooms;
    private readonly IChatLocalStore _messages;
    private readonly IAuthService _auth;
    private readonly IToastService _toast;
    private CancellationTokenSource? _sendCts;
    private readonly List<AiChatTurn> _history = [];
    private int _chatGeneration;
    private int _accountGeneration;
    private int _roomsLoadGeneration;
    private Guid? _boundAccountId;
    private bool _hasBoundAccount;
    private AiQuickActionRequest? _queuedAction;

    public AiViewModel(
        AiToolOrchestrator orchestrator,
        IRoomLocalStore rooms,
        IChatLocalStore messages,
        IAuthService auth,
        IToastService toast)
    {
        _orchestrator = orchestrator;
        _rooms = rooms;
        _messages = messages;
        _auth = auth;
        _toast = toast;
        LoadSettingsFromStore();
        auth.AuthenticationStateChanged += (_, _) => OnAuthenticationChanged();
    }

    public ObservableCollection<AiBubbleItem> Messages { get; } = [];

    /// <summary>Local conversations offered by the quick-action picker.</summary>
    public ObservableCollection<AiRoomOption> Rooms { get; } = [];

    public IReadOnlyList<string> EffortLabels { get; } = (string[])
    [
        "关闭（不传参数）",
        "低 (low)",
        "中 (medium)",
        "高 (high)",
    ];

    public IReadOnlyList<int> MessageCountOptions { get; } = (int[])[20, 50, 100];

    private static readonly string?[] EffortValues = [null, "low", "medium", "high"];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(SummarizeRoomCommand))]
    [NotifyCanExecuteChangedFor(nameof(TranslateRoomCommand))]
    public partial string ApiUrl { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(SummarizeRoomCommand))]
    [NotifyCanExecuteChangedFor(nameof(TranslateRoomCommand))]
    public partial string ApiKey { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(SummarizeRoomCommand))]
    [NotifyCanExecuteChangedFor(nameof(TranslateRoomCommand))]
    public partial string ModelName { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string Draft { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int SelectedEffortIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Context1MLabel))]
    public partial bool Use1MContext { get; set; }

    public string Context1MLabel => Use1MContext ? "1M 上下文 · 开" : "1M 上下文";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsVisibility))]
    public partial bool IsSettingsExpanded { get; set; } = true;

    public Visibility SettingsVisibility =>
        IsSettingsExpanded ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(SummarizeRoomCommand))]
    [NotifyCanExecuteChangedFor(nameof(TranslateRoomCommand))]
    [NotifyPropertyChangedFor(nameof(CancelVisibility))]
    public partial bool IsSending { get; set; }

    public Visibility CancelVisibility =>
        IsSending ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    public partial string StatusText { get; set; } = "请配置 API URL、Key 与模型名称";

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    /// <summary>Privacy switch: may the AI read local chat history? Off by default.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LocalChatStatusText))]
    [NotifyPropertyChangedFor(nameof(CanUseLocalChat))]
    [NotifyCanExecuteChangedFor(nameof(SummarizeRoomCommand))]
    [NotifyCanExecuteChangedFor(nameof(TranslateRoomCommand))]
    public partial bool AllowLocalChat { get; set; }

    public bool CanUseLocalChat => AiLocalChatPolicy.CanExposeLocalChat(AllowLocalChat, _auth.IsAuthenticated);

    public string LocalChatStatusText => AiLocalChatPolicy.DescribeStatus(AllowLocalChat, _auth.IsAuthenticated);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SummarizeRoomCommand))]
    [NotifyCanExecuteChangedFor(nameof(TranslateRoomCommand))]
    public partial int SelectedRoomIndex { get; set; } = -1;

    public AiRoomOption? SelectedRoom =>
        SelectedRoomIndex >= 0 && SelectedRoomIndex < Rooms.Count ? Rooms[SelectedRoomIndex] : null;

    [ObservableProperty]
    public partial int SelectedCountIndex { get; set; } = 1;

    public int MessageCount =>
        MessageCountOptions[Math.Clamp(SelectedCountIndex, 0, MessageCountOptions.Count - 1)];

    [ObservableProperty]
    public partial string TargetLanguage { get; set; } = "中文";

    public bool CanSend =>
        !IsSending
        && !string.IsNullOrWhiteSpace(Draft)
        && !string.IsNullOrWhiteSpace(ApiUrl)
        && !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ModelName);

    private bool HasApiConfig =>
        !string.IsNullOrWhiteSpace(ApiUrl)
        && !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ModelName);

    private bool CanRunRoomAction => CanUseLocalChat && !IsSending && SelectedRoom is not null && HasApiConfig;

    partial void OnDraftChanged(string value) => SendCommand.NotifyCanExecuteChanged();

    partial void OnApiUrlChanged(string value) => SendCommand.NotifyCanExecuteChanged();

    partial void OnApiKeyChanged(string value) => SendCommand.NotifyCanExecuteChanged();

    partial void OnModelNameChanged(string value) => SendCommand.NotifyCanExecuteChanged();

    partial void OnSelectedEffortIndexChanged(int value)
    {
        AppSettings.AiReasoningEffort = ResolveEffort() ?? string.Empty;
    }

    partial void OnUse1MContextChanged(bool value)
    {
        AppSettings.AiUse1MContext = value;
        StatusText = value
            ? "已开启 1M 上下文（保留完整历史，适合长上下文模型）"
            : "已关闭 1M 上下文（默认会裁剪过长历史）";
    }

    partial void OnAllowLocalChatChanged(bool value)
    {
        AppSettings.AiAllowLocalChatAccess = value;
        StatusText = value
            ? "已开启本地聊天记录访问（只读检索，不发送未解密内容）"
            : "已关闭本地聊天记录访问（AI 不会读取本机聊天记录）";

        if (value)
        {
            _ = RefreshRoomsAsync();
        }
        else
        {
            Rooms.Clear();
            SelectedRoomIndex = -1;
        }
    }

    public void BindAccount(Guid? accountId)
    {
        var effectiveAccountId = _auth.IsAuthenticated ? accountId : accountId;
        if (_hasBoundAccount && _boundAccountId == effectiveAccountId)
        {
            RefreshAuthDependentUi();
            return;
        }

        var previousAccountId = _hasBoundAccount ? _boundAccountId : null;
        var accountGen = Interlocked.Increment(ref _accountGeneration);
        var chatGen = Interlocked.Increment(ref _chatGeneration);
        Interlocked.Increment(ref _roomsLoadGeneration);
        CancelSendInternal();

        void ApplyAccountSwitch()
        {
            if (accountGen != Volatile.Read(ref _accountGeneration))
            {
                return;
            }

            if (previousAccountId is { } prevId && prevId != Guid.Empty && !IsSending && _history.Count > 0)
            {
                SaveConversationSnapshot(prevId);
            }

            _boundAccountId = effectiveAccountId;
            _hasBoundAccount = true;
            _queuedAction = null;
            IsSending = false;
            Draft = string.Empty;
            _history.Clear();
            Messages.Clear();
            Rooms.Clear();
            SelectedRoomIndex = -1;
            ErrorMessage = null;
            StatusText = HasApiConfig
                ? $"模型 {ModelName} · 就绪{(Use1MContext ? " · 1M 上下文" : string.Empty)} · 流式"
                : "请填写 API URL、Key 与模型名称（无默认模型）";

            RefreshAuthDependentUi();

            if (effectiveAccountId is { } nextId && nextId != Guid.Empty)
            {
                _ = RestoreConversationForAccountAsync(nextId, accountGen, chatGen);
                if (CanUseLocalChat)
                {
                    _ = RefreshRoomsAsync();
                }
            }
        }

        if (App.DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(ApplyAccountSwitch);
        }
        else
        {
            ApplyAccountSwitch();
        }
    }

    private void RefreshAuthDependentUi()
    {
        OnPropertyChanged(nameof(CanUseLocalChat));
        OnPropertyChanged(nameof(LocalChatStatusText));
        SendCommand.NotifyCanExecuteChanged();
        SummarizeRoomCommand.NotifyCanExecuteChanged();
        TranslateRoomCommand.NotifyCanExecuteChanged();
    }

    private void OnAuthenticationChanged()
    {
        var nextAccount = _auth.IsAuthenticated ? _auth.CurrentAccount?.Id : null;
        if (!_hasBoundAccount || _boundAccountId != nextAccount)
        {
            BindAccount(nextAccount);
            return;
        }

        RefreshAuthDependentUi();
        if (!_auth.IsAuthenticated)
        {
            Rooms.Clear();
            SelectedRoomIndex = -1;
            return;
        }

        if (CanUseLocalChat)
        {
            _ = RefreshRoomsAsync();
        }
    }

    private static string? ConversationCacheKey(Guid? accountId)
        => accountId is { } id && id != Guid.Empty
            ? ConversationCachePrefix + id.ToString("N")
            : null;

    private void SaveConversationSnapshot(Guid? accountId)
    {
        if (ConversationCacheKey(accountId) is not { } key)
        {
            return;
        }

        if (_history.Count == 0 && Messages.Count == 0)
        {
            OfflineCache.Remove(key);
            return;
        }

        var snapshot = new PersistedAiConversation
        {
            History = _history.TakeLast(MaxHistoryTurns).ToArray(),
            Bubbles = Messages
                .TakeLast(MaxBubbles)
                .Select(static b => new PersistedAiBubble
                {
                    IsUser = b.IsUser,
                    RoleLabel = b.RoleLabel,
                    Content = b.Content,
                    TimeText = b.TimeText,
                    ModelHint = b.ModelHint,
                    ReasoningText = b.ReasoningText,
                    HasReasoning = b.HasReasoning,
                    IsError = b.IsError,
                })
                .ToArray(),
        };
        OfflineCache.SetJsonInBackground(key, snapshot, ConversationCacheTtl);
    }

    private async Task RestoreConversationForAccountAsync(Guid accountId, int expectedAccountGen, int expectedChatGen)
    {
        if (ConversationCacheKey(accountId) is not { } key)
        {
            return;
        }

        try
        {
            var (found, snapshot) = await OfflineCache.TryGetJsonAsync<PersistedAiConversation>(key).ConfigureAwait(true);
            if (!found
                || snapshot is null
                || expectedAccountGen != Volatile.Read(ref _accountGeneration)
                || expectedChatGen != Volatile.Read(ref _chatGeneration)
                || _boundAccountId != accountId
                || IsSending
                || _history.Count > 0
                || Messages.Count > 0)
            {
                return;
            }

            if (snapshot.History is { Length: > 0 })
            {
                _history.AddRange(snapshot.History.TakeLast(MaxHistoryTurns));
            }

            if (snapshot.Bubbles is { Length: > 0 })
            {
                foreach (var b in snapshot.Bubbles.TakeLast(MaxBubbles))
                {
                    Messages.Add(new AiBubbleItem
                    {
                        IsUser = b.IsUser,
                        RoleLabel = b.RoleLabel ?? (b.IsUser ? "我" : "助手"),
                        Content = b.Content ?? string.Empty,
                        TimeText = b.TimeText ?? string.Empty,
                        ModelHint = b.ModelHint,
                        ReasoningText = b.ReasoningText,
                        HasReasoning = b.HasReasoning,
                        IsError = b.IsError,
                    });
                }
            }
        }
        catch
        {
            // Corrupt or outdated snapshot is ignored.
        }
    }

    public void LoadSettingsFromStore()
    {
        ApiUrl = AppSettings.AiApiUrl;
        ApiKey = AppSettings.AiApiKey;
        ModelName = AppSettings.AiModelName;
        Use1MContext = AppSettings.AiUse1MContext;
        AllowLocalChat = AppSettings.AiAllowLocalChatAccess;

        var saved = AppSettings.AiReasoningEffort;
        SelectedEffortIndex = saved.ToLowerInvariant() switch
        {
            "low" => 1,
            "medium" => 2,
            "high" => 3,
            _ => 0,
        };

        var configured = HasApiConfig;
        IsSettingsExpanded = !configured;
        StatusText = configured
            ? $"模型 {ModelName} · 就绪{(Use1MContext ? " · 1M 上下文" : string.Empty)} · 流式"
            : "请填写 API URL、Key 与模型名称（无默认模型）";
    }

    [RelayCommand]
    private void SaveSettings()
    {
        AppSettings.AiApiUrl = ApiUrl?.Trim() ?? string.Empty;
        AppSettings.AiApiKey = ApiKey ?? string.Empty;
        AppSettings.AiModelName = ModelName?.Trim() ?? string.Empty;
        AppSettings.AiReasoningEffort = ResolveEffort() ?? string.Empty;
        AppSettings.AiUse1MContext = Use1MContext;

        ApiUrl = AppSettings.AiApiUrl;
        ModelName = AppSettings.AiModelName;

        ErrorMessage = null;
        StatusText = string.IsNullOrWhiteSpace(ModelName)
            ? "已保存（请填写模型名称后再对话）"
            : $"已保存 · {ModelName}";
        IsSettingsExpanded = !HasApiConfig;
        _toast.Success("AI 配置已保存");
        SendCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void ToggleSettings() => IsSettingsExpanded = !IsSettingsExpanded;

    [RelayCommand]
    private void Toggle1MContext() => Use1MContext = !Use1MContext;

    [RelayCommand]
    private void NewChat()
    {
        Interlocked.Increment(ref _chatGeneration);
        CancelSendInternal();
        IsSending = false;
        _history.Clear();
        Messages.Clear();
        ErrorMessage = null;
        StatusText = "新对话";
        if (ConversationCacheKey(_boundAccountId ?? _auth.CurrentAccount?.Id) is { } key)
        {
            OfflineCache.Remove(key);
        }
    }

    [RelayCommand]
    private void CancelSend() => CancelSendInternal();

    private void CancelSendInternal()
    {
        var cts = Interlocked.Exchange(ref _sendCts, null);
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

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task RefreshRoomsAsync()
    {
        var roomsGen = Interlocked.Increment(ref _roomsLoadGeneration);
        var accountGen = Volatile.Read(ref _accountGeneration);
        var expectedAccount = _boundAccountId ?? (_auth.IsAuthenticated ? _auth.CurrentAccount?.Id : null);

        if (!CanUseLocalChat || expectedAccount is null)
        {
            Rooms.Clear();
            SelectedRoomIndex = -1;
            return;
        }

        try
        {
            var rooms = await _rooms
                .GetRoomSummariesOrderedAsync(expectedAccountId: expectedAccount)
                .ConfigureAwait(true);

            if (accountGen != Volatile.Read(ref _accountGeneration)
                || roomsGen != Volatile.Read(ref _roomsLoadGeneration)
                || (_boundAccountId ?? _auth.CurrentAccount?.Id) != expectedAccount
                || !CanUseLocalChat)
            {
                return;
            }

            Rooms.Clear();
            foreach (var room in rooms.Take(AiLocalChatTools.MaxListedRooms))
            {
                var name = string.IsNullOrWhiteSpace(room.Name) ? "（未命名会话）" : room.Name.Trim();
                Rooms.Add(new AiRoomOption(room.RoomId, name, room.LastActivity.ToLocalTime().ToString("MM-dd HH:mm")));
            }

            SelectedRoomIndex = Rooms.Count > 0 ? 0 : -1;
            StatusText = Rooms.Count == 0 ? "本机没有已保存的会话" : $"已载入 {Rooms.Count} 个会话";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (accountGen == Volatile.Read(ref _accountGeneration)
                && roomsGen == Volatile.Read(ref _roomsLoadGeneration))
            {
                StatusText = "读取会话列表失败：" + ex.Message;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunRoomAction), FlowExceptionsToTaskScheduler = true)]
    private Task SummarizeRoomAsync() => RunRoomActionAsync(AiQuickActionKind.Summary);

    [RelayCommand(CanExecute = nameof(CanRunRoomAction), FlowExceptionsToTaskScheduler = true)]
    private Task TranslateRoomAsync() => RunRoomActionAsync(AiQuickActionKind.Translate);

    private async Task RunRoomActionAsync(AiQuickActionKind kind)
    {
        if (SelectedRoom is not { } room)
        {
            return;
        }

        try
        {
            var stored = await _messages.GetNewestMessagesAsync(room.RoomId, MessageCount).ConfigureAwait(true);
            var selfId = _auth.CurrentAccount?.Id;
            var messages = stored.Select(message => AiContextMessageFactory.FromMessage(message, selfId)).ToList();
            await RunQuickActionAsync(new AiQuickActionRequest(kind, room.Name, messages, null), startNewChat: false)
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _toast.Error("读取本地聊天记录失败：" + ex.Message);
        }
    }

    /// <summary>Queues a quick action (e.g. from chat detail); the AI page runs it once the user lands on it.</summary>
    public void QueueQuickAction(AiQuickActionRequest request) => _queuedAction = request;

    private AiQuickActionRequest? TakeQueuedAction()
    {
        var request = _queuedAction;
        _queuedAction = null;
        return request;
    }

    public async Task RunQueuedActionAsync()
    {
        if (TakeQueuedAction() is not { } request)
        {
            return;
        }

        await RunQuickActionAsync(request, startNewChat: true).ConfigureAwait(true);
    }

    private async Task RunQuickActionAsync(AiQuickActionRequest request, bool startNewChat)
    {
        if (!CanUseLocalChat)
        {
            _toast.Show(LocalChatStatusText);
            return;
        }

        if (!HasApiConfig)
        {
            _toast.Error("请先配置 API URL、Key 与模型名称");
            IsSettingsExpanded = true;
            return;
        }

        if (IsSending)
        {
            _toast.Show("AI 正在回复，请先等待完成或点击停止");
            return;
        }

        var block = LocalChatContextBuilder.Build(request.Messages);
        if (block.IncludedCount == 0)
        {
            if (startNewChat && Messages.Count == 0)
            {
                NewChat();
            }

            Messages.Add(AiBubbleItem.Notice("没有可读取的明文消息（可能尚未解密，或都是附件/系统消息）。"));
            return;
        }

        if (startNewChat)
        {
            NewChat();
        }

        var language = string.IsNullOrWhiteSpace(request.TargetLanguage)
            ? TargetLanguage
            : request.TargetLanguage!.Trim();
        if (string.IsNullOrWhiteSpace(language))
        {
            language = "中文";
        }

        var instruction = request.Kind == AiQuickActionKind.Summary
            ? $"以下是「{request.RoomName}」的聊天记录（按时间升序）。请用中文总结：主要话题、关键结论与待办事项，尽量简洁。"
            : $"以下是「{request.RoomName}」的聊天记录（按时间升序）。请把每条消息翻译成{language}，按原顺序输出「发送者：译文」，保持简洁。";

        var label = request.Kind == AiQuickActionKind.Summary
            ? $"AI 摘要 ·「{request.RoomName}」· {block.IncludedCount} 条"
            : $"AI 翻译 ·「{request.RoomName}」· {block.IncludedCount} 条";

        await SendCoreAsync(label, instruction + Environment.NewLine + Environment.NewLine + block.Text)
            .ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanSend), FlowExceptionsToTaskScheduler = true)]
    private Task SendAsync()
    {
        var text = Draft.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return Task.CompletedTask;
        }

        Draft = string.Empty;
        return SendCoreAsync(text, text);
    }

    /// <summary>
    /// One turn: <paramref name="displayText"/> is the bubble the user sees, <paramref name="promptText"/>
    /// is what actually goes to the model (quick actions hide their transcript behind a short label).
    /// </summary>
    private async Task SendCoreAsync(string displayText, string promptText)
    {
        AppSettings.AiApiUrl = ApiUrl.Trim();
        AppSettings.AiApiKey = ApiKey;
        AppSettings.AiModelName = ModelName.Trim();
        AppSettings.AiReasoningEffort = ResolveEffort() ?? string.Empty;
        AppSettings.AiUse1MContext = Use1MContext;

        ErrorMessage = null;
        IsSending = true;
        StatusText = Use1MContext ? "流式生成中…（1M 上下文）" : "流式生成中…";

        Messages.Add(AiBubbleItem.User(displayText));
        _history.Add(new AiChatTurn { Role = "user", Content = promptText });

        var assistantBubble = AiBubbleItem.AssistantPlaceholder(
            string.IsNullOrWhiteSpace(ModelName) ? null : ModelName.Trim());
        assistantBubble.Content = string.Empty;
        Messages.Add(assistantBubble);

        CancelSendInternal();
        var sendCts = new CancellationTokenSource();
        _sendCts = sendCts;
        var ct = sendCts.Token;
        var sendGeneration = Volatile.Read(ref _chatGeneration);
        var sendAccountGen = Volatile.Read(ref _accountGeneration);
        var sendAccountId = _boundAccountId ?? (_auth.IsAuthenticated ? _auth.CurrentAccount?.Id : null);

        bool OwnsTurn() =>
            sendAccountGen == Volatile.Read(ref _accountGeneration)
            && (_boundAccountId ?? (_auth.IsAuthenticated ? _auth.CurrentAccount?.Id : null)) == sendAccountId
            && ViewModelRaceOwnership.OwnsConversation(sendGeneration, Volatile.Read(ref _chatGeneration));

        var bufGate = new object();
        var contentBuf = new StringBuilder();
        var reasoningBuf = new StringBuilder();
        var lastUiFlush = 0L;
        var flushedContentLen = 0;
        var flushedReasoningLen = 0;
        var uiFlushPending = 0;

        try
        {
            var request = new AiChatRequest
            {
                ApiUrl = ApiUrl.Trim(),
                ApiKey = ApiKey,
                Model = ModelName.Trim(),
                Messages = _history.ToArray(),
                // Tools are only offered when the privacy switch allows it.
                Tools = CanUseLocalChat ? AiLocalChatToolCatalog.All : null,
                ReasoningEffort = ResolveEffort(),
                Use1MContext = Use1MContext,
                Stream = true,
            };

            var result = await _orchestrator.RunAsync(
                request,
                delta =>
                {
                    if (!OwnsTurn())
                    {
                        return Task.CompletedTask;
                    }

                    bool hasAny;
                    lock (bufGate)
                    {
                        if (!string.IsNullOrEmpty(delta.Content))
                        {
                            contentBuf.Append(delta.Content);
                        }

                        if (!string.IsNullOrEmpty(delta.Reasoning))
                        {
                            reasoningBuf.Append(delta.Reasoning);
                        }

                        hasAny = contentBuf.Length > 0 || reasoningBuf.Length > 0;
                    }

                    if (!hasAny)
                    {
                        return Task.CompletedTask;
                    }

                    // Throttle UI updates (~50ms) across both reasoning and content phases without blocking SSE reads.
                    var now = Environment.TickCount64;
                    if (lastUiFlush != 0 && now - lastUiFlush < 50)
                    {
                        return Task.CompletedTask;
                    }

                    if (Interlocked.CompareExchange(ref uiFlushPending, 1, 0) != 0)
                    {
                        return Task.CompletedTask;
                    }

                    lastUiFlush = now;
                    var dq = App.DispatcherQueue;
                    if (dq is null || !dq.TryEnqueue(() =>
                    {
                        Volatile.Write(ref uiFlushPending, 0);
                        if (!OwnsTurn())
                        {
                            return;
                        }

                        string? nextContent = null;
                        string? nextReasoning = null;
                        bool hasContent;
                        lock (bufGate)
                        {
                            hasContent = contentBuf.Length > 0;
                            if (contentBuf.Length != flushedContentLen)
                            {
                                nextContent = contentBuf.ToString();
                                flushedContentLen = contentBuf.Length;
                            }

                            if (reasoningBuf.Length != flushedReasoningLen)
                            {
                                nextReasoning = reasoningBuf.ToString();
                                flushedReasoningLen = reasoningBuf.Length;
                            }
                        }

                        if (nextContent is not null)
                        {
                            assistantBubble.Content = nextContent;
                        }
                        else if (!hasContent && assistantBubble.Content.Length == 0)
                        {
                            assistantBubble.Content = "…";
                        }

                        if (nextReasoning is not null)
                        {
                            assistantBubble.ReasoningText = nextReasoning;
                            assistantBubble.HasReasoning = true;
                        }
                    }))
                    {
                        Volatile.Write(ref uiFlushPending, 0);
                    }

                    return Task.CompletedTask;
                },
                activity =>
                {
                    // Tool lines are appended to the conversation flow on the UI thread.
                    App.DispatcherQueue?.TryEnqueue(() =>
                    {
                        if (OwnsTurn())
                        {
                            AppendToolActivity(activity, sendGeneration);
                        }
                    });
                    return Task.CompletedTask;
                },
                ct).ConfigureAwait(true);

            // Final paint
            if (!OwnsTurn())
            {
                return;
            }

            if (contentBuf.Length > 0)
            {
                assistantBubble.Content = contentBuf.ToString();
            }

            if (reasoningBuf.Length > 0)
            {
                assistantBubble.ReasoningText = reasoningBuf.ToString();
                assistantBubble.HasReasoning = true;
            }

            if (!result.Ok)
            {
                if (contentBuf.Length == 0)
                {
                    assistantBubble.Content = result.Error ?? "请求失败";
                    assistantBubble.IsError = true;
                    assistantBubble.RoleLabel = "错误";
                }
                else
                {
                    // Partial stream then error
                    assistantBubble.Content = contentBuf + "\n\n（中断：" + (result.Error ?? "错误") + "）";
                    assistantBubble.IsError = true;
                }

                ErrorMessage = result.Error;
                StatusText = "发送失败";
                if (contentBuf.Length == 0)
                {
                    _toast.Error(result.Error ?? "AI 请求失败");
                }

                SaveConversationSnapshot(sendAccountId);
                return;
            }

            var content = contentBuf.Length > 0
                ? contentBuf.ToString()
                : (result.Content ?? string.Empty);
            if (string.IsNullOrWhiteSpace(content) && !string.IsNullOrWhiteSpace(result.Content))
            {
                content = result.Content!;
                assistantBubble.Content = content;
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                content = "(无文本回复)";
                assistantBubble.Content = content;
            }

            assistantBubble.IsError = false;
            assistantBubble.RoleLabel = "助手";
            assistantBubble.TimeText = DateTime.Now.ToString("HH:mm");
            _history.Add(new AiChatTurn { Role = "assistant", Content = content });

            if (result.ToolsUnsupported)
            {
                Messages.Add(AiBubbleItem.Notice("当前接口不支持 tools，已自动去掉工具重试；快捷动作（摘要/翻译）不受影响。"));
            }

            var mode = result.UsedStreaming ? "流式" : "整包";
            var effort = ResolveEffort();
            StatusText = effort is null
                ? $"完成 · {ModelName.Trim()} · {mode}{(Use1MContext ? " · 1M" : string.Empty)}"
                : $"完成 · {ModelName.Trim()} · 推理 {effort} · {mode}{(Use1MContext ? " · 1M" : string.Empty)}";
            SaveConversationSnapshot(sendAccountId);
        }
        catch (OperationCanceledException)
        {
            if (!OwnsTurn())
            {
                return;
            }

            if (contentBuf.Length > 0)
            {
                assistantBubble.Content = contentBuf + "\n\n（已停止）";
                _history.Add(new AiChatTurn { Role = "assistant", Content = contentBuf.ToString() });
            }
            else
            {
                assistantBubble.Content = "（已停止）";
            }

            assistantBubble.IsError = false;
            ErrorMessage = null;
            assistantBubble.RoleLabel = "已停止";
            StatusText = "已停止";
            SaveConversationSnapshot(sendAccountId);
        }
        catch (Exception ex)
        {
            if (!OwnsTurn())
            {
                return;
            }

            assistantBubble.Content = contentBuf.Length > 0
                ? contentBuf + "\n\n（错误：" + ex.Message + "）"
                : ex.Message;
            assistantBubble.IsError = true;
            assistantBubble.RoleLabel = "错误";
            ErrorMessage = ex.Message;
            StatusText = "发送失败";
            _toast.Error(ex.Message);
            SaveConversationSnapshot(sendAccountId);
        }
        finally
        {
            if (ReferenceEquals(_sendCts, sendCts))
            {
                _sendCts = null;
            }

            sendCts.Dispose();

            if (OwnsTurn())
            {
                IsSending = false;
                TrimHistory();
                SendCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private void AppendToolActivity(AiToolActivity activity, int generation)
    {
        if (!ViewModelRaceOwnership.OwnsConversation(generation, _chatGeneration))
        {
            return;
        }

        Messages.Add(AiBubbleItem.ToolActivity(activity.Summary, activity.ItemCount, activity.IsError));
        StatusText = activity.IsError
            ? $"工具调用失败：{activity.Summary}"
            : $"已检索：{activity.Summary} → {activity.ItemCount} 条";
    }

    /// <summary>Drop oldest turns/bubbles beyond the session cap (never mid-stream).</summary>
    private void TrimHistory()
    {
        if (_history.Count > MaxHistoryTurns)
        {
            _history.RemoveRange(0, _history.Count - MaxHistoryTurns);
        }

        while (Messages.Count > MaxBubbles)
        {
            Messages.RemoveAt(0);
        }
    }

    private string? ResolveEffort()
    {
        if (SelectedEffortIndex < 0 || SelectedEffortIndex >= EffortValues.Length)
        {
            return null;
        }

        return EffortValues[SelectedEffortIndex];
    }

    internal sealed class PersistedAiConversation
    {
        public AiChatTurn[]? History { get; set; }

        public PersistedAiBubble[]? Bubbles { get; set; }
    }

    internal sealed class PersistedAiBubble
    {
        public bool IsUser { get; set; }

        public string? RoleLabel { get; set; }

        public string? Content { get; set; }

        public string? TimeText { get; set; }

        public string? ModelHint { get; set; }

        public string? ReasoningText { get; set; }

        public bool HasReasoning { get; set; }

        public bool IsError { get; set; }
    }
}

/// <summary>One local conversation in the quick-action picker.</summary>
public sealed record AiRoomOption(Guid RoomId, string Name, string LastActiveText)
{
    public override string ToString() => Name;
}

public enum AiQuickActionKind
{
    Summary,
    Translate,
}

/// <summary>A prepared quick action: a local transcript plus what to do with it.</summary>
public sealed record AiQuickActionRequest(
    AiQuickActionKind Kind,
    string RoomName,
    IReadOnlyList<AiContextMessage> Messages,
    string? TargetLanguage = null);

/// <summary>Chat bubble for the AI page ListView.</summary>
public partial class AiBubbleItem : ObservableObject
{
    [ObservableProperty]
    public partial string RoleLabel { get; set; } = "助手";

    [ObservableProperty]
    public partial string Content { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TimeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? ModelHint { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReasoningVisibility))]
    public partial string? ReasoningText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReasoningVisibility))]
    public partial bool HasReasoning { get; set; }

    public Visibility ReasoningVisibility =>
        HasReasoning && !string.IsNullOrWhiteSpace(ReasoningText)
            ? Visibility.Visible
            : Visibility.Collapsed;

    [ObservableProperty]
    public partial bool IsError { get; set; }

    public bool IsUser { get; init; }

    public HorizontalAlignment Alignment =>
        IsUser ? HorizontalAlignment.Right : HorizontalAlignment.Left;

    public static AiBubbleItem User(string content) => new()
    {
        IsUser = true,
        RoleLabel = "我",
        Content = content,
        TimeText = DateTime.Now.ToString("HH:mm"),
    };

    public static AiBubbleItem AssistantPlaceholder(string? model) => new()
    {
        IsUser = false,
        RoleLabel = "助手",
        Content = string.Empty,
        ModelHint = model,
        TimeText = DateTime.Now.ToString("HH:mm"),
    };

    public static AiBubbleItem Notice(string content) => new()
    {
        IsUser = false,
        RoleLabel = "提示",
        Content = content,
        TimeText = DateTime.Now.ToString("HH:mm"),
    };

    /// <summary>One line in the conversation flow for a local tool call.</summary>
    public static AiBubbleItem ToolActivity(string summary, int itemCount, bool isError) => new()
    {
        IsUser = false,
        RoleLabel = isError ? "工具失败" : "工具",
        Content = isError ? $"检索失败：{summary}" : $"已检索：{summary} → {itemCount} 条",
        TimeText = DateTime.Now.ToString("HH:mm"),
        IsError = isError,
    };
}

/// <summary>DispatcherQueue helpers for streaming UI updates.</summary>
internal static class DispatcherQueueExtensions
{
    public static Task EnqueueAsync(this Microsoft.UI.Dispatching.DispatcherQueue queue, Action action)
        => UiDispatcher.RunAsync(queue, action);
}
