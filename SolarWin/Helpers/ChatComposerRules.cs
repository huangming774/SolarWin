using System.Globalization;
using System.Text.Json;
using SolarWin.Models;

namespace SolarWin.Helpers;

public readonly record struct DirectMessageStatusBannerInfo(
    bool ShouldShow,
    string Text,
    byte ColorR,
    byte ColorG,
    byte ColorB);

public sealed record ChatMessageEmbedInfo(
    string Type,
    string Title,
    string? Subtitle,
    string? BadgeText,
    string? ExtraLine,
    Guid? EntityId,
    string? MapUrl,
    string? ArtworkUrl);

/// <summary>
/// Pure WinUI-free rules for Solian chat composer features:
/// DM peer status banner formatting, WKT coordinate parsing, DysonFS file ID extraction,
/// Pulsar work_status embed assembly, and incoming message embed extraction.
/// </summary>
public static class ChatComposerRules
{
    /// <summary>
    /// Resolves the DM peer status banner shown above the composer (e.g. <c>[🟠] 对方上学。</c>).
    /// Follows Solian's <c>_DirectMessageStatusBanner</c> + <c>account_status_utils.dart</c> semantics.
    /// </summary>
    public static DirectMessageStatusBannerInfo ResolveDirectMessageStatusBanner(
        SnAccountStatus? directStatus,
        SnAccountStatus? fallbackMemberStatus = null,
        DateTimeOffset? referenceNow = null)
    {
        var now = referenceNow ?? DateTimeOffset.UtcNow;
        var status = IsStatusActive(directStatus, now)
            ? directStatus
            : (IsStatusActive(fallbackMemberStatus, now) ? fallbackMemberStatus : null);

        if (status is null)
        {
            return default;
        }

        var rawLabel = status.Label?.Trim();
        var hasCustomLabel = !string.IsNullOrWhiteSpace(rawLabel);
        var isDnd = status.Attitude == StatusAttitude.DoNotDisturb;
        var isBusyOrCustom = status.Type != StatusType.None || status.IsCustomized || hasCustomLabel;
        var isIdle = status.IsIdle || status.Attitude == StatusAttitude.Idle;

        if (!hasCustomLabel && !isDnd && !isIdle && !isBusyOrCustom)
        {
            return default;
        }

        string body;
        if (hasCustomLabel)
        {
            body = FormatPeerStatusSentence(rawLabel!);
        }
        else if (isDnd)
        {
            body = "对方请勿打扰。";
        }
        else if (isIdle)
        {
            body = "对方暂时离开。";
        }
        else
        {
            body = "对方忙碌中。";
        }

        // Presence indicator color:
        // DoNotDisturb -> Red/DeepOrange (#EF4444)
        // Idle / Custom / Busy (e.g. "上学") -> Amber/Orange (#F59E0B, matching Solian screenshot)
        // Online -> Green (#22C55E)
        // Offline -> Gray (#9CA3AF)
        var (r, g, b) = isDnd
            ? ((byte)0xEF, (byte)0x44, (byte)0x44)
            : (isIdle || isBusyOrCustom)
                ? ((byte)0xF5, (byte)0x9E, (byte)0x0B)
                : status.IsOnline
                    ? ((byte)0x22, (byte)0xC5, (byte)0x5E)
                    : ((byte)0x9C, (byte)0xA3, (byte)0xAF);

        return new DirectMessageStatusBannerInfo(true, body, r, g, b);
    }

    public static string FormatPeerStatusSentence(string label)
    {
        var trimmed = label.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var prefixed = trimmed.StartsWith("对方", StringComparison.Ordinal)
            ? trimmed
            : "对方" + trimmed;

        var last = prefixed[^1];
        if (last is '。' or '！' or '？' or '.' or '!' or '?' or '…' or '~' or '～')
        {
            return prefixed;
        }

        return prefixed + "。";
    }

