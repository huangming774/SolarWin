using SolarWin.Models;

namespace SolarWin.Helpers;

/// <summary>Why a chat popup was suppressed (first matching rule wins).</summary>
public enum ChatNotificationSuppressReason
{
    GlobalOff,
    ViewingRoom,
    QuietHours,
    RoomMuted,
    MentionsOnly,
}

/// <summary>Immutable snapshot of everything the popup decision depends on.</summary>
public sealed record ChatNotificationRequest(
    bool GlobalEnabled,
    bool IsViewingRoom,
    ChatMemberNotify? RoomNotify,
    bool IsMentioningMe,
    bool IsEncrypted,
    string? PlainText,
    IReadOnlyList<string> Keywords,
    ChatQuietHours QuietHours,
    TimeSpan LocalTimeOfDay);

public readonly record struct ChatNotificationDecision(
    bool ShouldShow,
    ChatNotificationSuppressReason? Reason,
    string? MatchedKeyword)
{
    public static ChatNotificationDecision Show(string? matchedKeyword = null) => new(true, null, matchedKeyword);

    public static ChatNotificationDecision Suppress(ChatNotificationSuppressReason reason) => new(false, reason, null);
}

/// <summary>
/// Pure decision for chat message popups. Order: global switch → viewing this room →
/// keyword hit (beats quiet hours and room mute) → quiet hours → room level.
/// </summary>
public static class ChatNotificationPolicy
{
    public static ChatNotificationDecision Evaluate(ChatNotificationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!request.GlobalEnabled)
        {
            return ChatNotificationDecision.Suppress(ChatNotificationSuppressReason.GlobalOff);
        }

        if (request.IsViewingRoom)
        {
            return ChatNotificationDecision.Suppress(ChatNotificationSuppressReason.ViewingRoom);
        }

        if (!request.IsEncrypted)
        {
            var keyword = ChatNotificationKeywords.Match(request.Keywords, request.PlainText);
            if (keyword is not null)
            {
                return ChatNotificationDecision.Show(keyword);
            }
        }

        if (request.QuietHours.IsActive(request.LocalTimeOfDay))
        {
            return ChatNotificationDecision.Suppress(ChatNotificationSuppressReason.QuietHours);
        }

        switch (request.RoomNotify)
        {
            case ChatMemberNotify.None:
                return ChatNotificationDecision.Suppress(ChatNotificationSuppressReason.RoomMuted);
            case ChatMemberNotify.Mentions when !request.IsMentioningMe:
                return ChatNotificationDecision.Suppress(ChatNotificationSuppressReason.MentionsOnly);
            default:
                return ChatNotificationDecision.Show();
        }
    }
}
