using System.Text.Json.Serialization;

namespace SolarWin.Models;

/// <summary>POST /messager/chat/{roomId}/messages body (OpenAPI SendMessageRequest).</summary>
public sealed class SendMessageRequest
{
    [JsonPropertyName("content")]
    public string? Content { get; set; }

    [JsonPropertyName("nonce")]
    public string? Nonce { get; set; }

    [JsonPropertyName("client_message_id")]
    public string? ClientMessageId { get; set; }

    [JsonPropertyName("replied_message_id")]
    public Guid? RepliedMessageId { get; set; }

    [JsonPropertyName("forwarded_message_id")]
    public Guid? ForwardedMessageId { get; set; }

    [JsonPropertyName("thread_id")]
    public Guid? ThreadId { get; set; }

    [JsonPropertyName("is_thread_root")]
    public bool IsThreadRoot { get; set; }

    [JsonPropertyName("attachments_id")]
    public List<string>? AttachmentsId { get; set; }

    [JsonPropertyName("fund_id")]
    public Guid? FundId { get; set; }

    [JsonPropertyName("survey_id")]
    public Guid? SurveyId { get; set; }

    [JsonPropertyName("calendar_event_id")]
    public Guid? CalendarEventId { get; set; }

    [JsonPropertyName("location_name")]
    public string? LocationName { get; set; }

    [JsonPropertyName("location_address")]
    public string? LocationAddress { get; set; }

    [JsonPropertyName("location_wkt")]
    public string? LocationWkt { get; set; }

    [JsonPropertyName("embeds")]
    public List<Dictionary<string, object?>>? Embeds { get; set; }

    [JsonPropertyName("meta")]
    public Dictionary<string, object?>? Meta { get; set; }

    [JsonPropertyName("encryption_meta")]
    public SnChatEncryptionMeta? EncryptionMeta { get; set; }
}

/// <summary>POST /messager/chat/{roomId}/sync body (OpenAPI SyncRequest).</summary>
public sealed class SyncRequest
{
    [JsonPropertyName("last_sync_timestamp")]
    public long LastSyncTimestamp { get; set; }

    [JsonPropertyName("last_sync_message_id")]
    public Guid? LastSyncMessageId { get; set; }

    [JsonPropertyName("missing_sequences")]
    public List<long>? MissingSequences { get; set; }
}

/// <summary>POST /messager/chat/{roomId}/sync response (OpenAPI SyncResponse).</summary>
public sealed class SyncResponse
{
    [JsonPropertyName("messages")]
    public List<SnChatMessage>? Messages { get; set; }

    /// <summary>
    /// Server clock. OpenAPI Instant is opaque; many deployments return ISO-8601 or unix ms.
    /// </summary>
    [JsonPropertyName("current_timestamp")]
    public DateTimeOffset? CurrentTimestamp { get; set; }

    [JsonPropertyName("total_count")]
    public int TotalCount { get; set; } = -1;
}

public sealed class ChatThreadResponse
{
    [JsonPropertyName("root")]
    public SnChatMessage? Root { get; set; }

    [JsonPropertyName("replies")]
    public List<ChatThreadReplyNode>? Replies { get; set; }
}

public sealed class ChatThreadReplyNode
{
    [JsonPropertyName("message")]
    public SnChatMessage? Message { get; set; }

    [JsonPropertyName("depth")]
    public int Depth { get; set; }
}

public sealed class ChatReadReceipt
{
    [JsonPropertyName("chat_room_id")]
    public Guid ChatRoomId { get; set; }

    [JsonPropertyName("account_id")]
    public Guid AccountId { get; set; }

    [JsonPropertyName("member_id")]
    public Guid MemberId { get; set; }

    [JsonPropertyName("last_read_at")]
    public DateTimeOffset? LastReadAt { get; set; }
}
