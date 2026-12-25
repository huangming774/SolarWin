using SolarWin.Models;

namespace SolarWin.Helpers;

/// <summary>
/// Thread-safe, WinUI-free precomputed message text &amp; metadata payload.
/// Prepared off the UI thread via <see cref="BoundedPriorityWorkQueue"/> so the UI thread
/// only binds pre-parsed results when creating <c>MessageItemViewModel</c> rows.
/// </summary>
internal readonly record struct PreparedMessageText(
    string DisplayContent,
    bool HasText,
    bool IsStickerOnly,
    IReadOnlyList<string> StickerPlaceholders,
    string? LinkPreviewUrl,
    IReadOnlyList<MessageTextScanner.FencedCodeMatch> FencedCodeBlocks);

internal static class MessagePrepPipeline
{
    internal const int MaxCodeBlocksPerMessage = 8;

    /// <summary>
    /// Upper character bound for the synchronous inline fast path. Short plain messages without
    /// fenced code, URLs, or sticker tokens parse in &lt; 2 µs, so avoiding a thread-pool hop is
    /// strictly faster than scheduling a background work item.
    /// </summary>
    internal const int SyncFastPathMaxLength = 160;

    internal static bool CanPrepareSynchronously(SnChatMessage message)
    {
        var content = message.Content;
        if (string.IsNullOrEmpty(content))
        {
            return true;
        }

        if (content.Length > SyncFastPathMaxLength)
        {
            return false;
        }

        var span = content.AsSpan();
        if (!span.ContainsAny(':', '`')) return true;
        if (span.Contains("```", StringComparison.Ordinal))
        {
            return false;
        }

        if (span.Contains('+') && span.Contains(':'))
        {
            return false;
        }

        return !MessageTextScanner.MayContainWebUrl(span);
    }

    internal static bool CanPrepareBatchSynchronously(IReadOnlyList<SnChatMessage> messages, int maxInlineCount = 4)
    {
        if (messages.Count == 0)
        {
            return true;
        }

        if (messages.Count > maxInlineCount)
        {
            return false;
        }

        for (var i = 0; i < messages.Count; i++)
        {
            if (!CanPrepareSynchronously(messages[i]))
            {
                return false;
            }
        }

        return true;
    }

    internal static ValueTask<PreparedMessageText> PrepareSingleAsync(
        SnChatMessage message,
        WorkPriority priority = WorkPriority.High,
        CancellationToken cancellationToken = default)
    {
        if (CanPrepareSynchronously(message))
        {
            return new ValueTask<PreparedMessageText>(PrepareSingle(message));
        }

        return new ValueTask<PreparedMessageText>(
            BoundedPriorityWorkQueue.Shared.RunAsync(
                priority,
                () => PrepareSingle(message),
                cancellationToken));
    }

    internal static ValueTask<PreparedMessageText[]> PrepareBatchAsync(
        IReadOnlyList<SnChatMessage> messages,
        WorkPriority priority = WorkPriority.High,
        CancellationToken cancellationToken = default)
    {
        if (CanPrepareBatchSynchronously(messages))
        {
            return new ValueTask<PreparedMessageText[]>(PrepareBatch(messages));
        }

        return new ValueTask<PreparedMessageText[]>(
            BoundedPriorityWorkQueue.Shared.RunAsync(
                priority,
                () => PrepareBatch(messages),
                cancellationToken));
    }

    internal static bool MatchesPreparedSource(SnChatMessage original, SnChatMessage candidate)
        => string.Equals(original.Content, candidate.Content, StringComparison.Ordinal)
           && string.Equals(original.Type, candidate.Type, StringComparison.OrdinalIgnoreCase)
           && original.IsEncrypted == candidate.IsEncrypted
           && (original.Attachments?.Count ?? 0) == (candidate.Attachments?.Count ?? 0);

    internal static PreparedMessageText PrepareSingle(SnChatMessage message)
    {
        var isImageType = string.Equals(message.Type, "image", StringComparison.OrdinalIgnoreCase)
            || string.Equals(message.Type, "media", StringComparison.OrdinalIgnoreCase)
            || string.Equals(message.Type, "sticker", StringComparison.OrdinalIgnoreCase);
        var isVoiceOrEmbedOnly = string.Equals(message.Type, "voice", StringComparison.OrdinalIgnoreCase)
            || string.Equals(message.Type, "audio", StringComparison.OrdinalIgnoreCase)
            || HasRichMetaPayload(message.Meta);

        var rawContent = string.IsNullOrWhiteSpace(message.Content)
            ? (message.IsEncrypted
                ? "（加密消息）"
                : (isImageType || isVoiceOrEmbedOnly || message.Attachments is { Count: > 0 })
                    ? string.Empty
                    : $"[{message.Type ?? "消息"}]")
            : message.Content!;

        // URL schemes and sticker tokens need ':', code fences need a backtick.
        // Span.ContainsAny uses the runtime's vectorized scan when supported.
        if (rawContent.Length > 0 && !rawContent.AsSpan().ContainsAny(':', '`'))
            return new PreparedMessageText(rawContent, true, false, [], null, []);

        var stickers = MessageTextScanner.ExtractStickerPlaceholders(rawContent);
        string displayContent;
        bool isStickerOnly;
        if (stickers.Count > 0)
        {
            displayContent = MessageTextScanner.StripStickerPlaceholders(rawContent).Trim();
            isStickerOnly = string.IsNullOrWhiteSpace(displayContent)
                            && (message.Attachments is null || message.Attachments.Count == 0);
        }
        else
        {
            displayContent = rawContent;
            isStickerOnly = isImageType
                && string.Equals(message.Type, "sticker", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(rawContent);
        }

        var hasText = !string.IsNullOrWhiteSpace(displayContent);
        var linkUrl = hasText ? MessageTextScanner.ExtractFirstWebUrl(displayContent) : null;
        IReadOnlyList<MessageTextScanner.FencedCodeMatch> codeBlocks =
            hasText && displayContent.Contains("```", StringComparison.Ordinal)
                ? MessageTextScanner.FindFencedCodeBlocks(displayContent, MaxCodeBlocksPerMessage)
                : [];

        return new PreparedMessageText(
            displayContent,
            hasText,
            isStickerOnly,
            stickers.Count == 0 ? [] : stickers,
            linkUrl,
            codeBlocks);
    }

    internal static PreparedMessageText[] PrepareBatch(IReadOnlyList<SnChatMessage> messages)
    {
        if (messages.Count == 0)
        {
            return [];
        }

        var results = new PreparedMessageText[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            results[i] = PrepareSingle(messages[i]);
        }

        return results;
    }

    private static bool HasRichMetaPayload(Dictionary<string, System.Text.Json.JsonElement>? meta)
    {
        if (meta is not { Count: > 0 })
        {
            return false;
        }

        if (meta.TryGetValue("embeds", out var embeds)
            && embeds.ValueKind == System.Text.Json.JsonValueKind.Array
            && embeds.GetArrayLength() > 0)
        {
            return true;
        }

        return meta.ContainsKey("voice_url")
               || meta.ContainsKey("survey_id")
               || meta.ContainsKey("fund_id")
               || meta.ContainsKey("calendar_event_id")
               || meta.ContainsKey("location_name")
               || meta.ContainsKey("location_address")
               || meta.ContainsKey("location_wkt")
               || meta.ContainsKey("file_id")
               || meta.ContainsKey("attachment_ids");
    }
}
