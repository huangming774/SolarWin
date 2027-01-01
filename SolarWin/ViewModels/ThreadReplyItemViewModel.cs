using SolarWin.Models;

namespace SolarWin.ViewModels;

public sealed class ThreadReplyItemViewModel
{
    public ThreadReplyItemViewModel(SnChatMessage message, int depth, Guid? currentAccountId)
    {
        Message = message;
        Depth = Math.Clamp(depth, 0, 8);
        IsMine = currentAccountId is { } id
            && id != Guid.Empty
            && (message.Sender?.AccountId == id || message.Sender?.Account?.Id == id);
        SenderName = message.Sender?.Nick
            ?? message.Sender?.Username
            ?? message.Sender?.Account?.Nick
            ?? message.Sender?.Account?.Name
            ?? (IsMine ? "我" : "用户");
        Content = string.IsNullOrWhiteSpace(message.Content)
            ? message.Attachments is { Count: > 0 } ? "[附件]" : $"[{message.Type ?? "消息"}]"
            : message.Content!;
        TimeText = message.CreatedAt?.ToLocalTime().ToString("MM-dd HH:mm") ?? string.Empty;
    }

    public SnChatMessage Message { get; }
    public int Depth { get; }
    public bool IsMine { get; }
    public string SenderName { get; }
    public string Content { get; }
    public string TimeText { get; }
}
