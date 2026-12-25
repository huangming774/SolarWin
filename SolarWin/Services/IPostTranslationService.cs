using SolarWin.Helpers;

namespace SolarWin.Services;

public readonly record struct PostTranslationConfig(
    string ApiUrl,
    string ApiKey,
    string ModelName)
{
    public bool IsConfigured => PostTranslationRules.IsAiConfigured(ApiUrl, ApiKey, ModelName);
}

public sealed record PostTranslationResult(
    bool Ok,
    string? Text,
    string? ModelName,
    string? Error)
{
    public static PostTranslationResult Success(string text, string? modelName)
        => new(true, text, modelName, null);

    public static PostTranslationResult Fail(string error, string? modelName = null)
        => new(false, null, modelName, error);
}

/// <summary>
/// Translates English Sphere posts into Simplified Chinese via the user's configured
/// OpenAI-compatible AI endpoint, with SSE streaming and bounded in-memory caching.
/// </summary>
public interface IPostTranslationService
{
    bool IsConfigured { get; }

    bool TryGetCached(string sourceText, out PostTranslationResult cached);

    Task<PostTranslationResult> TranslateAsync(
        string sourceText,
        Action<string>? onProgress = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);
}
