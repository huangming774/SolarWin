using System.Text.Json;
using SolarWin.Models;

namespace SolarWin.Helpers;

/// <summary>Identity and content checks for reconciling chat bubbles.</summary>
public static class ChatMessageReconciliation
{
    public static bool HasSameClientMessageId(SnChatMessage left, SnChatMessage right)
        => !string.IsNullOrWhiteSpace(left.ClientMessageId)
           && string.Equals(left.ClientMessageId, right.ClientMessageId, StringComparison.Ordinal);

    // The caller has already matched the row by server/client id and merged omitted fields.
    // Delivery, time, reactions and thread counts can all change without rebuilding the body.
    internal static bool HasSameBubbleBody(SnChatMessage current, SnChatMessage merged)
    {
        if (current.Content != merged.Content || current.DeletedAt != merged.DeletedAt
            || current.RepliedMessageId != merged.RepliedMessageId
            || current.ForwardedMessageId != merged.ForwardedMessageId
            || !SamePreview(current.RepliedMessage, merged.RepliedMessage)
            || !SamePreview(current.ForwardedMessage, merged.ForwardedMessage)
            || !SameMetadata(current.Meta, merged.Meta)
            || !SameFiles(current.Attachments, merged.Attachments))
        {
            return false;
        }

        // Local text echoes and their server copies can have different type/encryption flags.
        // Those flags only affect the fallback label or how media is rendered.
        if (string.IsNullOrWhiteSpace(current.Content) && current.IsEncrypted != merged.IsEncrypted)
        {
            return false;
        }

        return current.Type == merged.Type
            || (!string.IsNullOrWhiteSpace(current.Content)
                && current.Attachments is not { Count: > 0 } && current.Meta is not { Count: > 0 });
    }

    private static bool SamePreview(SnChatMessage? left, SnChatMessage? right)
        => ReferenceEquals(left, right)
           || (left is not null && right is not null
               && left.Id == right.Id && left.Content == right.Content && left.Type == right.Type
               && left.DeletedAt == right.DeletedAt && left.CreatedAt == right.CreatedAt
               && left.IsEncrypted == right.IsEncrypted && SameFiles(left.Attachments, right.Attachments)
               && left.Sender?.Nick == right.Sender?.Nick && left.Sender?.Username == right.Sender?.Username
               && left.Sender?.Account?.Nick == right.Sender?.Account?.Nick
               && left.Sender?.Account?.Name == right.Sender?.Account?.Name);

    private static bool SameFiles(List<SnCloudFile>? left, List<SnCloudFile>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return (left ?? right)?.Count == 0;
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (a.Id != b.Id || a.Name != b.Name || a.MimeType != b.MimeType || a.Size != b.Size
                || a.Url != b.Url || a.Width != b.Width || a.Height != b.Height
                || !SameMetadata(a.FileMeta, b.FileMeta))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameMetadata(Dictionary<string, JsonElement>? left, Dictionary<string, JsonElement>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return (left ?? right)?.Count == 0;
        if (left.Count != right.Count) return false;
        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || !JsonElement.DeepEquals(value, other))
                return false;
        }

        return true;
    }

    public static int FindSameClientMessageIndex(
        IReadOnlyList<SnChatMessage> messages,
        SnChatMessage candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate.ClientMessageId))
        {
            return -1;
        }

        for (var i = 0; i < messages.Count; i++)
        {
            if (HasSameClientMessageId(messages[i], candidate))
            {
                return i;
            }
        }

        return -1;
    }
}
