namespace SolarWin.Helpers;

/// <summary>User preferences for desktop shell (tray, notifications, close behavior).</summary>
public static class AppSettings
{
    private const string MinimizeToTrayKey = "MinimizeToTray";
    private const string CloseToTrayKey = "CloseToTray";
    private const string SystemNotificationsKey = "UseSystemNotifications";
    private const string ProtocolRegisteredKey = "ProtocolRegistered";
    private const string FileThumbnailMaxConcurrencyKey = "FileThumbnailMaxConcurrency";
    private const string McpEnabledKey = "McpEnabled";
    private const string McpPortKey = "McpPort";
    private const string McpAccessTokenKey = "McpAccessToken";
    private const string LuckinMcpEndpointKey = "LuckinMcpEndpoint";
    private const string LuckinLastCityKey = "LuckinLastCity";
    private const string CheckUpdatesOnStartupKey = "CheckUpdatesOnStartup";
    private const string SkippedUpdateVersionKey = "SkippedUpdateVersion";
    private const string IntroWelcomeSeenKey = "IntroWelcomeSeen";
    private const string IntroLastSeenVersionKey = "IntroLastSeenVersion";

    public static bool MinimizeToTray
    {
        get => SettingsStore.GetString(MinimizeToTrayKey) is not "0";
        set => SettingsStore.SetString(MinimizeToTrayKey, value ? "1" : "0");
    }

    public static bool CloseToTray
    {
        get => SettingsStore.GetString(CloseToTrayKey) is not "0";
        set => SettingsStore.SetString(CloseToTrayKey, value ? "1" : "0");
    }

    public static bool UseSystemNotifications
    {
        get => SettingsStore.GetString(SystemNotificationsKey) is not "0";
        set => SettingsStore.SetString(SystemNotificationsKey, value ? "1" : "0");
    }

    private const string ChatMessageNotificationsKey = "ChatMessageNotifications";

    /// <summary>Popup when a DM/group message arrives while in tray / other page (default on).</summary>
    public static bool ChatMessageNotifications
    {
        get => SettingsStore.GetString(ChatMessageNotificationsKey) is not "0";
        set => SettingsStore.SetString(ChatMessageNotificationsKey, value ? "1" : "0");
    }

    public static bool ProtocolRegisteredOnce
    {
        get => SettingsStore.GetString(ProtocolRegisteredKey) == "1";
        set => SettingsStore.SetString(ProtocolRegisteredKey, value ? "1" : "0");
    }

    /// <summary>Maximum concurrent file thumbnail jobs.</summary>
    public static int FileThumbnailMaxConcurrency
    {
        get
        {
            var raw = SettingsStore.GetString(FileThumbnailMaxConcurrencyKey);
            return int.TryParse(raw, out var value) ? Math.Clamp(value, 1, 16) : 4;
        }
        set => SettingsStore.SetString(FileThumbnailMaxConcurrencyKey, Math.Clamp(value, 1, 16).ToString());
    }

    /// <summary>Whether the local MCP bridge should be started. Disabled by default.</summary>
    public static bool McpEnabled
    {
        get => SettingsStore.GetString(McpEnabledKey) == "1";
        set => SettingsStore.SetString(McpEnabledKey, value ? "1" : "0");
    }

    /// <summary>Loopback-only MCP port. Invalid values fall back to 49321.</summary>
    public static int McpPort
    {
        get
        {
            var raw = SettingsStore.GetString(McpPortKey);
            return int.TryParse(raw, out var value) && value is >= 1024 and <= 65535 ? value : 49321;
        }
        set => SettingsStore.SetString(McpPortKey, Math.Clamp(value, 1024, 65535).ToString());
    }

    /// <summary>Per-install bearer token used by local MCP clients.</summary>
    public static string McpAccessToken
    {
        get
        {
            var token = SettingsStore.GetString(McpAccessTokenKey);
            if (!string.IsNullOrWhiteSpace(token))
            {
                return token;
            }

            token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            SettingsStore.SetString(McpAccessTokenKey, token);
            return token;
        }
    }

    public const string DefaultLuckinMcpEndpoint = "https://gwmcp.lkcoffee.com/order/user/mcp";

