using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using SolarWin.Helpers;

namespace SolarWin.Services;

/// <summary>Checks GitHub Releases for newer SolarWin versions.</summary>
public sealed class GitHubUpdateService : IGitHubUpdateService
{
    public const string HttpClientName = "GitHubUpdate";
    public const string RepositoryOwner = "huangming774";
    public const string RepositoryName = "SolarWin";
    public const string RepositoryHtmlUrl = $"https://github.com/{RepositoryOwner}/{RepositoryName}";
    public const string RepositoryReleasesUrl = $"{RepositoryHtmlUrl}/releases";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepositoryOwner}/{RepositoryName}/releases/latest";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private int _promptedThisSession;

    public GitHubUpdateService(IHttpClientFactory httpClientFactory)
        : this(httpClientFactory, null)
    {
    }

    internal GitHubUpdateService(IHttpClientFactory httpClientFactory, string? currentVersionOverride)
    {
        _httpClientFactory = httpClientFactory;
        CurrentVersion = string.IsNullOrWhiteSpace(currentVersionOverride)
            ? AppVersionHelper.ResolveCurrentVersion()
            : currentVersionOverride.Trim();
    }

    public string CurrentVersion { get; }

    public string RepositoryUrl => RepositoryHtmlUrl;

    public GitHubUpdateCheckResult? LastResult { get; private set; }

    public bool HasPromptedThisSession => Volatile.Read(ref _promptedThisSession) != 0;

    public void MarkPromptedThisSession() => Interlocked.Exchange(ref _promptedThisSession, 1);

    public async Task<GitHubUpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.GetAsync(LatestReleaseApiUrl, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                var emptyResult = new GitHubUpdateCheckResult(
                    IsSuccess: true,
                    HasUpdate: false,
                    CurrentVersion: CurrentVersion,
                    LatestVersion: AppVersionHelper.NormalizeTagDisplay(CurrentVersion),
                    ReleasePageUrl: RepositoryReleasesUrl);
                LastResult = emptyResult;
                return emptyResult;
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                var rateLimited = new GitHubUpdateCheckResult(
                    IsSuccess: false,
                    HasUpdate: false,
                    CurrentVersion: CurrentVersion,
                    ReleasePageUrl: RepositoryReleasesUrl,
                    ErrorMessage: "GitHub API 访问受限，请稍后再试");
                LastResult = rateLimited;
                return rateLimited;
            }

            if (!response.IsSuccessStatusCode)
            {
                var failed = new GitHubUpdateCheckResult(
                    IsSuccess: false,
                    HasUpdate: false,
                    CurrentVersion: CurrentVersion,
                    ReleasePageUrl: RepositoryReleasesUrl,
                    ErrorMessage: $"服务器返回 HTTP {(int)response.StatusCode}");
                LastResult = failed;
                return failed;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var release = JsonSerializer.Deserialize<GitHubReleaseDto>(json, JsonOptions);
            if (release is null || string.IsNullOrWhiteSpace(release.TagName))
            {
                var invalid = new GitHubUpdateCheckResult(
                    IsSuccess: false,
                    HasUpdate: false,
                    CurrentVersion: CurrentVersion,
                    ReleasePageUrl: RepositoryReleasesUrl,
                    ErrorMessage: "未能解析 GitHub 发布信息");
                LastResult = invalid;
                return invalid;
            }

            var latestDisplay = AppVersionHelper.NormalizeTagDisplay(release.TagName);
            var hasUpdate = !release.Draft
                && !release.Prerelease
                && AppVersionHelper.IsNewerVersion(CurrentVersion, release.TagName);

            var assets = (release.Assets ?? [])
                .Where(a => !string.IsNullOrWhiteSpace(a.Name) && !string.IsNullOrWhiteSpace(a.BrowserDownloadUrl))
                .Select(a => new GitHubReleaseAssetInfo(a.Name!, a.BrowserDownloadUrl!, a.Size))
                .ToList();

            var matched = PickMatchingAsset(assets, RuntimeInformation.ProcessArchitecture);
            var releaseUrl = string.IsNullOrWhiteSpace(release.HtmlUrl) ? RepositoryReleasesUrl : release.HtmlUrl!;

            var result = new GitHubUpdateCheckResult(
                IsSuccess: true,
                HasUpdate: hasUpdate,
                CurrentVersion: CurrentVersion,
                LatestVersion: latestDisplay,
                ReleaseTitle: string.IsNullOrWhiteSpace(release.Name) ? latestDisplay : release.Name!.Trim(),
                ReleaseNotes: release.Body?.Trim(),
                ReleasePageUrl: releaseUrl,
                MatchingAssetName: matched?.Name,
                MatchingAssetUrl: matched?.DownloadUrl,
                MatchingAssetSizeBytes: matched?.SizeBytes,
                PublishedAt: release.PublishedAt);
            LastResult = result;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            var timedOut = new GitHubUpdateCheckResult(
                IsSuccess: false,
                HasUpdate: false,
                CurrentVersion: CurrentVersion,
                ReleasePageUrl: RepositoryReleasesUrl,
                ErrorMessage: "连接 GitHub 超时，请检查网络或代理设置");
            LastResult = timedOut;
            return timedOut;
        }
        catch (HttpRequestException ex)
        {
            var netError = new GitHubUpdateCheckResult(
                IsSuccess: false,
                HasUpdate: false,
                CurrentVersion: CurrentVersion,
                ReleasePageUrl: RepositoryReleasesUrl,
                ErrorMessage: "无法连接 GitHub：" + ex.Message);
            LastResult = netError;
            return netError;
        }
        catch (Exception ex)
        {
            var unknown = new GitHubUpdateCheckResult(
                IsSuccess: false,
                HasUpdate: false,
                CurrentVersion: CurrentVersion,
                ReleasePageUrl: RepositoryReleasesUrl,
                ErrorMessage: "检查更新失败：" + ex.Message);
            LastResult = unknown;
            return unknown;
        }
    }

    /// <summary>Selects the best installer/archive asset matching the current Windows architecture.</summary>
    public static GitHubReleaseAssetInfo? PickMatchingAsset(
        IReadOnlyList<GitHubReleaseAssetInfo> assets,
        Architecture arch)
    {
        if (assets.Count == 0)
        {
            return null;
        }

        var archToken = arch switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "x64",
        };

        var candidates = assets
            .Where(a =>
                !a.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) &&
                !a.Name.EndsWith(".cer", StringComparison.OrdinalIgnoreCase) &&
                !a.Name.EndsWith(".appxsym", StringComparison.OrdinalIgnoreCase) &&
                a.Name.Contains(archToken, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (candidates.Count == 0)
        {
            return null;
        }

        // Prefer MSIX or ZIP package for the matching architecture.
        return candidates.FirstOrDefault(a => a.Name.EndsWith(".msix", StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            ?? candidates[0];
    }

    private sealed class GitHubReleaseDto
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("body")]
        public string? Body { get; set; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; set; }

        [JsonPropertyName("draft")]
        public bool Draft { get; set; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; set; }

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; set; }

        [JsonPropertyName("assets")]
        public List<GitHubReleaseAssetDto>? Assets { get; set; }
    }

    private sealed class GitHubReleaseAssetDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }
    }
}
