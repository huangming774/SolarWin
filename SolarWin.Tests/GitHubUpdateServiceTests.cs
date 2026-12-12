using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using SolarWin.Helpers;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class GitHubUpdateServiceTests
{
    [Theory]
    [InlineData("2.0.3", "v2.0.4", true)]
    [InlineData("2.0.3", "v2.0.10", true)]
    [InlineData("2.0.3", "v2.1.0", true)]
    [InlineData("2.0.3", "v3.0.0", true)]
    [InlineData("2.0.3-beta.1", "v2.0.3", true)]
    [InlineData("2.0.3-beta.1", "v2.0.3-beta.2", true)]
    [InlineData("2.0.3", "v2.0.3", false)]
    [InlineData("2.0.3", "2.0.3.0", false)]
    [InlineData("2.0.3", "v2.0.2", false)]
    [InlineData("2.0.3", "v2.0.3-rc.1", false)]
    [InlineData("2.0.3", "not-a-version", false)]
    public void IsNewerVersion_ComparesVersionsCorrectly(string current, string candidate, bool expected)
    {
        Assert.Equal(expected, AppVersionHelper.IsNewerVersion(current, candidate));
    }

    [Fact]
    public void PickMatchingAsset_MatchesArchitectureAndSkipsChecksums()
    {
        var assets = new[]
        {
            new GitHubReleaseAssetInfo("SHA256SUMS-x64.txt", "https://example.com/sha.txt", 128),
            new GitHubReleaseAssetInfo("win-arm64.zip", "https://example.com/arm64.zip", 500_000_000),
            new GitHubReleaseAssetInfo("win-x64.zip", "https://example.com/x64.zip", 540_000_000),
            new GitHubReleaseAssetInfo("win-x86.zip", "https://example.com/x86.zip", 460_000_000),
        };

        Assert.Equal("win-x64.zip", GitHubUpdateService.PickMatchingAsset(assets, Architecture.X64)?.Name);
        Assert.Equal("win-x86.zip", GitHubUpdateService.PickMatchingAsset(assets, Architecture.X86)?.Name);
        Assert.Equal("win-arm64.zip", GitHubUpdateService.PickMatchingAsset(assets, Architecture.Arm64)?.Name);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_ReturnsUpdateWhenRemoteTagIsNewer()
    {
        const string payload = """
        {
          "tag_name": "v2.1.0",
          "name": "SolarWin v2.1.0",
          "body": "修复若干问题并优化体验",
          "html_url": "https://github.com/huangming774/SolarWin/releases/tag/v2.1.0",
          "draft": false,
          "prerelease": false,
          "published_at": "2026-12-12T04:00:00Z",
          "assets": [
            {
              "name": "win-x64.zip",
              "browser_download_url": "https://github.com/huangming774/SolarWin/releases/download/v2.1.0/win-x64.zip",
              "size": 524288000
            },
            {
              "name": "win-arm64.zip",
              "browser_download_url": "https://github.com/huangming774/SolarWin/releases/download/v2.1.0/win-arm64.zip",
              "size": 510000000
            },
            {
              "name": "win-x86.zip",
              "browser_download_url": "https://github.com/huangming774/SolarWin/releases/download/v2.1.0/win-x86.zip",
              "size": 480000000
            }
          ]
        }
        """;

        var service = new GitHubUpdateService(new StubHttpClientFactory(HttpStatusCode.OK, payload), "2.0.3");
        var result = await service.CheckForUpdatesAsync();

        Assert.True(result.IsSuccess);
        Assert.True(result.HasUpdate);
        Assert.Equal("v2.1.0", result.LatestVersion);
        Assert.Equal("修复若干问题并优化体验", result.ReleaseNotes);
        Assert.NotNull(result.MatchingAssetName);
        Assert.NotNull(result.MatchingAssetUrl);
        Assert.Same(result, service.LastResult);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_ReturnsUpToDateWhenVersionMatchesOrOlder()
    {
        const string payload = """
        {
          "tag_name": "v2.0.2",
          "name": "v2.0.2",
          "body": "Old release",
          "html_url": "https://github.com/huangming774/SolarWin/releases/tag/v2.0.2",
          "draft": false,
          "prerelease": false,
          "assets": []
        }
        """;

        var service = new GitHubUpdateService(new StubHttpClientFactory(HttpStatusCode.OK, payload), "2.0.3");
        var result = await service.CheckForUpdatesAsync();

        Assert.True(result.IsSuccess);
        Assert.False(result.HasUpdate);
        Assert.Equal("v2.0.2", result.LatestVersion);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_HandlesRateLimitGracefully()
    {
        var service = new GitHubUpdateService(new StubHttpClientFactory(HttpStatusCode.Forbidden, "{}"), "2.0.3");
        var result = await service.CheckForUpdatesAsync();

        Assert.False(result.IsSuccess);
        Assert.False(result.HasUpdate);
        Assert.Contains("受限", result.ErrorMessage);
    }

    private sealed class StubHttpClientFactory(HttpStatusCode statusCode, string body) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler(statusCode, body));
    }

    private sealed class StubHandler(HttpStatusCode statusCode, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            return Task.FromResult(resp);
        }
    }
}