    public static string LuckinMcpEndpoint
    {
        get
        {
            var raw = SettingsStore.GetString(LuckinMcpEndpointKey);
            return string.IsNullOrWhiteSpace(raw) ? DefaultLuckinMcpEndpoint : raw.Trim();
        }
        set
        {
            var trimmed = value?.Trim();
            SettingsStore.SetString(
                LuckinMcpEndpointKey,
                string.IsNullOrWhiteSpace(trimmed) ? DefaultLuckinMcpEndpoint : trimmed);
        }
    }

    public static string LuckinLastCity
    {
        get => SettingsStore.GetString(LuckinLastCityKey) ?? string.Empty;
        set => SettingsStore.SetString(LuckinLastCityKey, value?.Trim() ?? string.Empty);
    }

    /// <summary>Whether to automatically check GitHub Releases for updates when the app opens (default on).</summary>
    public static bool CheckUpdatesOnStartup
    {
        get => SettingsStore.GetString(CheckUpdatesOnStartupKey) is not "0";
        set => SettingsStore.SetString(CheckUpdatesOnStartupKey, value ? "1" : "0");
    }

    /// <summary>Optional release tag skipped by the user for automatic startup prompts.</summary>
    public static string SkippedUpdateVersion
    {
        get => SettingsStore.GetString(SkippedUpdateVersionKey) ?? string.Empty;
        set => SettingsStore.SetString(SkippedUpdateVersionKey, value?.Trim() ?? string.Empty);
    }

    /// <summary>Whether the first-run welcome tour has already been shown (finished or skipped).</summary>
    public static bool IntroWelcomeSeen
    {
        get => SettingsStore.GetString(IntroWelcomeSeenKey) == "1";
        set => SettingsStore.SetString(IntroWelcomeSeenKey, value ? "1" : "0");
    }

    /// <summary>App version whose "what's new" deck was last shown (finished or skipped).</summary>
    public static string IntroLastSeenVersion
    {
        get => SettingsStore.GetString(IntroLastSeenVersionKey) ?? string.Empty;
        set => SettingsStore.SetString(IntroLastSeenVersionKey, value?.Trim() ?? string.Empty);
    }

    // —— OpenAI-compatible AI chat (user-configured endpoint; no baked-in defaults) ——
    private const string AiApiUrlKey = "AiApiUrl";
    private const string AiApiKeyKey = "AiApiKey";
    private const string AiModelNameKey = "AiModelName";
    private const string AiReasoningEffortKey = "AiReasoningEffort";
    private const string AiUse1MContextKey = "AiUse1MContext";
    private const string AiAllowLocalChatAccessKey = "AiAllowLocalChatAccess";

    /// <summary>Base URL or full chat/completions URL. Empty until user configures.</summary>
    public static string AiApiUrl
    {
        get => SettingsStore.GetString(AiApiUrlKey) ?? string.Empty;
        set
        {
            var normalized = value?.Trim() ?? string.Empty;
            var previous = SettingsStore.GetString(AiApiUrlKey) ?? string.Empty;
            SettingsStore.SetString(AiApiUrlKey, normalized);
            if (!string.Equals(previous, normalized, StringComparison.Ordinal))
            {
                AiConfigurationChanged?.Invoke(null, EventArgs.Empty);
            }
        }
    }

    public static string AiApiKey
    {
        get => SettingsStore.GetString(AiApiKeyKey) ?? string.Empty;
        set
        {
            var normalized = value ?? string.Empty;
            var previous = SettingsStore.GetString(AiApiKeyKey) ?? string.Empty;
            SettingsStore.SetString(AiApiKeyKey, normalized);
            if (!string.Equals(previous, normalized, StringComparison.Ordinal))
            {
                AiConfigurationChanged?.Invoke(null, EventArgs.Empty);
            }
        }
    }

    /// <summary>Model id; empty until user fills it (no default model).</summary>
    public static string AiModelName
    {
        get => SettingsStore.GetString(AiModelNameKey) ?? string.Empty;
        set
        {
            var normalized = value?.Trim() ?? string.Empty;
            var previous = SettingsStore.GetString(AiModelNameKey) ?? string.Empty;
            SettingsStore.SetString(AiModelNameKey, normalized);
            if (!string.Equals(previous, normalized, StringComparison.Ordinal))
            {
                AiConfigurationChanged?.Invoke(null, EventArgs.Empty);
            }
        }
    }

