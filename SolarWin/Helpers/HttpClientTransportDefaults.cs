using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Quic;

namespace SolarWin.Helpers;

/// <summary>
/// Shared HTTP/3 transport configuration and request-version helpers.
/// Enables HTTP/3 (QUIC) with automatic fallback to HTTP/2 / HTTP/1.1 across
/// HTTP proxies, older Windows 10 builds without MSQuic/TLS 1.3, and UDP-restricted networks.
/// </summary>
public static class HttpClientTransportDefaults
{
    public static Version PreferredRequestVersion => HttpVersion.Version30;

    public const HttpVersionPolicy PreferredVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;

    /// <summary>
    /// Handler rotation interval. Longer than <see cref="SocketsHttpHandler.PooledConnectionLifetime"/>
    /// (which handles DNS refresh every 2 minutes) so the handler's Alt-Svc HTTP/3 cache stays warm.
    /// </summary>
    public static readonly TimeSpan HandlerLifetime = TimeSpan.FromMinutes(10);

    public static SocketsHttpHandler CreateSocketsHandler(bool allowAutoRedirect = true) => new()
    {
        AllowAutoRedirect = allowAutoRedirect,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        EnableMultipleHttp2Connections = true,
        EnableMultipleHttp3Connections = true,
        KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
        KeepAlivePingDelay = TimeSpan.FromSeconds(30),
        KeepAlivePingTimeout = TimeSpan.FromSeconds(15),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
    };

    public static void ConfigureClientVersion(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        client.DefaultRequestVersion = PreferredRequestVersion;
        client.DefaultVersionPolicy = PreferredVersionPolicy;
    }

    /// <summary>
    /// Creates an <see cref="HttpRequestMessage"/> that inherits <see cref="HttpClient.DefaultRequestVersion"/>
    /// and <see cref="HttpClient.DefaultVersionPolicy"/> (which .NET does not apply automatically for SendAsync).
    /// </summary>
    public static HttpRequestMessage CreateRequest(HttpClient client, HttpMethod method, string requestUri)
    {
        ArgumentNullException.ThrowIfNull(client);
        var request = new HttpRequestMessage(method, requestUri);
        return ApplyClientVersion(request, client);
    }

    /// <inheritdoc cref="CreateRequest(HttpClient, HttpMethod, string)"/>
    public static HttpRequestMessage CreateRequest(HttpClient client, HttpMethod method, Uri requestUri)
    {
        ArgumentNullException.ThrowIfNull(client);
        var request = new HttpRequestMessage(method, requestUri);
        return ApplyClientVersion(request, client);
    }

    public static HttpRequestMessage ApplyClientVersion(HttpRequestMessage request, HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(client);
        request.Version = client.DefaultRequestVersion;
        request.VersionPolicy = client.DefaultVersionPolicy;
        return request;
    }
}

/// <summary>
/// Process-wide HTTP/3 capability and per-authority fallback state shared across all named HttpClients.
/// </summary>
public sealed class Http3ProtocolPolicy : IDisposable
{
    public static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultFailureDemotionDuration = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DefaultTransportDowngradeCooldown = TimeSpan.FromMinutes(2);

    private readonly TimeProvider _timeProvider;
    private readonly Func<bool> _isHttp3Supported;
    private readonly ConcurrentDictionary<string, AuthorityState> _authorities = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _subscribedToNetworkChanges;
    private long _generation;
    private int _disposed;

    public Http3ProtocolPolicy()
        : this(
            isHttp3Supported: null,
            timeProvider: null,
            probeTimeout: null,
            failureDemotionDuration: null,
            transportDowngradeCooldown: null,
            subscribeToNetworkChanges: true)
    {
    }