    private static bool IsStatusActive(SnAccountStatus? status, DateTimeOffset now)
    {
        if (status is null || status.DeletedAt is not null)
        {
            return false;
        }

        if (status.ClearedAt is { } cleared && cleared <= now)
        {
            return false;
        }

        return true;
    }

    public static string FormatPointWkt(double latitude, double longitude)
    {
        if (!double.IsFinite(latitude) || latitude is < -90 or > 90)
        {
            throw new ArgumentOutOfRangeException(nameof(latitude), "Latitude must be a finite number in [-90, 90].");
        }

        if (!double.IsFinite(longitude) || longitude is < -180 or > 180)
        {
            throw new ArgumentOutOfRangeException(nameof(longitude), "Longitude must be a finite number in [-180, 180].");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"POINT ({longitude:0.######} {latitude:0.######})");
    }

    public static bool TryParsePointWkt(string? wkt, out double latitude, out double longitude)
    {
        latitude = 0;
        longitude = 0;
        if (string.IsNullOrWhiteSpace(wkt))
        {
            return false;
        }

        var span = wkt.AsSpan().Trim();
        if (!span.StartsWith("POINT", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var open = span.IndexOf('(');
        var close = span.LastIndexOf(')');
        if (open < 0 || close <= open + 1)
        {
            return false;
        }

        var coords = span[(open + 1)..close].Trim();
        var sep = coords.IndexOfAny(' ', '\t', ',');
        if (sep <= 0)
        {
            return false;
        }

        var lonPart = coords[..sep].Trim();
        var latPart = coords[(sep + 1)..].Trim().TrimStart(',');
        if (!double.TryParse(lonPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)
            || !double.TryParse(latPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var lat))
        {
            return false;
        }

        if (!double.IsFinite(lat) || !double.IsFinite(lon)
            || lat is < -90 or > 90 || lon is < -180 or > 180)
        {
            return false;
        }

        latitude = lat;
        longitude = lon;
        return true;
    }

    public static string? BuildMapUrl(string? wkt, string? name, string? address)
    {
        if (TryParsePointWkt(wkt, out var lat, out var lon))
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"https://www.openstreetmap.org/?mlat={lat:0.######}&mlon={lon:0.######}#map=15/{lat:0.######}/{lon:0.######}");
        }

        var query = !string.IsNullOrWhiteSpace(address)
            ? address!.Trim()
            : (!string.IsNullOrWhiteSpace(name) ? name!.Trim() : null);

        return string.IsNullOrWhiteSpace(query)
            ? null
            : $"https://www.openstreetmap.org/search?query={Uri.EscapeDataString(query)}";
    }

    /// <summary>
    /// Extracts a DysonFS file identifier from a raw ID, <c>/drive/files/{id}</c> path,
    /// or full <c>https://fs.solian.app/...</c> / <c>https://api.solian.app/...</c> URL.
    /// </summary>
    public static string? ExtractDysonFileId(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return null;
        }