    /// <summary>True when the user has configured an AI endpoint URL, API key, and model name.</summary>
    public static bool IsAiConfigured =>
        PostTranslationRules.IsAiConfigured(AiApiUrl, AiApiKey, AiModelName);

    /// <summary>Raised whenever <see cref="AiApiUrl"/>, <see cref="AiApiKey"/>, or <see cref="AiModelName"/> changes.</summary>
    public static event EventHandler? AiConfigurationChanged;

    /// <summary>low | medium | high | empty (omit from request).</summary>
    public static string AiReasoningEffort
    {
        get => SettingsStore.GetString(AiReasoningEffortKey) ?? string.Empty;
        set => SettingsStore.SetString(AiReasoningEffortKey, value?.Trim() ?? string.Empty);
    }

    /// <summary>When true, keep full history and request long-context friendly options.</summary>
    public static bool AiUse1MContext
    {
        get => SettingsStore.GetString(AiUse1MContextKey) == "1";
        set => SettingsStore.SetString(AiUse1MContextKey, value ? "1" : "0");
    }

    /// <summary>
    /// When true (and signed in) the AI may read local chat history through read-only tools and
    /// quick actions. Off by default: nothing local is read or sent until the user turns it on.
    /// </summary>
    public static bool AiAllowLocalChatAccess
    {
        get => SettingsStore.GetString(AiAllowLocalChatAccessKey) == "1";
        set => SettingsStore.SetString(AiAllowLocalChatAccessKey, value ? "1" : "0");
    }

    // —— Chat notification tiers (quiet hours + keywords) ——
    private const string ChatQuietHoursEnabledKey = "ChatQuietHoursEnabled";
    private const string ChatQuietHoursStartKey = "ChatQuietHoursStart";
    private const string ChatQuietHoursEndKey = "ChatQuietHoursEnd";
    private const string ChatNotificationKeywordsKey = "ChatNotificationKeywords";

    /// <summary>Daily quiet hours for chat popups (default off).</summary>
    public static bool ChatQuietHoursEnabled
    {
        get => SettingsStore.GetString(ChatQuietHoursEnabledKey) == "1";
        set => SettingsStore.SetString(ChatQuietHoursEnabledKey, value ? "1" : "0");
    }

    /// <summary>Quiet hours start as local time of day. Invalid stored values fall back to 23:00.</summary>
    public static TimeSpan ChatQuietHoursStart
    {
        get => ParseClock(SettingsStore.GetString(ChatQuietHoursStartKey), new TimeSpan(23, 0, 0));
        set => SettingsStore.SetString(ChatQuietHoursStartKey, FormatClock(value));
    }

    /// <summary>Quiet hours end as local time of day. Invalid stored values fall back to 08:00.</summary>
    public static TimeSpan ChatQuietHoursEnd
    {
        get => ParseClock(SettingsStore.GetString(ChatQuietHoursEndKey), new TimeSpan(8, 0, 0));
        set => SettingsStore.SetString(ChatQuietHoursEndKey, FormatClock(value));
    }

    /// <summary>
    /// Raw multi-line keyword list (one keyword per line). Named with a Text suffix on purpose:
    /// a same-named property would shadow the ChatNotificationKeywords helper class in this namespace.
    /// </summary>
    public static string ChatNotificationKeywordsText
    {
        get => SettingsStore.GetString(ChatNotificationKeywordsKey) ?? string.Empty;
        set => SettingsStore.SetString(ChatNotificationKeywordsKey, value ?? string.Empty);
    }

    private static TimeSpan ParseClock(string? raw, TimeSpan fallback)
    {
        if (raw is { Length: 5 }
            && raw[2] == ':'
            && int.TryParse(raw[..2], out var hours)
            && int.TryParse(raw[3..], out var minutes)
            && hours is >= 0 and <= 23
            && minutes is >= 0 and <= 59)
        {
            return new TimeSpan(hours, minutes, 0);
        }

        return fallback;
    }

    private static string FormatClock(TimeSpan value)
        => $"{Math.Clamp(value.Hours, 0, 23):00}:{Math.Clamp(value.Minutes, 0, 59):00}";
}
