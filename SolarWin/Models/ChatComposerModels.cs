using System.Text.Json.Serialization;

namespace SolarWin.Models;

// —— Wallet Funds / Checks (支票) ——

/// <summary>Stargate wallet fund / check (GET/POST /stargate/wallets/funds).</summary>
public sealed class SnWalletFund
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("total_amount")]
    public decimal TotalAmount { get; set; }

    [JsonPropertyName("remaining_amount")]
    public decimal RemainingAmount { get; set; }

    /// <summary>0 = even split (均分), 1 = random split (拼手气).</summary>
    [JsonPropertyName("split_type")]
    public int SplitType { get; set; }

    [JsonPropertyName("amount_of_splits")]
    public int AmountOfSplits { get; set; } = 1;

    /// <summary>0 = Created, 1 = Partial, 2 = Completed, 3 = Expired, 4 = Refunded.</summary>
    [JsonPropertyName("status")]
    public int Status { get; set; }

    [JsonPropertyName("is_open")]
    public bool IsOpen { get; set; } = true;

    [JsonPropertyName("is_raising")]
    public bool IsRaising { get; set; }

    [JsonPropertyName("target_amount")]
    public decimal TargetAmount { get; set; }

    /// <summary>0 = Free, 1 = Fixed.</summary>
    [JsonPropertyName("contribution_type")]
    public int ContributionType { get; set; }

    [JsonPropertyName("contribution_amount")]
    public decimal ContributionAmount { get; set; }

    [JsonPropertyName("deadline_at")]
    public DateTimeOffset? DeadlineAt { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }

    [JsonPropertyName("deleted_at")]
    public DateTimeOffset? DeletedAt { get; set; }

    [JsonPropertyName("expired_at")]
    public DateTimeOffset? ExpiredAt { get; set; }

    [JsonPropertyName("creator_account_id")]
    public Guid? CreatorAccountId { get; set; }

    [JsonPropertyName("creator_account")]
    public SnAccount? CreatorAccount { get; set; }

    [JsonPropertyName("recipients")]
    public List<SnWalletFundRecipient>? Recipients { get; set; } = [];

    [JsonIgnore]
    public decimal RaisedAmount => IsRaising
        ? (Recipients?.Where(static r => r.IsReceived).Sum(static r => r.Amount) ?? 0m)
        : 0m;

    [JsonIgnore]
    public string CurrencyDisplay => FormatCurrencyLabel(Currency);

    [JsonIgnore]
    public string StatusDisplay => Status switch
    {
        0 => "待领取",
        1 => "部分领取",
        2 => "已领完",
        3 => "已过期",
        4 => "已退款",
        _ => "未知",
    };

    [JsonIgnore]
    public string SplitTypeDisplay => SplitType == 1 ? "拼手气" : "均分";

    [JsonIgnore]
    public int ClaimedCount => Recipients?.Count(static r => r.IsReceived) ?? 0;

    [JsonIgnore]
    public int TotalRecipientSlots => IsOpen
        ? Math.Max(1, AmountOfSplits)
        : Math.Max(Recipients?.Count ?? 0, Math.Max(1, AmountOfSplits));

    [JsonIgnore]
    public string SummaryLabel
    {
        get
        {
            var head = $"{TotalAmount:0.##} {CurrencyDisplay} · {SplitTypeDisplay} ({ClaimedCount}/{TotalRecipientSlots}) · {StatusDisplay}";
            return string.IsNullOrWhiteSpace(Message) ? head : $"{head} — {Message!.Trim()}";
        }
    }

    public static string FormatCurrencyLabel(string? currency)
    {
        if (string.IsNullOrWhiteSpace(currency))
        {
            return "NSP";
        }

        return currency.Trim().ToLowerInvariant() switch
        {
            "points" or "nsp" => "积分 (NSP)",
            "golds" or "gold" => "金币 (Golds)",
            _ => currency.Trim().ToUpperInvariant(),
        };
    }
}

public sealed class SnWalletFundRecipient
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("fund_id")]
    public Guid? FundId { get; set; }

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("is_received")]
    public bool IsReceived { get; set; }

    [JsonPropertyName("received_at")]
    public DateTimeOffset? ReceivedAt { get; set; }

    [JsonPropertyName("recipient_account_id")]
    public Guid? RecipientAccountId { get; set; }

    [JsonPropertyName("recipient_account")]
    public SnAccount? RecipientAccount { get; set; }
}

public sealed class CreateWalletFundRequest
{
    [JsonPropertyName("currency")]
    public string Currency { get; set; } = "golds";

    [JsonPropertyName("total_amount")]
    public decimal TotalAmount { get; set; }

    /// <summary>0 = even, 1 = random.</summary>
    [JsonPropertyName("split_type")]
    public int SplitType { get; set; }

    [JsonPropertyName("amount_of_splits")]
    public int AmountOfSplits { get; set; } = 1;

    [JsonPropertyName("recipient_account_ids")]
    public List<Guid>? RecipientAccountIds { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("pin_code")]
    public string? PinCode { get; set; }

    [JsonPropertyName("is_raising")]
    public bool IsRaising { get; set; }

