using System.Text.Json.Serialization;

namespace SolarWin.Models;

/// <summary>Saved desktop session profile (multi-account switcher).</summary>
public sealed class SavedAccountProfile
{
    [JsonPropertyName("account_id")]
    public Guid AccountId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("nick")]
    public string? Nick { get; set; }

    [JsonPropertyName("last_used_at")]
    public DateTimeOffset LastUsedAt { get; set; }

    [JsonIgnore]
    public string DisplayLabel
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Nick) && !string.IsNullOrWhiteSpace(Name))
            {
                return $"{Nick} (@{Name})";
            }

            return Nick ?? Name ?? AccountId.ToString("D")[..8];
        }
    }

    [JsonIgnore]
    public string Initials
    {
        get
        {
            var src = !string.IsNullOrWhiteSpace(Nick) ? Nick : Name;
            return string.IsNullOrWhiteSpace(src) ? "?" : src.Trim()[..1].ToUpperInvariant();
        }
    }

    [JsonIgnore]
    public string LastUsedText =>
        LastUsedAt == default
            ? string.Empty
            : $"上次使用：{LastUsedAt.ToLocalTime():yyyy-MM-dd HH:mm}";
}