    internal Http3ProtocolPolicy(
        Func<bool>? isHttp3Supported,
        TimeProvider? timeProvider = null,
        TimeSpan? probeTimeout = null,
        TimeSpan? failureDemotionDuration = null,
        TimeSpan? transportDowngradeCooldown = null,
        bool subscribeToNetworkChanges = false)
    {
        _isHttp3Supported = isHttp3Supported ?? DetectSystemHttp3Support;
        _timeProvider = timeProvider ?? TimeProvider.System;
        ProbeTimeout = probeTimeout ?? DefaultProbeTimeout;
        FailureDemotionDuration = failureDemotionDuration ?? DefaultFailureDemotionDuration;
        TransportDowngradeCooldown = transportDowngradeCooldown ?? DefaultTransportDowngradeCooldown;

        if (subscribeToNetworkChanges)
        {
            try
            {
                NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
                _subscribedToNetworkChanges = true;
            }
            catch
            {
                _subscribedToNetworkChanges = false;
            }
        }
    }

    public TimeSpan ProbeTimeout { get; }
    public TimeSpan FailureDemotionDuration { get; }
    public TimeSpan TransportDowngradeCooldown { get; }

    public bool IsHttp3Supported => _isHttp3Supported();

    internal long CurrentGeneration => Volatile.Read(ref _generation);

    public static bool DetectSystemHttp3Support()
    {
        if (AppContext.TryGetSwitch("System.Net.SocketsHttpHandler.Http3Support", out var enabled) && !enabled)
        {
            return false;
        }

        try
        {
            return QuicConnection.IsSupported;
        }
        catch
        {
            return false;
        }
    }

    public bool IsDemoted(string authority)
    {
        return _authorities.TryGetValue(authority, out var state) && IsDemoted(state);
    }

    public bool IsVerified(string authority)
    {
        return _authorities.TryGetValue(authority, out var state)
            && Volatile.Read(ref state.Verified) == 1
            && !IsDemoted(state);
    }

    internal bool TryBeginProbe(string authority, out ProbeLease lease)
    {
        var generation = Volatile.Read(ref _generation);
        if (!IsHttp3Supported)
        {
            lease = default;
            return false;
        }

        var state = _authorities.GetOrAdd(authority, static _ => new AuthorityState());
        if (Volatile.Read(ref state.Verified) == 1 || IsDemoted(state))
        {
            lease = default;
            return false;
        }

        if (Interlocked.CompareExchange(ref state.Probing, 1, 0) != 0)
        {
            lease = default;
            return false;
        }

        // Re-check after acquiring the single-flight slot to avoid racing with Verify/Demote/Reset.
        if (generation != Volatile.Read(ref _generation)
            || Volatile.Read(ref state.Verified) == 1
            || IsDemoted(state))
        {
            Volatile.Write(ref state.Probing, 0);
            lease = default;
            return false;
        }

        lease = new ProbeLease(state, generation);
        return true;
    }

    internal void EndProbe(ProbeLease lease)
    {
        if (lease.State is not null)
        {
            Volatile.Write(ref lease.State.Probing, 0);
        }
    }

    internal void MarkVerified(string authority, long generation)
    {
        if (generation != Volatile.Read(ref _generation))
        {
            return;
        }

        var state = _authorities.GetOrAdd(authority, static _ => new AuthorityState());
        Volatile.Write(ref state.DemotedUntilUtcTicks, 0);
        Volatile.Write(ref state.Verified, 1);
    }

    internal void MarkDemoted(string authority, long generation, TimeSpan duration)
    {
        if (generation != Volatile.Read(ref _generation))
        {
            return;
        }

        var state = _authorities.GetOrAdd(authority, static _ => new AuthorityState());
        Volatile.Write(ref state.Verified, 0);
        var until = _timeProvider.GetUtcNow().Add(duration).UtcTicks;
        Volatile.Write(ref state.DemotedUntilUtcTicks, until);
    }

    /// <summary>
    /// Clears cached HTTP/3 verification and demotion state (for example after a network change).
    /// </summary>
    public void ResetAll()
    {
        Interlocked.Increment(ref _generation);
        _authorities.Clear();
    }

    private bool IsDemoted(AuthorityState state)
    {
        var until = Volatile.Read(ref state.DemotedUntilUtcTicks);
        return until > 0 && _timeProvider.GetUtcNow().UtcTicks < until;
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        ResetAll();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _subscribedToNetworkChanges)
        {
            try
            {
                NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            }
            catch
            {
            }
        }
    }

    internal sealed class AuthorityState
    {
        public int Probing;
        public int Verified;
        public long DemotedUntilUtcTicks;
    }

    internal readonly struct ProbeLease(AuthorityState state, long generation)
    {
        public AuthorityState? State { get; } = state;
        public long Generation { get; } = generation;
    }
}