    [JsonPropertyName("target_amount")]
    public decimal TargetAmount { get; set; }

    [JsonPropertyName("contribution_type")]
    public int ContributionType { get; set; }

    [JsonPropertyName("contribution_amount")]
    public decimal ContributionAmount { get; set; }

    [JsonPropertyName("is_open")]
    public bool IsOpen { get; set; } = true;

    [JsonPropertyName("deadline_at")]
    public DateTimeOffset? DeadlineAt { get; set; }

    [JsonPropertyName("payer_wallet_id")]
    public Guid? PayerWalletId { get; set; }

    [JsonPropertyName("expiration_hours")]
    public int? ExpirationHours { get; set; }
}

// —— Pulsar Work Status (作品状态) ——

public sealed class PulsarCatalogItem
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("domain")]
    public string? Domain { get; set; }

    [JsonPropertyName("slug")]
    public string? Slug { get; set; }

    [JsonPropertyName("urn")]
    public string? Urn { get; set; }

    [JsonPropertyName("provider")]
    public string? Provider { get; set; }

    [JsonPropertyName("provider_key")]
    public string? ProviderKey { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("caption")]
    public string? Caption { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("artwork_url")]
    public string? ArtworkUrl { get; set; }

    [JsonPropertyName("image_url")]
    public string? ImageUrl { get; set; }

    [JsonIgnore]
    public string? ResolvedArtwork =>
        !string.IsNullOrWhiteSpace(ArtworkUrl) ? ArtworkUrl!.Trim() :
        !string.IsNullOrWhiteSpace(ImageUrl) ? ImageUrl!.Trim() : null;
}

public sealed class PulsarCollectionItem
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("collection_id")]
    public string? CollectionId { get; set; }

    [JsonPropertyName("catalog_id")]
    public string? CatalogId { get; set; }

    [JsonPropertyName("position")]
    public int Position { get; set; }

    [JsonPropertyName("note")]
    public string? Note { get; set; }

    [JsonPropertyName("rating")]
    public int? Rating { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("progress")]
    public int? Progress { get; set; }

    [JsonPropertyName("volume_progress")]
    public int? VolumeProgress { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("catalog_item")]
    public PulsarCatalogItem? CatalogItem { get; set; }

    [JsonIgnore]
    public string DisplayTitle =>
        !string.IsNullOrWhiteSpace(CatalogItem?.Title) ? CatalogItem!.Title!.Trim() : "未命名作品";

    [JsonIgnore]
    public string? DisplaySubtitle =>
        !string.IsNullOrWhiteSpace(CatalogItem?.Subtitle) ? CatalogItem!.Subtitle!.Trim() : null;
}

public sealed class PulsarCollection
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("account_id")]
    public string? AccountId { get; set; }

    [JsonPropertyName("domain")]
    public string? Domain { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("is_public")]
    public bool IsPublic { get; set; } = true;

    [JsonPropertyName("artwork_url")]
    public string? ArtworkUrl { get; set; }

    [JsonPropertyName("items")]
    public List<PulsarCollectionItem>? Items { get; set; }
}

// —— Composer Pending Attachment & Embeds ——

public sealed class ChatPendingAttachmentItem
{
    public required string FileId { get; init; }

    public required string Name { get; init; }

    public required string MimeType { get; init; }

    public long Size { get; init; }

    public bool IsCloudLink { get; init; }

    public string DisplaySubtitle
    {
        get
        {
            var source = IsCloudLink ? "网盘关联" : "已上传";
            if (Size <= 0)
            {
                return source;
            }

            if (Size >= 1024L * 1024)
            {
                return $"{source} · {Size / (1024.0 * 1024.0):0.1} MB";
            }

            if (Size >= 1024)
            {
                return $"{source} · {Size / 1024.0:0.0} KB";
            }

            return $"{source} · {Size} B";
        }
    }

    public string Glyph
    {
        get
        {
            if (MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                return "\uEB9F";
            }

            if (MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            {
                return "\uE714";
            }

            if (MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            {
                return "\uE8D6";
            }

            return "\uE8A5";
        }
    }
}

public sealed class ChatComposeEmbed
{
    /// <summary>survey | fund | location | calendar_event | work_status</summary>
    public required string Type { get; init; }

    public required string DisplayTitle { get; init; }

    public string? DisplaySubtitle { get; init; }

    public required Dictionary<string, object?> WirePayload { get; init; }

    public Guid? EntityId { get; init; }

    public string? LocationName { get; init; }

    public string? LocationAddress { get; init; }

    public string? LocationWkt { get; init; }

    public string Glyph => Type switch
    {
        "survey" => "\uE9D9",
        "fund" => "\uE8AB",
        "location" => "\uE707",
        "calendar_event" => "\uE787",
        "work_status" => "\uE9D5",
        _ => "\uE723",
    };

    public string KindBadge => Type switch
    {
        "survey" => "Survey",
        "fund" => "支票",
        "location" => "位置",
        "calendar_event" => "日程",
        "work_status" => "作品状态",
        _ => "卡片",
    };
}
