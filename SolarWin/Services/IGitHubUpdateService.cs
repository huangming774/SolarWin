namespace SolarWin.Services;

public sealed record GitHubReleaseAssetInfo(
    string Name,
    string DownloadUrl,
    long SizeBytes);

public sealed record GitHubUpdateCheckResult(
    bool IsSuccess,
    bool HasUpdate,
    string CurrentVersion,
    string? LatestVersion = null,
    string? ReleaseTitle = null,
    string? ReleaseNotes = null,
    string? ReleasePageUrl = null,
    string? MatchingAssetName = null,
    string? MatchingAssetUrl = null,
    long? MatchingAssetSizeBytes = null,
    DateTimeOffset? PublishedAt = null,
    string? ErrorMessage = null)
{
    public string PreferredOpenUrl =>
        !string.IsNullOrWhiteSpace(MatchingAssetUrl)
            ? MatchingAssetUrl!
            : (!string.IsNullOrWhiteSpace(ReleasePageUrl)
                ? ReleasePageUrl!
                : GitHubUpdateService.RepositoryReleasesUrl);

    public string FormattedAssetSize => MatchingAssetSizeBytes is { } bytes and > 0
        ? bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024d:0.#} KB",
            < 1024L * 1024 * 1024 => $"{bytes / (1024d * 1024):0.#} MB",
            _ => $"{bytes / (1024d * 1024 * 1024):0.##} GB",
        }
        : string.Empty;
}

public interface IGitHubUpdateService
{
    string CurrentVersion { get; }

    string RepositoryUrl { get; }

    GitHubUpdateCheckResult? LastResult { get; }

    bool HasPromptedThisSession { get; }

    void MarkPromptedThisSession();

    Task<GitHubUpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default);
}