/// <summary>
/// DelegatingHandler paired with each <see cref="SocketsHttpHandler"/> instance to:
/// 1. Ensure manual <see cref="HttpRequestMessage"/> instances inherit HTTP/3 (or HTTP/2 fallback) policy;
/// 2. Gate unverified HTTP/3 upgrades behind a single-flight safe-method probe with a short timeout;
/// 3. Automatically fall back to HTTP/2 and demote the authority when UDP/QUIC is blocked or proxied,
///    without falsely retrying pure TCP/TLS errors.
/// </summary>
public sealed class Http3NegotiationHandler(Http3ProtocolPolicy policy) : DelegatingHandler
{
    // RFC 9114 Section 8.1: HTTP/3 error codes live in 0x0100.. (whereas HTTP/2 error codes are 0x00..0x0d).
    private const long MinHttp3ProtocolErrorCode = 0x0100;

    // Require two consecutive non-upgraded probes before entering proxy cooldown so an idle pool scavenge
    // (which clears SocketsHttpHandler's internal Alt-Svc cache) can re-warm on Probe #1 and upgrade on Probe #2.
    private const int ConsecutiveNonUpgradedProbesBeforeCooldown = 2;

    private readonly Http3ProtocolPolicy _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    private readonly ConcurrentDictionary<string, HandlerAuthorityTracker> _handlerAuthorities = new(StringComparer.OrdinalIgnoreCase);
    private long _observedGeneration;

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (IsManagedVersionRequest(request))
        {
            var authority = TryGetHttpsAuthority(request.RequestUri);
            var allowH3 = _policy.IsHttp3Supported
                && authority is not null
                && !_policy.IsDemoted(authority)
                && (_policy.IsVerified(authority) || IsSafeMethodWithoutBody(request));
            request.Version = allowH3 ? HttpVersion.Version30 : HttpVersion.Version20;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }

