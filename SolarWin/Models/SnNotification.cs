using System.Text.Json;
using System.Text.Json.Serialization;

namespace SolarWin.Models;

/// <summary>In-app notification (OpenAPI SnNotification).</summary>
public sealed class SnNotification
{
    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }

    [JsonPropertyName("deleted_at")]
    public DateTimeOffset? DeletedAt { get; set; }

    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("topic")]
    public string? Topic { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("content")]
    public string? Content { get; set; }

    [JsonPropertyName("meta")]
    public Dictionary<string, JsonElement>? Meta { get; set; }

    [JsonPropertyName("priority")]
    public int Priority { get; set; }

    [JsonPropertyName("viewed_at")]
    public DateTimeOffset? ViewedAt { get; set; }

    [JsonPropertyName("app_id")]
    public string? AppId { get; set; }

    [JsonPropertyName("push_type")]
    public string? PushType { get; set; }

    [JsonPropertyName("account_id")]
    public Guid AccountId { get; set; }
}

public enum NotificationPreferenceLevel
{
    Normal = 0,
    Silent = 1,
    Reject = 2,
}

public sealed class NotificationPreference
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("topic")]
    public string Topic { get; set; } = string.Empty;

    [JsonPropertyName("preference")]
    public NotificationPreferenceLevel Preference { get; set; }
}

public sealed class NotificationPreferenceRequest
{
    [JsonPropertyName("preference")]
    public NotificationPreferenceLevel Preference { get; set; }
}

public enum NotificationPushProvider
{
    Fcm = 0,
    Apns = 1,
    Sop = 2,
    UnifiedPush = 3,
    Appk = 4,
}

public sealed class NotificationPushSubscription
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("device_id")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("device_token")]
    public string? DeviceToken { get; set; }

    [JsonPropertyName("provider")]
    public NotificationPushProvider Provider { get; set; }

    [JsonPropertyName("is_activated")]
    public bool IsActivated { get; set; }

    [JsonPropertyName("last_used_at")]
    public DateTimeOffset? LastUsedAt { get; set; }
}

public sealed class NotificationPushSubscriptionRequest
{
    [JsonPropertyName("device_token")]
    public string DeviceToken { get; set; } = string.Empty;

    [JsonPropertyName("provider")]
    public NotificationPushProvider Provider { get; set; }
}

public sealed class PostWatchFiltersRequest
{
    [JsonPropertyName("reactions")]
    public bool? Reactions { get; set; }

    [JsonPropertyName("replies")]
    public bool? Replies { get; set; }

    [JsonPropertyName("chains")]
    public bool? Chains { get; set; }

    [JsonPropertyName("forwards")]
    public bool? Forwards { get; set; }

    [JsonPropertyName("edits")]
    public bool? Edits { get; set; }
}

public sealed class PostWatchPreferencesRequest
{
    [JsonPropertyName("bookmark")]
    public PostWatchFiltersRequest? Bookmark { get; set; }

    [JsonPropertyName("reaction")]
    public PostWatchFiltersRequest? Reaction { get; set; }

    [JsonPropertyName("reply")]
    public PostWatchFiltersRequest? Reply { get; set; }
}

public sealed class PostWatchPreference
{
    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("notify_reactions")]
    public bool NotifyReactions { get; set; }

    [JsonPropertyName("notify_replies")]
    public bool NotifyReplies { get; set; }

    [JsonPropertyName("notify_chains")]
    public bool NotifyChains { get; set; }

    [JsonPropertyName("notify_forwards")]
    public bool NotifyForwards { get; set; }

    [JsonPropertyName("notify_edits")]
    public bool NotifyEdits { get; set; }
}
