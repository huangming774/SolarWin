using System.Net;
using System.Net.Http.Json;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class AuthRefreshRegressionTests
{
    [Fact]
    public async Task NonIdempotentPostIsNotRetriedAfterServerFailure()
    {
        var calls = 0;
        using var handler = new Handler(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });
        var api = new SolarApiClient(new Factory(handler), new Tokens(), new Device(), new AuthSessionGate());
        await Assert.ThrowsAsync<SolarApiException>(() => api.PostAsync("/test"));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ExternalDownloadDoesNotReceiveBearerToken()
    {
        using var handler = new Handler(request =>
        {
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("file") });
        });
        var api = new SolarApiClient(new Factory(handler), new Tokens(), new Device(), new AuthSessionGate());
        using var destination = new MemoryStream();
        await api.DownloadToStreamAsync("https://untrusted.example/file", destination, null);
        Assert.Equal(4, destination.Length);
    }

    [Fact]
    public async Task ExcessiveRetryAfterReturnsImmediately()
    {
        var calls = 0;
        using var handler = new Handler(_ =>
        {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromDays(1));
            return Task.FromResult(response);
        });
        var api = new SolarApiClient(new Factory(handler), new Tokens(), new Device(), new AuthSessionGate());
        await Assert.ThrowsAsync<SolarApiException>(() => api.GetAsync<string>("/test").WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, calls);
    }
    [Fact]
    public async Task Concurrent401AndExplicitRefreshShareOneExchange()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothUnauthorized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRequests = 0;
        var refreshes = 0;
        using var handler = new Handler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/refresh"))
            {
                Interlocked.Increment(ref refreshes);
                entered.TrySetResult();
                await release.Task;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { token = "new", refresh_token = "rotated", expires_in = 3600 }) };
            }
            if (request.Headers.Authorization?.Parameter == "new")
                return new(HttpStatusCode.OK) { Content = new StringContent("ok") };
            if (Interlocked.Increment(ref oldRequests) == 2) bothUnauthorized.SetResult();
            await bothUnauthorized.Task;
            return new(HttpStatusCode.Unauthorized);
        });
        var storage = new Tokens();
        var api = new SolarApiClient(new Factory(handler), storage, new Device(), new AuthSessionGate());
        var first = api.GetAsync<string>("/test");
        var second = api.GetAsync<string>("/test");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var explicitRefresh = api.RefreshAccessTokenAsync();
        release.SetResult();
        Assert.Equal("ok", await first);
        Assert.Equal("ok", await second);
        Assert.Equal("new", (await explicitRefresh).Token);
        Assert.Equal(1, refreshes);
        Assert.Equal(1, storage.Saves);
    }

    [Fact]
    public async Task AutomaticRefreshPreservesServerFailureStatus()
    {
        using var handler = new Handler(request => Task.FromResult(new HttpResponseMessage(
            request.RequestUri!.AbsolutePath.EndsWith("/refresh")
                ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Unauthorized)));
        var storage = new Tokens();
        var api = new SolarApiClient(new Factory(handler), storage, new Device(), new AuthSessionGate());
        var error = await Assert.ThrowsAsync<SolarApiException>(() => api.GetAsync<string>("/test"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal(0, storage.Clears);
    }

    [Fact]
    public async Task OldAccountResponseCannotRetryWithNewCredentials()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        using var handler = new Handler(async _ =>
        {
            Interlocked.Increment(ref sends);
            entered.SetResult();
            await release.Task;
            return new(HttpStatusCode.Unauthorized);
        });
        var session = new AuthSessionGate();
        var api = new SolarApiClient(new Factory(handler), new Tokens(), new Device(), session);
        var request = api.GetAsync<string>("/test");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.Advance();
        await api.SetBearerTokenAsync("other-account");
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task ChatSummarySharesAnInFlightFetchAndKeepsResultsIndependent()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var handler = new Handler(async _ =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task;
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"room\":{\"unread_count\":7}}") };
        });
        var api = new SolarApiClient(new Factory(handler), new Tokens(), new Device(), new AuthSessionGate());
        using var cancellation = new CancellationTokenSource();
        var canceledCaller = api.GetChatSummaryAsync(cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var first = api.GetChatSummaryAsync();
        var second = api.GetChatSummaryAsync();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledCaller);
        release.TrySetResult();

        (await first)["room"].UnreadCount = 0;
        Assert.Equal(7, (await second)["room"].UnreadCount);
        Assert.Equal(1, calls);
        await api.GetChatSummaryAsync();
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ChatRoomsDoesNotJoinARequestFromAnEarlierSession()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        using var handler = new Handler(async (request, cancellationToken) =>
        {
            Interlocked.Increment(ref sends);
            var old = request.Headers.Authorization?.Parameter == "old";
            if (old)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(old ? "[{\"name\":\"old room\"}]" : "[{\"name\":\"new room\"}]"),
            };
        });
        var session = new AuthSessionGate();
        var api = new SolarApiClient(new Factory(handler), new Tokens(), new Device(), session);
        var first = api.GetChatRoomsAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.BeginTransition();
        await api.SetBearerTokenAsync("new");
        session.EndTransition();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
            var current = await api.GetChatRoomsAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("new room", Assert.Single(current).Name);
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.Equal(2, sends);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task RefreshFailureDoesNotOverwriteOrClearCredentials(HttpStatusCode status)
    {
        using var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(status)));
        var storage = new Tokens();
        var api = new SolarApiClient(new Factory(handler), storage, new Device(), new AuthSessionGate());
        await Assert.ThrowsAsync<SolarApiException>(() => api.RefreshAccessTokenAsync());
        Assert.Equal("old", storage.Access);
        Assert.Equal(0, storage.Saves);
        Assert.Equal(0, storage.Clears);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : this((request, _) => send(request)) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new Uri("https://api.solian.app/") };
    }
    private sealed class Device : IMlsDeviceIdProvider
    {
        public ValueTask<string> GetDeviceIdAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult("test");
    }
    internal sealed class Tokens : ITokenStorage
    {
        public string? Access = "old";
        public string? Refresh = "refresh";
        public int Saves, Clears;
        public Task SaveTokensAsync(string accessToken, string? refreshToken, DateTimeOffset? expires, CancellationToken cancellationToken = default)
        { Access = accessToken; Refresh = refreshToken; Saves++; return Task.CompletedTask; }
        public Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(Access);
        public Task<string?> GetRefreshTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(Refresh);
        public Task<DateTimeOffset?> GetAccessTokenExpiresAtAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);
        public Task ClearAsync(CancellationToken cancellationToken = default) { Clears++; Access = Refresh = null; return Task.CompletedTask; }
        public Task<bool> HasAccessTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(Access is not null);
    }
}