        return base.Send(request, cancellationToken);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!IsManagedVersionRequest(request))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var authority = TryGetHttpsAuthority(request.RequestUri);
        if (!_policy.IsHttp3Supported || authority is null)
        {
            SetHttp2Fallback(request);
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var generation = SynchronizeGeneration();
        if (_policy.IsDemoted(authority))
        {
            SetHttp2Fallback(request);
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        // Case 1: Authority already proved HTTP/3 works on this network.
        if (_policy.IsVerified(authority))
        {
            SetHttp3Preferred(request);
            try
            {
                var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                ObserveResponse(response, request.RequestUri, generation);
                return response;
            }
            catch (Exception ex) when (IsConfirmedQuicOrHttp3Failure(ex, cancellationToken))
            {
                var failedAuthority = TryGetHttpsAuthority(request.RequestUri) ?? authority;
                _policy.MarkDemoted(failedAuthority, generation, _policy.FailureDemotionDuration);
                if (!IsSafeMethodWithoutBody(request))
                {
                    throw;
                }

                SetHttp2Fallback(request);
                var fallbackResponse = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                ObserveResponse(fallbackResponse, request.RequestUri, generation);
                return fallbackResponse;
            }
        }

        // Case 2: Unverified authority — never risk non-idempotent mutations or requests with bodies on an unverified QUIC handshake.
        if (!IsSafeMethodWithoutBody(request))
        {
            SetHttp2Fallback(request);
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            ObserveResponse(response, request.RequestUri, generation);
            return response;
        }

        // Case 3: This handler already observed Alt-Svc: h3 for the authority; run a single-flight HTTP/3 probe.
        if (_handlerAuthorities.TryGetValue(authority, out var tracker) && Volatile.Read(ref tracker.AltSvcSeen) == 1)
        {
            if (!_policy.TryBeginProbe(authority, out var probeLease))
            {
                // Another request is already probing (or state just transitioned to Verified/Demoted).
                if (_policy.IsVerified(authority))
                {
                    SetHttp3Preferred(request);
                }
                else
                {
                    SetHttp2Fallback(request);
                }

                var concurrentResponse = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                ObserveResponse(concurrentResponse, request.RequestUri, generation);
                return concurrentResponse;
            }

            SetHttp3Preferred(request);
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(_policy.ProbeTimeout);
            var probeReleased = false;
            try
            {
                var response = await base.SendAsync(request, probeCts.Token).ConfigureAwait(false);
                var finalAuthority = TryGetHttpsAuthority(response.RequestMessage?.RequestUri ?? request.RequestUri);
                ObserveResponse(response, request.RequestUri, probeLease.Generation);

                if (string.Equals(finalAuthority, authority, StringComparison.OrdinalIgnoreCase)
                    && response.Version.Major < 3)
                {
                    // Transport stayed on HTTP/2 or HTTP/1.1 despite seeing Alt-Svc (e.g., HTTP proxy active,
                    // or SocketsHttpHandler's idle pool was scavenged and just re-cached Alt-Svc on this request).
                    var nonUpgraded = Interlocked.Increment(ref tracker.ConsecutiveNonUpgradedProbes);
                    if (nonUpgraded >= ConsecutiveNonUpgradedProbesBeforeCooldown)
                    {
                        Volatile.Write(ref tracker.ConsecutiveNonUpgradedProbes, 0);
                        _policy.MarkDemoted(authority, probeLease.Generation, _policy.TransportDowngradeCooldown);
                    }
                }

                return response;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && IsProbeFailureEligibleForFallback(ex, probeCts.IsCancellationRequested))
            {
                var failedAuthority = TryGetHttpsAuthority(request.RequestUri) ?? authority;
                _policy.MarkDemoted(failedAuthority, probeLease.Generation, _policy.FailureDemotionDuration);
                _policy.EndProbe(probeLease);
                probeReleased = true;

                SetHttp2Fallback(request);
                var fallbackResponse = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                ObserveResponse(fallbackResponse, request.RequestUri, generation);
                return fallbackResponse;
            }
            finally
            {
                if (!probeReleased)
                {
                    _policy.EndProbe(probeLease);
                }
            }
        }

        // Case 4: Initial safe request before this handler has seen Alt-Svc: h3.
        // SocketsHttpHandler connects via TCP/HTTP/2 and caches Alt-Svc if the server advertises h3.
        // Only fall back if an actual QUIC/HTTP3 exception occurred (for example, a narrow concurrent race
        // populated SocketsHttpHandler's Alt-Svc cache first) — never double-retry pure TCP/TLS errors.
        SetHttp3Preferred(request);
        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            ObserveResponse(response, request.RequestUri, generation);
            return response;
        }
        catch (Exception ex) when (IsConfirmedQuicOrHttp3Failure(ex, cancellationToken))
        {
            var failedAuthority = TryGetHttpsAuthority(request.RequestUri) ?? authority;
            _policy.MarkDemoted(failedAuthority, generation, _policy.FailureDemotionDuration);
            SetHttp2Fallback(request);
            var fallbackResponse = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            ObserveResponse(fallbackResponse, request.RequestUri, generation);
            return fallbackResponse;
        }
    }

    private long SynchronizeGeneration()
    {
        var current = _policy.CurrentGeneration;
        var observed = Volatile.Read(ref _observedGeneration);
        if (observed != current && Interlocked.CompareExchange(ref _observedGeneration, current, observed) == observed)
        {
            foreach (var entry in _handlerAuthorities.Values)
            {
                Volatile.Write(ref entry.ConsecutiveNonUpgradedProbes, 0);
            }
        }

        return current;
    }

    private void ObserveResponse(HttpResponseMessage response, Uri? fallbackUri, long generation)
    {
        var finalAuthority = TryGetHttpsAuthority(response.RequestMessage?.RequestUri ?? fallbackUri);
        if (finalAuthority is null)
        {
            return;
        }

        var tracker = _handlerAuthorities.GetOrAdd(finalAuthority, static _ => new HandlerAuthorityTracker());
        if (response.Version.Major >= 3)
        {
            Volatile.Write(ref tracker.AltSvcSeen, 1);
            Volatile.Write(ref tracker.ConsecutiveNonUpgradedProbes, 0);
            _policy.MarkVerified(finalAuthority, generation);
            return;
        }

        var altSvc = ClassifyAltSvc(response);
        if (altSvc == AltSvcKind.Http3)
        {
            Volatile.Write(ref tracker.AltSvcSeen, 1);
        }
        else if (altSvc == AltSvcKind.Clear)
        {
            Volatile.Write(ref tracker.AltSvcSeen, 0);
            Volatile.Write(ref tracker.ConsecutiveNonUpgradedProbes, 0);
        }
    }

    internal static bool IsManagedVersionRequest(HttpRequestMessage request)
    {
        if (request.VersionPolicy != HttpVersionPolicy.RequestVersionOrLower)
        {
            return false;
        }

        // Manage default HttpRequestMessage (1.1) and HttpClient HTTP/3 default (3.0);
        // preserve explicit caller pinning to 1.0 or 2.0.
        return request.Version == HttpVersion.Version11 || request.Version == HttpVersion.Version30;
    }

    internal static bool IsSafeMethodWithoutBody(HttpRequestMessage request)
    {
        return request.Content is null
            && (request.Method == HttpMethod.Get
                || request.Method == HttpMethod.Head
                || request.Method == HttpMethod.Options);
    }

    internal static string? TryGetHttpsAuthority(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return $"{uri.Scheme.ToLowerInvariant()}://{uri.IdnHost.ToLowerInvariant()}:{uri.Port}";
    }

    internal static AltSvcKind ClassifyAltSvc(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Alt-Svc", out var values))
        {
            return AltSvcKind.None;
        }

        var sawClear = false;
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            foreach (var segment in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (segment.Equals("clear", StringComparison.OrdinalIgnoreCase))
                {
                    sawClear = true;
                }
                else if (segment.StartsWith("h3=", StringComparison.OrdinalIgnoreCase))
                {
                    return AltSvcKind.Http3;
                }
            }
        }

        return sawClear ? AltSvcKind.Clear : AltSvcKind.None;
    }

    internal static bool IsProbeFailureEligibleForFallback(Exception ex, bool probeTimedOut)
    {
        if (probeTimedOut && ex is OperationCanceledException)
        {
            return true;
        }

        if (IsConfirmedQuicOrHttp3Failure(ex, CancellationToken.None))
        {
            return true;
        }

        // During Case 3 we already succeeded over TCP/HTTP2 and are explicitly probing Alt-Svc: h3.
        if (ex is HttpRequestException hre)
        {
            return hre.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError;
        }

        return ex is TaskCanceledException { InnerException: TimeoutException };
    }

    /// <summary>
    /// Returns true only when <paramref name="ex"/> is positively attributable to QUIC or HTTP/3
    /// (preventing pure TCP connection timeouts or TLS certificate errors from being retried twice).
    /// </summary>
    internal static bool IsConfirmedQuicOrHttp3Failure(Exception ex, CancellationToken callerToken)
    {
        if (callerToken.IsCancellationRequested)
        {
            return false;
        }

        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is QuicException)
            {
                return true;
            }

            if (current is HttpProtocolException hpe && hpe.ErrorCode >= MinHttp3ProtocolErrorCode)
            {
                return true;
            }

            var trace = current.StackTrace;
            if (!string.IsNullOrEmpty(trace)
                && (trace.Contains("System.Net.Quic.", StringComparison.Ordinal)
                    || trace.Contains("ConnectQuicAsync", StringComparison.Ordinal)
                    || trace.Contains("TrySendUsingHttp3Async", StringComparison.Ordinal)
                    || trace.Contains("InjectNewHttp3ConnectionAsync", StringComparison.Ordinal)
                    || trace.Contains("System.Net.Http.Http3", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static void SetHttp3Preferred(HttpRequestMessage request)
    {
        request.Version = HttpVersion.Version30;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
    }

    private static void SetHttp2Fallback(HttpRequestMessage request)
    {
        request.Version = HttpVersion.Version20;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
    }

    private sealed class HandlerAuthorityTracker
    {
        public int AltSvcSeen;
        public int ConsecutiveNonUpgradedProbes;
    }

    internal enum AltSvcKind
    {
        None = 0,
        Http3 = 1,
        Clear = 2,
    }
}
