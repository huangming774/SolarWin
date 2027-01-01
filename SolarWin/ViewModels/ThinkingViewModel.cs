using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

/// <summary>
/// 寻思 (Personality / Thoughts): pick bot + model, then chat.
/// API base: /personality (agents, conversations, messages, runs + SSE).
/// </summary>
public partial class ThinkingViewModel : ObservableObject
{
    private readonly ISolarApiClient _api;
    private readonly IToastService _toast;
    private readonly NavigationRefresh _emptyAgentsRefresh = new(TimeSpan.FromSeconds(30));

    internal bool NeedsInitialLoad => AgentNames.Count == 0 && _emptyAgentsRefresh.IsDue;

    private string? _conversationId;
    private List<ThoughtAgent> _agents = [];
    private CancellationTokenSource? _agentsLoadCts;
    private CancellationTokenSource? _operationCts;
    private int _conversationGeneration;
    private bool _suppressAgentChangeReset;

    public ThinkingViewModel(ISolarApiClient api, IToastService toast)
    {
        _api = api;
        _toast = toast;
    }

    public ObservableCollection<string> AgentNames { get; } = [];
    public ObservableCollection<string> ModelNames { get; } = [];
    public ObservableCollection<ThoughtBubbleItem> Messages { get; } = [];

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial bool IsSending { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "选择机器人与模型，开始寻思";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string Draft { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int SelectedAgentIndex { get; set; } = -1;

    [ObservableProperty]
    public partial int SelectedModelIndex { get; set; } = -1;

    [ObservableProperty]
    public partial string ConversationTitle { get; set; } = "新对话";

    public bool CanSend =>
        !IsSending
        && !string.IsNullOrWhiteSpace(Draft)
        && SelectedAgentIndex >= 0
        && _agents.Count > 0;

    partial void OnSelectedAgentIndexChanged(int value)
    {
        RebuildModelList();
        // Changing bot cancels any in-flight load/run and starts a new conversation (Solian behavior).
        if (!_suppressAgentChangeReset)
        {
            Interlocked.Increment(ref _conversationGeneration);
            CancelCts(ref _operationCts);
            IsSending = false;
            if (!string.IsNullOrWhiteSpace(_conversationId) || Messages.Count > 0)
            {
                _conversationId = null;
                Messages.Clear();
                ConversationTitle = "新对话";
            }

            ErrorMessage = null;
        }

        OnPropertyChanged(nameof(CanSend));
        SendCommand.NotifyCanExecuteChanged();
    }

    partial void OnDraftChanged(string value)
    {
        OnPropertyChanged(nameof(CanSend));
        SendCommand.NotifyCanExecuteChanged();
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

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadAsync()
    {
        var cts = ResetCts(ref _agentsLoadCts);
        var ct = cts.Token;
        try
        {
            IsBusy = true;
            ErrorMessage = null;
            StatusText = "加载机器人列表…";

            var agents = await _api.GetThoughtAgentsAsync(ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();

            _agents = agents;
            AgentNames.Clear();
            foreach (var a in _agents)
            {
                AgentNames.Add(a.DisplayName);
            }

            if (_agents.Count == 0)
            {
                _emptyAgentsRefresh.MarkLoaded();
                StatusText = "暂无可用机器人";
                ErrorMessage = "GET /personality/agents 返回空列表";
                SelectedAgentIndex = -1;
                return;
            }

            SelectedAgentIndex = 0;
            RebuildModelList();
            StatusText = "选择机器人与模型后，在下方输入并发送";
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested)
            {
                ErrorMessage = ex.ApiMessage ?? ex.Message;
                StatusText = "加载失败";
                _toast.Error(ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                ErrorMessage = ex.Message;
                StatusText = "加载失败";
            }
        }
        finally
        {
            if (ReferenceEquals(_agentsLoadCts, cts))
            {
                IsBusy = false;
            }
        }
    }

    private void RebuildModelList()
    {
        ModelNames.Clear();
        ModelNames.Add("自动 (Auto)");
        if (SelectedAgentIndex < 0 || SelectedAgentIndex >= _agents.Count)
        {
            SelectedModelIndex = 0;
            return;
        }

        foreach (var m in _agents[SelectedAgentIndex].Models)
        {
            ModelNames.Add(m.Label);
        }

        SelectedModelIndex = 0;
    }

    private string? ResolveSelectedAgentId()
    {
        if (SelectedAgentIndex < 0 || SelectedAgentIndex >= _agents.Count)
        {
            return null;
        }

        return _agents[SelectedAgentIndex].Id;
    }

    private string? ResolveSelectedModelId()
    {
        if (SelectedModelIndex <= 0)
        {
            return null;
        }

        if (SelectedAgentIndex < 0 || SelectedAgentIndex >= _agents.Count)
        {
            return null;
        }

        var models = _agents[SelectedAgentIndex].Models;
        var idx = SelectedModelIndex - 1;
        if (idx < 0 || idx >= models.Count)
        {
            return null;
        }

        return models[idx].Id;
    }

    [RelayCommand]
    private void NewConversation()
    {
        Interlocked.Increment(ref _conversationGeneration);
        CancelCts(ref _operationCts);
        IsSending = false;
        _conversationId = null;
        Messages.Clear();
        ConversationTitle = "新对话";
        Draft = string.Empty;
        StatusText = "新对话 — 发送消息后将创建会话";
        ErrorMessage = null;
        OnPropertyChanged(nameof(CanSend));
        SendCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSend), FlowExceptionsToTaskScheduler = true)]
    private async Task SendAsync()
    {
        var text = Draft?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return;
        }

        var agentId = ResolveSelectedAgentId();
        if (string.IsNullOrWhiteSpace(agentId))
        {
            _toast.Show("请先选择机器人");
            return;
        }

        var generation = Interlocked.Increment(ref _conversationGeneration);
        var cts = ResetCts(ref _operationCts);
        var ct = cts.Token;
        var selectedModelId = ResolveSelectedModelId();

        bool IsCurrent() => !ct.IsCancellationRequested && generation == Volatile.Read(ref _conversationGeneration);

        try
        {
            IsSending = true;
            ErrorMessage = null;
            StatusText = "发送中…";

            Messages.Add(new ThoughtBubbleItem
            {
                Role = "user",
                Content = text,
                TimeText = DateTimeOffset.Now.ToString("HH:mm"),
            });
            Draft = string.Empty;

            var conversationId = _conversationId;
            // Ensure conversation (only create once)
            if (string.IsNullOrWhiteSpace(conversationId))
            {
                StatusText = "创建会话…";
                var title = text.Split('\n')[0];
                if (title.Length > 48)
                {
                    title = title[..48];
                }

                var conv = await _api.CreateThoughtConversationAsync(new CreateThoughtConversationRequest
                {
                    AgentId = agentId,
                    Title = title,
                }, ct).ConfigureAwait(true);

                if (!IsCurrent())
                {
                    return;
                }

                conversationId = conv.Id;
                _conversationId = conversationId;
                ConversationTitle = conv.DisplayTitle;
            }

            // Solian official: only POST /runs with message (do NOT also POST /messages first —
            // that can confuse some agents / duplicate user turns).
            StatusText = "机器人思考中…";
            var run = await _api.RunThoughtAsync(conversationId!, new ThoughtRunRequest
            {
                Message = text,
                Stream = true,
                Model = selectedModelId,
            }, ct).ConfigureAwait(true);

            if (!IsCurrent())
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(run.ConversationId))
            {
                conversationId = run.ConversationId;
                _conversationId = conversationId;
            }

            if (!string.IsNullOrWhiteSpace(run.ConversationTitle))
            {
                ConversationTitle = run.ConversationTitle!;
            }

            var reply = run.Content?.Trim() ?? string.Empty;

            // If stream/json returned empty, reload server messages (assistant may already be stored).
            if (string.IsNullOrWhiteSpace(reply))
            {
                reply = await ReloadAndFindAssistantReplyAsync(conversationId, text, ct).ConfigureAwait(true);
            }

            if (string.IsNullOrWhiteSpace(reply))
            {
                // One short poll: run may finish async after headers
                for (var i = 0; i < 4 && string.IsNullOrWhiteSpace(reply); i++)
                {
                    await Task.Delay(800, ct).ConfigureAwait(true);
                    if (!IsCurrent())
                    {
                        return;
                    }

                    reply = await ReloadAndFindAssistantReplyAsync(conversationId, text, ct).ConfigureAwait(true);
                }
            }

            if (!IsCurrent())
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(reply))
            {
                Messages.Add(new ThoughtBubbleItem
                {
                    Role = "assistant",
                    Content = "（未收到回复。请确认机器人可用，或点「历史」重新加载。）",
                    TimeText = DateTimeOffset.Now.ToString("HH:mm"),
                    IsError = true,
                });
                StatusText = "未收到回复";
                return;
            }

            Messages.Add(new ThoughtBubbleItem
            {
                Role = "assistant",
                Content = reply,
                TimeText = DateTimeOffset.Now.ToString("HH:mm"),
                ModelHint = run.Model ?? selectedModelId,
            });
            StatusText = "就绪";
        }
        catch (OperationCanceledException)
        {
            if (generation == Volatile.Read(ref _conversationGeneration))
            {
                StatusText = "已取消";
            }
        }
        catch (SolarApiException ex)
        {
            if (IsCurrent())
            {
                ErrorMessage = ex.ApiMessage ?? ex.Message;
                StatusText = "发送失败";
                Messages.Add(new ThoughtBubbleItem
                {
                    Role = "assistant",
                    Content = "错误：" + ErrorMessage,
                    TimeText = DateTimeOffset.Now.ToString("HH:mm"),
                    IsError = true,
                });
                _toast.Error(ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            if (IsCurrent())
            {
                ErrorMessage = ex.Message;
                StatusText = "发送失败";
                _toast.Error(ex.Message);
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref _conversationGeneration))
            {
                IsSending = false;
                OnPropertyChanged(nameof(CanSend));
                SendCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>
    /// Reload conversation messages and pick the latest assistant reply
    /// (optionally after the given user text).
    /// </summary>
    private async Task<string> ReloadAndFindAssistantReplyAsync(
        string? conversationId,
        string userText,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return string.Empty;
        }

        try
        {
            var msgs = await _api.GetThoughtMessagesAsync(conversationId, cancellationToken: cancellationToken)
                .ConfigureAwait(true);
            if (msgs.Count == 0)
            {
                return string.Empty;
            }

            // Prefer last assistant message after last matching user message
            var lastUserIdx = -1;
            for (var i = msgs.Count - 1; i >= 0; i--)
            {
                if (msgs[i].IsUser
                    && string.Equals(msgs[i].Content?.Trim(), userText.Trim(), StringComparison.Ordinal))
                {
                    lastUserIdx = i;
                    break;
                }
            }

            for (var i = msgs.Count - 1; i > lastUserIdx; i--)
            {
                if (msgs[i].IsAssistant && !string.IsNullOrWhiteSpace(msgs[i].Content))
                {
                    // Keep UI in sync with server order (user bubbles already shown optimistically)
                    return msgs[i].Content!.Trim();
                }
            }

            // Any last assistant
            var lastAssist = msgs.LastOrDefault(m => m.IsAssistant && !string.IsNullOrWhiteSpace(m.Content));
            return lastAssist?.Content?.Trim() ?? string.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return string.Empty;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadHistoryAsync()
    {
        var generation = Interlocked.Increment(ref _conversationGeneration);
        var cts = ResetCts(ref _operationCts);
        var ct = cts.Token;
        IsSending = false;

        try
        {
            IsBusy = true;
            var list = await _api.GetThoughtConversationsAsync(take: 10, cancellationToken: ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _conversationGeneration))
            {
                return;
            }

            if (list.Count == 0)
            {
                _toast.Show("没有历史对话");
                return;
            }

            var latest = list.OrderByDescending(c => c.UpdatedAt ?? c.CreatedAt).First();
            var msgs = await _api.GetThoughtMessagesAsync(latest.Id, cancellationToken: ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _conversationGeneration))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(latest.AgentId))
            {
                var idx = _agents.FindIndex(a =>
                    string.Equals(a.Id, latest.AgentId, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0 && SelectedAgentIndex != idx)
                {
                    _suppressAgentChangeReset = true;
                    try
                    {
                        SelectedAgentIndex = idx;
                    }
                    finally
                    {
                        _suppressAgentChangeReset = false;
                    }
                }
            }

            _conversationId = latest.Id;
            ConversationTitle = latest.DisplayTitle;
            Messages.Clear();
            foreach (var m in msgs)
            {
                Messages.Add(ThoughtBubbleItem.FromMessage(m));
            }

            StatusText = $"已加载：{ConversationTitle}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _conversationGeneration))
            {
                _toast.Error(ex.ApiMessage ?? ex.Message);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _conversationGeneration))
            {
                _toast.Error(ex.Message);
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref _conversationGeneration))
            {
                IsBusy = false;
            }
        }
    }
}

public sealed class ThoughtBubbleItem
{
    public string Role { get; init; } = "user";

    public string Content { get; init; } = string.Empty;

    public string TimeText { get; init; } = string.Empty;

    public string? ModelHint { get; init; }

    public bool IsError { get; init; }

    public bool IsUser => string.Equals(Role, "user", StringComparison.OrdinalIgnoreCase);

    public string RoleLabel => IsUser ? "我" : "机器人";

    public Microsoft.UI.Xaml.HorizontalAlignment Alignment =>
        IsUser ? Microsoft.UI.Xaml.HorizontalAlignment.Right : Microsoft.UI.Xaml.HorizontalAlignment.Left;

    public static ThoughtBubbleItem FromMessage(ThoughtMessage m)
        => new()
        {
            Role = m.Role ?? "assistant",
            Content = m.Content ?? string.Empty,
            TimeText = m.CreatedAt?.ToLocalTime().ToString("HH:mm") ?? string.Empty,
        };
}
