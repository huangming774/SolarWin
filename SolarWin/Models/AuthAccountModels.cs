using System.Text.Json.Serialization;

namespace SolarWin.Models;

/// <summary>POST /stargate/accounts (OpenAPI AccountCreateRequest).</summary>
public sealed class AccountCreateRequest
{
    [JsonPropertyName("name")]
    public required string Name { get; set; }

    [JsonPropertyName("nick")]
    public required string Nick { get; set; }

    [JsonPropertyName("email")]
    public required string Email { get; set; }

    [JsonPropertyName("password")]
    public required string Password { get; set; }

    [JsonPropertyName("captcha_token")]
    public required string CaptchaToken { get; set; }

    [JsonPropertyName("language")]
    public string? Language { get; set; }

    [JsonPropertyName("affiliation_spell")]
    public string? AffiliationSpell { get; set; }
}

/// <summary>POST /stargate/auth/recover (OpenAPI RecoveryRequest).</summary>
public sealed class RecoveryRequest
{
    [JsonPropertyName("account")]
    public required string Account { get; set; }

    [JsonPropertyName("recovery_code")]
    public required string RecoveryCode { get; set; }

    [JsonPropertyName("captcha_token")]
    public required string CaptchaToken { get; set; }

    [JsonPropertyName("device_id")]
    public required string DeviceId { get; set; }

    [JsonPropertyName("device_name")]
    public string? DeviceName { get; set; }

    [JsonPropertyName("platform")]
    public ClientPlatform Platform { get; set; } = ClientPlatform.Windows;
}

/// <summary>GET /stargate/auth/captcha.</summary>
public sealed class CaptchaConfigResponse
{
    [JsonPropertyName("provider")]
    public string? Provider { get; set; }

    /// <summary>hCaptcha / reCAPTCHA site key (OpenAPI field name api_key).</summary>
    [JsonPropertyName("api_key")]
    public string? ApiKey { get; set; }

    [JsonPropertyName("site_key")]
    public string? SiteKey { get; set; }

    [JsonIgnore]
    public string ResolvedSiteKey => SiteKey ?? ApiKey ?? string.Empty;

    [JsonIgnore]
    public bool IsHCaptcha =>
        string.Equals(Provider, "hcaptcha", StringComparison.OrdinalIgnoreCase)
        || string.IsNullOrWhiteSpace(Provider);
}

/// <summary>POST /stargate/auth/captcha/verify.</summary>
public sealed class CaptchaVerifyRequest
{
    [JsonPropertyName("token")]
    public string? Token { get; set; }
}

/// <summary>Contact verification body (client convention; OpenAPI body optional).</summary>
public sealed class ContactVerifyRequest
{
    [JsonPropertyName("code")]
    public string? Code { get; set; }
}