        var s = rawInput.Trim();
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
        {
            var segments = uri.AbsolutePath
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length > 0)
            {
                var candidate = segments[^1];
                if (string.Equals(candidate, "download", StringComparison.OrdinalIgnoreCase) && segments.Length >= 2)
                {
                    candidate = segments[^2];
                }

                return string.IsNullOrWhiteSpace(candidate) ? null : candidate;
            }
        }

        var slash = s.LastIndexOf('/');
        if (slash >= 0 && slash < s.Length - 1)
        {
            var tail = s[(slash + 1)..];
            var q = tail.IndexOf('?');
            if (q > 0)
            {
                tail = tail[..q];
            }

            return string.IsNullOrWhiteSpace(tail) ? null : tail.Trim();
        }

        return s;
    }

    public static string GetPulsarDomainLabel(string? domain)
        => (domain?.Trim().ToLowerInvariant()) switch
        {
            "anime" => "动画",
            "gaming" => "游戏",
            "book" => "书籍/漫画",
            "literature" => "文学",
            "music" => "音乐",
            "video" => "影视",
            "custom" or null or "" => "作品",
            _ => domain!.Trim(),
        };

    public static string GetPulsarStatusLabel(string? status)
        => (status?.Trim().ToLowerInvariant()) switch
        {
            "watching" => "在看/在玩",
            "plan_to_watch" => "想看/想玩",
            "completed" => "已完成",
            "on_hold" => "搁置",
            "dropped" => "抛弃",
            _ => string.IsNullOrWhiteSpace(status) ? string.Empty : status!.Trim(),
        };

    /// <summary>
    /// Builds a Solian-compatible <c>work_status</c> embed dictionary matching
    /// <c>buildWorkStatusEmbed</c> in <c>compose_work_status_sheet.dart</c>.
    /// </summary>
    public static ChatComposeEmbed BuildWorkStatusEmbed(
        string title,
        string domain = "anime",
        string? status = "watching",
        int? rating = null,
        int? progress = null,
        int? volumeProgress = null,
        string? subtitle = null,
        string? note = null,
        string? collectionId = null,
        string? collectionName = null,
        string? itemId = null,
        string? catalogId = null,
        string? artworkUrl = null)
    {
        var cleanTitle = string.IsNullOrWhiteSpace(title) ? "未命名作品" : title.Trim();
        var cleanDomain = string.IsNullOrWhiteSpace(domain) ? "custom" : domain.Trim().ToLowerInvariant();
        var cleanStatus = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToLowerInvariant();
        var cleanSubtitle = string.IsNullOrWhiteSpace(subtitle) ? null : subtitle.Trim();
        var cleanNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();

        var wire = new Dictionary<string, object?>
        {
            ["type"] = "work_status",
            ["domain"] = cleanDomain,
            ["title"] = cleanTitle,
        };

        if (!string.IsNullOrWhiteSpace(itemId)) wire["id"] = itemId.Trim();
        if (!string.IsNullOrWhiteSpace(collectionId)) wire["collection_id"] = collectionId.Trim();
        if (!string.IsNullOrWhiteSpace(collectionName)) wire["collection_name"] = collectionName.Trim();
        if (cleanSubtitle is not null) wire["subtitle"] = cleanSubtitle;
        if (!string.IsNullOrWhiteSpace(artworkUrl)) wire["artwork"] = artworkUrl.Trim();
        if (cleanStatus is not null) wire["status"] = cleanStatus;
        if (rating is > 0) wire["rating"] = Math.Clamp(rating.Value, 1, 10);
        if (progress is >= 0) wire["progress"] = progress.Value;
        if (volumeProgress is >= 0) wire["volume_progress"] = volumeProgress.Value;
        if (cleanNote is not null) wire["note"] = cleanNote;
        if (!string.IsNullOrWhiteSpace(catalogId)) wire["catalog_id"] = catalogId.Trim();

        var statusLabel = GetPulsarStatusLabel(cleanStatus);
        var parts = new List<string> { GetPulsarDomainLabel(cleanDomain) };
        if (!string.IsNullOrEmpty(statusLabel)) parts.Add(statusLabel);
        if (rating is > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"★ {Math.Clamp(rating.Value, 1, 10)}/10"));
        if (progress is >= 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"进度 {progress.Value}"));

        return new ChatComposeEmbed
        {
            Type = "work_status",
            DisplayTitle = cleanTitle,
            DisplaySubtitle = string.Join(" · ", parts),
            WirePayload = wire,
        };
    }

    public static ChatComposeEmbed BuildWorkStatusEmbed(
        PulsarCollection collection,
        PulsarCollectionItem item)
    {
        var domain = item.CatalogItem?.Domain ?? collection.Domain ?? "custom";
        return BuildWorkStatusEmbed(
            title: item.DisplayTitle,
            domain: domain,
            status: item.Status,
            rating: item.Rating,
            progress: item.Progress,
            volumeProgress: item.VolumeProgress,
            subtitle: item.DisplaySubtitle,
            note: item.Note,
            collectionId: collection.Id,
            collectionName: collection.Name,
            itemId: item.Id,
            catalogId: item.CatalogId,
            artworkUrl: item.CatalogItem?.ResolvedArtwork ?? collection.ArtworkUrl);
    }

    public static ChatComposeEmbed BuildSurveyEmbed(SnSurvey survey)
    {
        var wire = new Dictionary<string, object?>
        {
            ["type"] = "survey",
            ["id"] = survey.Id.ToString("D"),
            ["title"] = survey.DisplayTitle,
        };

        return new ChatComposeEmbed
        {
            Type = "survey",
            DisplayTitle = survey.DisplayTitle,
            DisplaySubtitle = $"问卷投票 · {survey.StatusLabel}",
            EntityId = survey.Id,
            WirePayload = wire,
        };
    }

    public static ChatComposeEmbed BuildFundEmbed(SnWalletFund fund)
    {
        var wire = new Dictionary<string, object?>
        {
            ["type"] = "fund",
            ["id"] = fund.Id.ToString("D"),
            ["total_amount"] = fund.TotalAmount,
            ["currency"] = fund.Currency,
            ["message"] = fund.Message,
        };

        return new ChatComposeEmbed
        {
            Type = "fund",
            DisplayTitle = string.Create(CultureInfo.InvariantCulture, $"{fund.TotalAmount:0.##} {fund.CurrencyDisplay}"),
            DisplaySubtitle = string.IsNullOrWhiteSpace(fund.Message)
                ? $"支票 · {fund.SplitTypeDisplay}"
                : $"支票 · {fund.Message!.Trim()}",
            EntityId = fund.Id,
            WirePayload = wire,
        };
    }

    public static ChatComposeEmbed BuildLocationEmbed(
        string? name,
        string? address,
        string? wkt)
    {
        var cleanName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        var cleanAddress = string.IsNullOrWhiteSpace(address) ? null : address.Trim();
        var cleanWkt = string.IsNullOrWhiteSpace(wkt) ? null : wkt.Trim();

        var wire = new Dictionary<string, object?>
        {
            ["type"] = "location",
        };
        if (cleanName is not null) wire["name"] = cleanName;
        if (cleanAddress is not null) wire["address"] = cleanAddress;
        if (cleanWkt is not null) wire["wkt"] = cleanWkt;

        var title = cleanName ?? cleanAddress ?? cleanWkt ?? "位置分享";
        var subtitle = cleanName is not null && cleanAddress is not null
            ? cleanAddress
            : cleanWkt;

        return new ChatComposeEmbed
        {
            Type = "location",
            DisplayTitle = title,
            DisplaySubtitle = subtitle,
            LocationName = cleanName,
            LocationAddress = cleanAddress,
            LocationWkt = cleanWkt,
            WirePayload = wire,
        };
    }

    public static ChatComposeEmbed BuildCalendarEventEmbed(SnUserCalendarEvent ev)
    {
        var title = string.IsNullOrWhiteSpace(ev.Title) ? "日程事件" : ev.Title!.Trim();
        var timeText = ev.StartTime?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var wire = new Dictionary<string, object?>
        {
            ["type"] = "calendar_event",
            ["id"] = ev.Id.ToString("D"),
            ["title"] = title,
        };
        if (timeText is not null) wire["start_time"] = timeText;
        if (!string.IsNullOrWhiteSpace(ev.Location)) wire["location"] = ev.Location!.Trim();

        return new ChatComposeEmbed
        {
            Type = "calendar_event",
            DisplayTitle = title,
            DisplaySubtitle = timeText ?? "日程分享",
            EntityId = ev.Id,
            WirePayload = wire,
        };
    }

    /// <summary>
    /// Extracts structured embed descriptors from <see cref="SnChatMessage.Meta"/> so chat bubbles
    /// render rich cards for Survey, 支票, 位置, 日程, and 作品状态.
    /// </summary>
    public static IReadOnlyList<ChatMessageEmbedInfo> ExtractMessageEmbeds(SnChatMessage? message)
    {
        if (message?.Meta is not { Count: > 0 } meta)
        {
            return [];
        }

        var list = new List<ChatMessageEmbedInfo>();
        var seenTypesAndIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (meta.TryGetValue("embeds", out var embedsEl) && embedsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in embedsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var parsed = ParseSingleEmbedObject(item);
                if (parsed is not null)
                {
                    var dedupKey = $"{parsed.Type}:{parsed.EntityId?.ToString("D") ?? parsed.Title}";
                    if (seenTypesAndIds.Add(dedupKey))
                    {
                        list.Add(parsed);
                    }
                }
            }
        }

        // Also check flat meta keys used by some server deployments (survey_id / fund_id / calendar_event_id / location_*).
        if (TryGetGuid(meta, "survey_id", out var surveyId) && seenTypesAndIds.Add($"survey:{surveyId:D}"))
        {
            list.Add(new ChatMessageEmbedInfo("survey", "问卷调查", "点击查看并参与投票", "Survey", null, surveyId, null, null));
        }

        if (TryGetGuid(meta, "fund_id", out var fundId) && seenTypesAndIds.Add($"fund:{fundId:D}"))
        {
            list.Add(new ChatMessageEmbedInfo("fund", "支票信封", "点击查看详情或领取支票", "支票", null, fundId, null, null));
        }

        if (TryGetGuid(meta, "calendar_event_id", out var eventId) && seenTypesAndIds.Add($"calendar_event:{eventId:D}"))
        {
            list.Add(new ChatMessageEmbedInfo("calendar_event", "共享日程", "点击查看日程详情", "日程", null, eventId, null, null));
        }

        var locName = TryGetString(meta, "location_name");
        var locAddr = TryGetString(meta, "location_address");
        var locWkt = TryGetString(meta, "location_wkt");
        if ((!string.IsNullOrWhiteSpace(locName) || !string.IsNullOrWhiteSpace(locAddr) || !string.IsNullOrWhiteSpace(locWkt))
            && seenTypesAndIds.Add($"location:{locName ?? locAddr ?? locWkt}"))
        {
            var title = locName ?? locAddr ?? "位置分享";
            var sub = locName is not null ? locAddr : null;
            var coords = TryParsePointWkt(locWkt, out var lat, out var lon)
                ? string.Create(CultureInfo.InvariantCulture, $"{lat:0.####}, {lon:0.####}")
                : null;
            list.Add(new ChatMessageEmbedInfo(
                "location",
                title,
                sub,
                "位置",
                coords,
                null,
                BuildMapUrl(locWkt, locName, locAddr),
                null));
        }

        return list;
    }

    private static ChatMessageEmbedInfo? ParseSingleEmbedObject(JsonElement obj)
    {
        var type = TryGetObjString(obj, "type")?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(type))
        {
            return null;
        }

        Guid? entityId = null;
        if (TryGetObjString(obj, "id") is { } rawId && Guid.TryParse(rawId, out var gid) && gid != Guid.Empty)
        {
            entityId = gid;
        }

        switch (type)
        {
            case "survey":
            {
                var title = TryGetObjString(obj, "title") ?? "问卷调查";
                return new ChatMessageEmbedInfo(
                    "survey",
                    title,
                    "点击查看选项并参与投票",
                    "Survey",
                    null,
                    entityId,
                    null,
                    null);
            }

            case "fund":
            {
                var currency = SnWalletFund.FormatCurrencyLabel(TryGetObjString(obj, "currency"));
                string title;
                if (obj.TryGetProperty("total_amount", out var amtEl) && amtEl.TryGetDecimal(out var amt) && amt > 0)
                {
                    title = string.Create(CultureInfo.InvariantCulture, $"{amt:0.##} {currency}");
                }
                else
                {
                    title = "支票信封";
                }

                var msg = TryGetObjString(obj, "message");
                return new ChatMessageEmbedInfo(
                    "fund",
                    title,
                    string.IsNullOrWhiteSpace(msg) ? "点击查看支票详情或领取" : $"“{msg}”",
                    "支票",
                    "点击查看 / 领取",
                    entityId,
                    null,
                    null);
            }

            case "location":
            {
                var name = TryGetObjString(obj, "name");
                var address = TryGetObjString(obj, "address");
                var wkt = TryGetObjString(obj, "wkt");
                var title = name ?? address ?? "位置分享";
                var sub = name is not null ? address : null;
                var coords = TryParsePointWkt(wkt, out var lat, out var lon)
                    ? string.Create(CultureInfo.InvariantCulture, $"{lat:0.####}, {lon:0.####}")
                    : null;
                return new ChatMessageEmbedInfo(
                    "location",
                    title,
                    sub,
                    "位置",
                    coords,
                    null,
                    BuildMapUrl(wkt, name, address),
                    null);
            }

            case "calendar_event":
            {
                var title = TryGetObjString(obj, "title") ?? "共享日程";
                var startTime = TryGetObjString(obj, "start_time");
                var location = TryGetObjString(obj, "location");
                var sub = !string.IsNullOrWhiteSpace(startTime) && !string.IsNullOrWhiteSpace(location)
                    ? $"{startTime} · {location}"
                    : (startTime ?? location ?? "点击查看日程详情");
                return new ChatMessageEmbedInfo(
                    "calendar_event",
                    title,
                    sub,
                    "日程",
                    null,
                    entityId,
                    null,
                    null);
            }

            case "work_status":
            {
                var domain = GetPulsarDomainLabel(TryGetObjString(obj, "domain"));
                var title = TryGetObjString(obj, "title") ?? "作品状态";
                var subtitle = TryGetObjString(obj, "subtitle");
                var status = GetPulsarStatusLabel(TryGetObjString(obj, "status"));
                var note = TryGetObjString(obj, "note");
                var artwork = TryGetObjString(obj, "artwork");
                var chips = new List<string>();
                if (!string.IsNullOrEmpty(status)) chips.Add(status);
                if (obj.TryGetProperty("rating", out var rEl) && rEl.TryGetInt32(out var rating) && rating > 0)
                {
                    chips.Add(string.Create(CultureInfo.InvariantCulture, $"★ {rating}/10"));
                }

                if (obj.TryGetProperty("progress", out var pEl) && pEl.TryGetInt32(out var progress) && progress >= 0)
                {
                    if (obj.TryGetProperty("volume_progress", out var vEl) && vEl.TryGetInt32(out var vol) && vol > 0)
                    {
                        chips.Add(string.Create(CultureInfo.InvariantCulture, $"{vol} 卷 · 进度 {progress}"));
                    }
                    else
                    {
                        chips.Add(string.Create(CultureInfo.InvariantCulture, $"进度 {progress}"));
                    }
                }

                var subLine = !string.IsNullOrWhiteSpace(subtitle)
                    ? (chips.Count > 0 ? $"{subtitle} · {string.Join(" · ", chips)}" : subtitle)
                    : (chips.Count > 0 ? string.Join(" · ", chips) : null);

                return new ChatMessageEmbedInfo(
                    "work_status",
                    title,
                    subLine,
                    $"作品状态 · {domain}",
                    note,
                    entityId,
                    null,
                    artwork);
            }

            default:
                return null;
        }
    }

    private static bool TryGetGuid(Dictionary<string, JsonElement> meta, string key, out Guid id)
    {
        id = Guid.Empty;
        return meta.TryGetValue(key, out var el)
               && el.ValueKind == JsonValueKind.String
               && Guid.TryParse(el.GetString(), out id)
               && id != Guid.Empty;
    }

    private static string? TryGetString(Dictionary<string, JsonElement> meta, string key)
    {
        if (!meta.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var s = el.GetString()?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    private static string? TryGetObjString(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var s = el.GetString()?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }
}
