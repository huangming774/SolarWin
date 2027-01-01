using System.ComponentModel.DataAnnotations.Schema;

namespace SolarWin.Data.Entities;

/// <summary>
/// Local SQLite hot row for a chat message (design v1.0 + hot/cold payload split).
/// Large wire JSON lives in <see cref="ChatMessagePayloadEntity"/> (<c>chat_message_payloads</c>)
/// except tiny <c>messages.delete</c> retraction markers needed by the partial expression index.
/// </summary>
public sealed class ChatMessageEntity
{
    /// <summary>Local row identity (always set; never Guid.Empty).</summary>
    public Guid RowId { get; set; }

    /// <summary>Server message id; may be Empty for optimistic local-only rows.</summary>
    public Guid MessageId { get; set; }

    public Guid RoomId { get; set; }

    /// <summary>Room-monotonic sequence from the server; 0 until confirmed.</summary>
    public long RoomSequence { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>UTC Unix milliseconds of <see cref="CreatedAt"/> for integer B-Tree range scans.</summary>
    public long? CreatedAtUnixMs { get; set; }

    /// <summary>UTC Unix milliseconds of <c>CreatedAt ?? SyncedAt</c> for O(log N) retention eviction.</summary>
    public long EffectiveTimeUnixMs { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public DateTimeOffset? DeletedAt { get; set; }

    public string? Type { get; set; }

    public string? Content { get; set; }

    public Guid SenderId { get; set; }

    /// <summary>Normalized lower-case Guid ("D") extracted from <c>sender.account_id</c> / <c>sender.account.id</c>.</summary>
    public string? SenderAccountId { get; set; }

    /// <summary>Pre-extracted sender display name (<c>nick ?? username ?? account.nick ?? account.name</c>).</summary>
    public string? SenderDisplayName { get; set; }

    public string? ClientMessageId { get; set; }

    public bool IsEncrypted { get; set; }

    public Guid? RepliedMessageId { get; set; }

    public Guid? ForwardedMessageId { get; set; }

    public byte[]? Ciphertext { get; set; }

    public byte[]? EncryptionHeader { get; set; }

    public byte[]? EncryptionSignature { get; set; }

    public string? EncryptionScheme { get; set; }

    public long? EncryptionEpoch { get; set; }

    public string? EncryptionMessageType { get; set; }

    public string? Nonce { get; set; }

    /// <summary>64-bit structural fingerprint of DTO fields for zero-JSON-allocation unchanged detection.</summary>
    public long PayloadHash { get; set; }

    /// <summary>
    /// Inline <c>chat_messages.PayloadJson</c> column: kept <c>null</c> for normal rows so the hot B-Tree stays narrow;
    /// populated only for tiny <c>messages.delete</c> retraction markers used by <c>ix_chat_messages_retraction</c>
    /// (or legacy unsplit rows).
    /// </summary>
    public string? HotPayloadJson { get; set; }

    /// <summary>Cold 1:1 payload sidecar row in <c>chat_message_payloads</c>.</summary>
    public ChatMessagePayloadEntity? ColdPayload { get; set; }

    /// <summary>
    /// Unified wire JSON snapshot accessor. Transparently routes normal message payloads to
    /// <see cref="ColdPayload"/> while keeping <c>messages.delete</c> retraction markers inline.
    /// </summary>
    [NotMapped]
    public string? PayloadJson
    {
        get => ColdPayload?.PayloadJson ?? HotPayloadJson;
        set => SetPayloadJson(value, Type);
    }

    internal void SetPayloadJson(string? json, string? messageType)
    {
        if (string.IsNullOrEmpty(json))
        {
            HotPayloadJson = null;
            ColdPayload = null;
            return;
        }

        if (string.Equals(messageType, "messages.delete", StringComparison.Ordinal))
        {
            HotPayloadJson = json;
            ColdPayload = null;
            return;
        }

        HotPayloadJson = null;
        if (ColdPayload is not null)
        {
            ColdPayload.RowId = RowId;
            ColdPayload.PayloadJson = json;
        }
        else
        {
            ColdPayload = new ChatMessagePayloadEntity
            {
                RowId = RowId,
                PayloadJson = json,
            };
        }
    }

    public DateTimeOffset SyncedAt { get; set; }

    public ChatMessageSource Source { get; set; }
}
