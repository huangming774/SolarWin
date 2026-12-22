using SolarWin.Models;

namespace SolarWin.Helpers;

/// <summary>One chat message reduced to what may be sent to the AI endpoint.</summary>
public sealed record AiContextMessage(DateTimeOffset? SentAt, string? Sender, string? Content, bool IsEncrypted);

public sealed record AiContextBlock(string Text, int IncludedCount, int SkippedCount, bool Truncated)
{
    public static readonly AiContextBlock Empty = new(string.Empty, 0, 0, false);
}

/// <summary>
/// Formats local chat messages into a plain-text transcript for the AI.
/// Never emits ciphertext: messages without readable text — including encrypted ones that
/// could not be decrypted — are dropped, and the newest messages win when the budget is tight.
/// </summary>
public static class LocalChatContextBuilder
{
    public const int DefaultMaxChars = 12_000;
    public const int MaxMessageChars = 800;

    private const string MemberLabel = "成员";

    /// <summary>
    /// Builds a chronological transcript. <paramref name="maxChars"/> caps the whole block;
    /// when it is too small for everything, the newest messages are kept.
    /// </summary>
    public static AiContextBlock Build(IEnumerable<AiContextMessage> messages, int maxChars = DefaultMaxChars)
    {
        ArgumentNullException.ThrowIfNull(messages);

        if (maxChars <= 0)
        {
            return AiContextBlock.Empty;
        }

        var ordered = messages
            .Select((message, index) => (message, index))
            .OrderBy(entry => entry.message.SentAt ?? DateTimeOffset.MinValue)
            .ThenBy(entry => entry.index)
            .Select(entry => entry.message)
            .ToList();

        if (ordered.Count == 0)
        {
            return AiContextBlock.Empty;
        }

        var lines = new List<string>();
        var included = 0;
        var skipped = 0;
        var truncated = false;
        var used = 0;

        // Walk backwards so a tight budget keeps the most recent messages.
        for (var i = ordered.Count - 1; i >= 0; i--)
        {
            var message = ordered[i];
            if (string.IsNullOrWhiteSpace(message.Content))
            {
                skipped++;
                continue;
            }

            var line = FormatLine(message);
            var cost = line.Length + (lines.Count > 0 ? Environment.NewLine.Length : 0);
            if (used + cost > maxChars)
            {
                truncated = true;
                break;
            }

            lines.Add(line);
            used += cost;
            included++;
        }

        lines.Reverse();
        return new AiContextBlock(string.Join(Environment.NewLine, lines), included, skipped, truncated);
    }

    private static string FormatLine(AiContextMessage message)
    {
        var time = message.SentAt is { } sent
            ? sent.ToLocalTime().ToString("MM-dd HH:mm")
            : "--";
        var sender = string.IsNullOrWhiteSpace(message.Sender) ? MemberLabel : message.Sender.Trim();

        return $"[{time}] {sender}: {Flatten(message.Content!)}";
    }

    private static string Flatten(string content)
    {
        var flattened = content
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Trim();

        return flattened.Length <= MaxMessageChars
            ? flattened
            : flattened[..MaxMessageChars] + "…";
    }
}

/// <summary>
/// Maps stored chat messages to the reduced shape the context builder accepts.
/// Own messages are labelled "我" (same rule as the chat bubbles: member account id, not member id);
/// everyone else keeps their display name, and ciphertext bytes are never read.
/// </summary>
public static class AiContextMessageFactory
{
    public static AiContextMessage FromMessage(SnChatMessage message, Guid? selfAccountId)
    {
        ArgumentNullException.ThrowIfNull(message);

        var sender = IsSentBySelf(message, selfAccountId) ? "我" : DisplayName(message.Sender);
        return new AiContextMessage(message.CreatedAt, sender, message.Content, message.IsEncrypted);
    }

    private static bool IsSentBySelf(SnChatMessage message, Guid? selfAccountId)
    {
        if (selfAccountId is not { } self || self == Guid.Empty)
        {
            return false;
        }

        return message.Sender?.AccountId == self || message.Sender?.Account?.Id == self;
    }

    private static string? DisplayName(SnChatMember? member)
    {
        if (member is null)
        {
            return null;
        }

        foreach (var candidate in new[] { member.Nick, member.Username, member.Account?.Nick, member.Account?.Name })
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }
}
