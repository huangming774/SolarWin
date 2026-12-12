using System.Collections.Concurrent;
using System.Net;
using SolarWin.Helpers;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class VideoMediaCacheSessionTests
{
    [Fact]
    public async Task WaitingPublicationRechecksScopeInsideTheTransitionGate()
    {
        var account = Guid.NewGuid();
        var gate = new AuthSessionGate();
        var session = new MediaSession(gate, new TestTokens(), () => account, () => account);
        var scope = session.Capture()!.Value;
        var wrote = false;

        await gate.Mutex.WaitAsync();
        Task<bool> publication;
        try
        {
            publication = session.PublishAsync(scope, () => wrote = true, CancellationToken.None).AsTask();
            gate.BeginTransition();
            gate.EndTransition();
        }
        finally { gate.Mutex.Release(); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publication);
        Assert.False(wrote);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchingAccountsDiscardsInFlightAndQueuedVideos(bool returnToOriginalAccount)
    {
        var firstAccount = Guid.NewGuid();
        var secondAccount = Guid.NewGuid();
        var activeAccount = firstAccount;
        var gate = new AuthSessionGate();
        var tokens = new TestTokens { AccessToken = "first" };
        var session = new MediaSession(gate, tokens, () => activeAccount, () => activeAccount);
        using var handler = new BlockingHandler();
        using var client = new HttpClient(handler, disposeHandler: false);
        var root = Path.Combine(Path.GetTempPath(), "solarwin-video-" + Guid.NewGuid().ToString("N"));
        var cache = new VideoMediaCache(new TestClientFactory(client), session, root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var inFlight = cache.GetLocalVideoAsync(TrustedMediaOrigin.SolarApiOrigin + "/first.mp4", null, null, timeout.Token);
            await handler.DownloadEntered.Task.WaitAsync(timeout.Token);
            var waiting = cache.GetLocalVideoAsync(TrustedMediaOrigin.SolarApiOrigin + "/waiting.mp4", null, null, timeout.Token);

            await SwitchAsync(secondAccount, "second");
            if (returnToOriginalAccount) await SwitchAsync(firstAccount, "first-new-session");
            handler.Resume.SetResult();

            Assert.Null(await inFlight);
            Assert.Null(await waiting);
            Assert.Empty(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
            Assert.Equal("first", Assert.Single(handler.Requests).Token);

            var current = await cache.GetLocalVideoAsync(TrustedMediaOrigin.SolarApiOrigin + "/waiting.mp4", null, null, timeout.Token);
            Assert.NotNull(current);
            Assert.Equal(Path.Combine(root, "videos", activeAccount.ToString("N")), Path.GetDirectoryName(current));
            Assert.Equal(tokens.AccessToken, handler.Requests.Last().Token);
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(current, timeout.Token));
        }
        finally
        {
            handler.Resume.TrySetResult();
            Directory.Delete(root, recursive: true);
        }

        async Task SwitchAsync(Guid account, string token)
        {
            await gate.Mutex.WaitAsync(timeout.Token);
            try
            {
                gate.BeginTransition();
                activeAccount = account;
                tokens.AccessToken = token;
            }
            finally
            {
                gate.EndTransition();
                gate.Mutex.Release();
            }
        }
    }

    private sealed class TestClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class TestTokens : ITokenStorage
    {
        public string? AccessToken { get; set; }
        public Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(AccessToken);
        public Task<string?> GetRefreshTokenAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DateTimeOffset?> GetAccessTokenExpiresAtAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveTokensAsync(string accessToken, string? refreshToken, DateTimeOffset? accessExpiresAt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ClearAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> HasAccessTokenAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<(string Path, string? Token)> Requests { get; } = new();
        public TaskCompletionSource DownloadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue((path, request.Headers.Authorization?.Parameter));
            if (path == "/first.mp4")
            {
                DownloadEntered.SetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        }
    }
}
