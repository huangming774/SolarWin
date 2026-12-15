using System.Collections.Concurrent;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using SolarWin.Helpers;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class Http3TransportTests
{
    [Fact]
    public void SocketsHandlerAndClientDefaultsEnableHttp3WithSafeDowngradePolicy()
    {
        using var handler = HttpClientTransportDefaults.CreateSocketsHandler(allowAutoRedirect: false);
        Assert.False(handler.AllowAutoRedirect);
        Assert.True(handler.EnableMultipleHttp2Connections);
        Assert.True(handler.EnableMultipleHttp3Connections);
        Assert.Equal(HttpKeepAlivePingPolicy.WithActiveRequests, handler.KeepAlivePingPolicy);
        Assert.Equal(TimeSpan.FromSeconds(30), handler.KeepAlivePingDelay);
        Assert.Equal(TimeSpan.FromSeconds(15), handler.KeepAlivePingTimeout);
        Assert.Equal(TimeSpan.FromSeconds(8), handler.ConnectTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), handler.PooledConnectionLifetime);
        Assert.Equal(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            handler.AutomaticDecompression);

        using var client = new HttpClient();
        HttpClientTransportDefaults.ConfigureClientVersion(client);
        Assert.Equal(HttpVersion.Version30, client.DefaultRequestVersion);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, client.DefaultVersionPolicy);

        using var req = HttpClientTransportDefaults.CreateRequest(client, HttpMethod.Get, "https://api.solian.app/test");
        Assert.Equal(HttpVersion.Version30, req.Version);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, req.VersionPolicy);
    }

    [Fact]
    public async Task SolarApiClientPropagatesClientDefaultRequestVersionToManualRequests()
    {
        var seen = new ConcurrentQueue<(Version Version, HttpVersionPolicy Policy, string Path)>();
        using var handler = new RecordingHandler(req =>
        {
            seen.Enqueue((req.Version, req.VersionPolicy, req.RequestUri!.AbsolutePath));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("ok"),
                RequestMessage = req,
            });
        });

        var factory = new ConfiguredFactory(handler, HttpVersion.Version30, HttpVersionPolicy.RequestVersionOrLower);
        var api = new SolarApiClient(factory, new AuthRefreshRegressionTests.Tokens(), new StubDevice(), new AuthSessionGate());

        Assert.Equal("ok", await api.GetAsync<string>("/stargate/test"));
        using var destination = new MemoryStream();
        await api.DownloadToStreamAsync("https://api.solian.app/drive/files/1", destination, null);

        var items = seen.ToArray();
        Assert.Equal(2, items.Length);
        Assert.All(items, item =>
        {
            Assert.Equal(HttpVersion.Version30, item.Version);
            Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, item.Policy);
        });
    }

    [Fact]
    public async Task UnsupportedOsImmediatelyFallsBackToHttp2WithoutProbingHttp3()
    {
        using var policy = new Http3ProtocolPolicy(isHttp3Supported: () => false);
        var seenVersions = new List<(Version Version, HttpVersionPolicy Policy)>();
        using var transport = new RecordingHandler(req =>
        {
            seenVersions.Add((req.Version, req.VersionPolicy));
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Version = HttpVersion.Version20,
                RequestMessage = req,
            };
            resp.Headers.TryAddWithoutValidation("Alt-Svc", "h3=\":443\"; ma=2592000");
            return Task.FromResult(resp);
        });
        using var negotiation = new Http3NegotiationHandler(policy) { InnerHandler = transport };
        using var client = new HttpClient(negotiation) { BaseAddress = new Uri("https://api.solian.app/") };
        HttpClientTransportDefaults.ConfigureClientVersion(client);

        // Both default 1.1 manual requests and 3.0 client requests downgrade to HTTP/2.0 on older Windows 10.
        using (var manual = new HttpRequestMessage(HttpMethod.Get, "/one"))
        using (var resp1 = await client.SendAsync(manual))
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);

        using (var resp2 = await client.GetAsync("/two"))
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);

        Assert.Equal(2, seenVersions.Count);
        Assert.All(seenVersions, v =>
        {
            Assert.Equal(HttpVersion.Version20, v.Version);
            Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, v.Policy);
        });
    }

    [Fact]
    public async Task UpgradesDefaultManualRequestAndUnlocksMutationsOnlyAfterHttp3Verified()
    {
        using var policy = new Http3ProtocolPolicy(isHttp3Supported: () => true);
        var seen = new List<(HttpMethod Method, Version Version)>();
        var call = 0;

        using var transport = new RecordingHandler(req =>
        {
            seen.Add((req.Method, req.Version));
            call++;
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req };
            if (call == 1)
            {
                resp.Version = HttpVersion.Version20;
                resp.Headers.TryAddWithoutValidation("Alt-Svc", "h3=\":443\"; ma=2592000");
            }
            else if (req.Version == HttpVersion.Version30)
            {
                resp.Version = HttpVersion.Version30;
            }
            else
            {
                resp.Version = HttpVersion.Version20;
            }

            return Task.FromResult(resp);
        });

        using var negotiation = new Http3NegotiationHandler(policy) { InnerHandler = transport };
        using var client = new HttpClient(negotiation) { BaseAddress = new Uri("https://api.solian.app/") };

        // 1. Manual HttpRequestMessage (default 1.1) is upgraded to 3.0 to discover Alt-Svc via HTTP/2.
        using (var req1 = new HttpRequestMessage(HttpMethod.Get, "/warmup"))
        using (var resp1 = await client.SendAsync(req1))
            Assert.Equal(HttpVersion.Version20, resp1.Version);

        // 2. Mutation before H3 is verified stays safely on HTTP/2.0.
        using (var postBefore = new HttpRequestMessage(HttpMethod.Post, "/write"))
        using (var resp2 = await client.SendAsync(postBefore))
            Assert.Equal(HttpVersion.Version20, resp2.Version);

        // 3. Next safe GET probes HTTP/3 and verifies the authority.
        using (var probe = new HttpRequestMessage(HttpMethod.Get, "/probe"))
        using (var resp3 = await client.SendAsync(probe))
            Assert.Equal(HttpVersion.Version30, resp3.Version);

        Assert.True(policy.IsVerified("https://api.solian.app:443"));

        // 4. Subsequent POST now uses verified HTTP/3.
        using (var postAfter = new HttpRequestMessage(HttpMethod.Post, "/write-after"))
        using (var resp4 = await client.SendAsync(postAfter))
            Assert.Equal(HttpVersion.Version30, resp4.Version);

        Assert.Equal(
            new[]
            {
                (HttpMethod.Get, HttpVersion.Version30),
                (HttpMethod.Post, HttpVersion.Version20),
                (HttpMethod.Get, HttpVersion.Version30),
                (HttpMethod.Post, HttpVersion.Version30),
            },
            seen);
    }

    [Fact]
    public async Task UdpBlockedConnectionErrorFallsBackToHttp2AndDemotesUntilCooldownExpires()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        using var policy = new Http3ProtocolPolicy(
            isHttp3Supported: () => true,
            timeProvider: clock,
            failureDemotionDuration: TimeSpan.FromMinutes(10));

        var attempts = new List<(Version Version, bool ShouldFailH3)>();
        var udpBlocked = true;
        var seenAltSvcRequest = false;

        using var transport = new RecordingHandler(req =>
        {
            var shouldFail = udpBlocked && seenAltSvcRequest && req.Version == HttpVersion.Version30;
            attempts.Add((req.Version, shouldFail));
            if (shouldFail)
            {
                throw new HttpRequestException(
                    HttpRequestError.ConnectionError,
                    "UDP unreachable",
                    new SocketException((int)SocketError.HostUnreachable));
            }

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Version = req.Version == HttpVersion.Version30 && seenAltSvcRequest ? HttpVersion.Version30 : HttpVersion.Version20,
                RequestMessage = req,
            };
            resp.Headers.TryAddWithoutValidation("Alt-Svc", "h3=\":443\"; ma=2592000");
            seenAltSvcRequest = true;
            return Task.FromResult(resp);
        });

        using var negotiation = new Http3NegotiationHandler(policy) { InnerHandler = transport };
        using var client = new HttpClient(negotiation) { BaseAddress = new Uri("https://api.solian.app/") };

        // Req 1: learns Alt-Svc over HTTP/2.
        using (var r1 = await client.GetAsync("/1"))
            Assert.Equal(HttpVersion.Version20, r1.Version);

        // Req 2: H3 probe hits UDP unreachable -> transparently retries on HTTP/2 and succeeds.
        using (var r2 = await client.GetAsync("/2"))
            Assert.Equal(HttpVersion.Version20, r2.Version);
        Assert.True(policy.IsDemoted("https://api.solian.app:443"));

        // Req 3: goes straight to HTTP/2 without attempting H3.
        using (var r3 = await client.GetAsync("/3"))
            Assert.Equal(HttpVersion.Version20, r3.Version);

        // Advance past cooldown and unblock UDP -> re-probes and upgrades to HTTP/3.
        clock.Advance(TimeSpan.FromMinutes(11));
        udpBlocked = false;
        using (var r4 = await client.GetAsync("/4"))
            Assert.Equal(HttpVersion.Version30, r4.Version);

        Assert.Equal(
            new[]
            {
                (HttpVersion.Version30, false), // req 1: initial TCP/H2 discovery
                (HttpVersion.Version30, true),  // req 2: H3 probe fails (UDP blocked)
                (HttpVersion.Version20, false), // req 2: transparent H2 fallback
                (HttpVersion.Version20, false), // req 3: demoted, direct H2
                (HttpVersion.Version30, false), // req 4: post-cooldown re-probe succeeds on H3
            },
            attempts);
    }

    [Fact]
    public async Task UdpBlackholeProbeTimeoutFallsBackToHttp2WithoutHanging()
    {
        using var policy = new Http3ProtocolPolicy(
            isHttp3Supported: () => true,
            probeTimeout: TimeSpan.FromMilliseconds(120),
            failureDemotionDuration: TimeSpan.FromMinutes(10));

        var sawAltSvc = false;
        var seenVersions = new List<Version>();
        using var transport = new RecordingHandler(async (req, ct) =>
        {
            seenVersions.Add(req.Version);
            if (sawAltSvc && req.Version == HttpVersion.Version30)
            {
                // Simulate silent UDP packet drop hanging until canceled by probe timeout.
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Version = HttpVersion.Version20,
                RequestMessage = req,
            };
            resp.Headers.TryAddWithoutValidation("Alt-Svc", "h3=\":443\"; ma=2592000");
            sawAltSvc = true;
            return resp;
        });

        using var negotiation = new Http3NegotiationHandler(policy) { InnerHandler = transport };
        using var client = new HttpClient(negotiation) { BaseAddress = new Uri("https://api.solian.app/") };

        using (var r1 = await client.GetAsync("/1"))
            Assert.Equal(HttpVersion.Version20, r1.Version);

        using (var r2 = await client.GetAsync("/2").WaitAsync(TimeSpan.FromSeconds(3)))
            Assert.Equal(HttpVersion.Version20, r2.Version);

        using (var r3 = await client.GetAsync("/3"))
            Assert.Equal(HttpVersion.Version20, r3.Version);

        Assert.True(policy.IsDemoted("https://api.solian.app:443"));
        Assert.Equal(new[] { HttpVersion.Version30, HttpVersion.Version30, HttpVersion.Version20, HttpVersion.Version20 }, seenVersions);
    }

    [Fact]
    public async Task HttpProxyKeepingHttp2DemotesProbingAfterTwoNonUpgradedProbesWithoutErrors()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        using var policy = new Http3ProtocolPolicy(
            isHttp3Supported: () => true,
            timeProvider: clock,
            transportDowngradeCooldown: TimeSpan.FromMinutes(2));

        var seenVersions = new List<Version>();
        using var transport = new RecordingHandler(req =>
        {
            seenVersions.Add(req.Version);
            // Proxy always serves HTTP/2 even when Alt-Svc: h3 is present.
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Version = HttpVersion.Version20,
                RequestMessage = req,
            };
            resp.Headers.TryAddWithoutValidation("Alt-Svc", "h3=\":443\"; ma=2592000");
            return Task.FromResult(resp);
        });

        using var negotiation = new Http3NegotiationHandler(policy) { InnerHandler = transport };
        using var client = new HttpClient(negotiation) { BaseAddress = new Uri("https://api.solian.app/") };

        using (await client.GetAsync("/1")) { } // initial discovery
        using (await client.GetAsync("/2")) { } // probe #1 returns HTTP/2 (allows scavenged pool to re-cache Alt-Svc)
        Assert.False(policy.IsDemoted("https://api.solian.app:443"));
        using (await client.GetAsync("/3")) { } // probe #2 still HTTP/2 -> confirms proxy/transport downgrade, enters cooldown
        Assert.True(policy.IsDemoted("https://api.solian.app:443"));
        using (await client.GetAsync("/4")) { } // direct HTTP/2 during cooldown

        Assert.Equal(
            new[] { HttpVersion.Version30, HttpVersion.Version30, HttpVersion.Version30, HttpVersion.Version20 },
            seenVersions);

        // After ResetAll (network change) or cooldown expiry, probing resumes.
        policy.ResetAll();
        Assert.False(policy.IsDemoted("https://api.solian.app:443"));
    }

    [Fact]
    public async Task IdlePoolScavengeReturningHttp2OnceStillUpgradesToHttp3OnNextRequest()
    {
        using var policy = new Http3ProtocolPolicy(isHttp3Supported: () => true);
        var call = 0;

        using var transport = new RecordingHandler(req =>
        {
            call++;
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req };
            if (call <= 2)
            {
                // Call 1: initial discovery. Call 2: simulates idle-scavenged pool re-learning Alt-Svc over HTTP/2.
                resp.Version = HttpVersion.Version20;
                resp.Headers.TryAddWithoutValidation("Alt-Svc", "h3=\":443\"; ma=2592000");
            }
            else
            {
                resp.Version = HttpVersion.Version30;
            }

            return Task.FromResult(resp);
        });

        using var negotiation = new Http3NegotiationHandler(policy) { InnerHandler = transport };
        using var client = new HttpClient(negotiation) { BaseAddress = new Uri("https://api.solian.app/") };

        using (await client.GetAsync("/1")) { }
        using (var r2 = await client.GetAsync("/2"))
            Assert.Equal(HttpVersion.Version20, r2.Version);
        Assert.False(policy.IsDemoted("https://api.solian.app:443"));

        using (var r3 = await client.GetAsync("/3"))
            Assert.Equal(HttpVersion.Version30, r3.Version);
        Assert.True(policy.IsVerified("https://api.solian.app:443"));
    }

    [Fact]
    public async Task ConcurrentRequestsDuringSingleFlightProbeUseHttp2WithoutStalling()
    {
        using var policy = new Http3ProtocolPolicy(
            isHttp3Supported: () => true,
            probeTimeout: TimeSpan.FromSeconds(5));

        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawAltSvc = false;
        var concurrentVersion = default(Version);

        using var transport = new RecordingHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/probe")
            {
                probeEntered.SetResult();
                await releaseProbe.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Version = HttpVersion.Version30,
                    RequestMessage = req,
                };
            }

            if (req.RequestUri.AbsolutePath == "/concurrent")
            {
                concurrentVersion = req.Version;
            }

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Version = HttpVersion.Version20,
                RequestMessage = req,
            };
            if (!sawAltSvc)
            {
                resp.Headers.TryAddWithoutValidation("Alt-Svc", "h3=\":443\"; ma=2592000");
                sawAltSvc = true;
            }

            return resp;
        });

        using var negotiation = new Http3NegotiationHandler(policy) { InnerHandler = transport };
        using var client = new HttpClient(negotiation) { BaseAddress = new Uri("https://api.solian.app/") };

        using (await client.GetAsync("/warmup")) { }

        var probeTask = client.GetAsync("/probe");
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Concurrent GET while probe is in flight immediately uses HTTP/2.
        using (var concurrentResp = await client.GetAsync("/concurrent").WaitAsync(TimeSpan.FromSeconds(2)))
            Assert.Equal(HttpVersion.Version20, concurrentResp.Version);
        Assert.Equal(HttpVersion.Version20, concurrentVersion);

        releaseProbe.SetResult();
        using (var probeResp = await probeTask.WaitAsync(TimeSpan.FromSeconds(2)))
            Assert.Equal(HttpVersion.Version30, probeResp.Version);
    }

    [Fact]
    public async Task MidSessionQuicFailureRetriesSafeGetButNeverReplaysMutation()
    {
        using var policy = new Http3ProtocolPolicy(isHttp3Supported: () => true);
        var postCalls = 0;
        var failH3 = false;

        using var transport = new RecordingHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                postCalls++;
            }

            if (failH3 && req.Version == HttpVersion.Version30)
            {
                throw new HttpRequestException(
                    HttpRequestError.Unknown,
                    "QUIC dropped",
                    new QuicException(QuicError.ConnectionTimeout, null, "Connection timed out waiting for peer."));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Version = req.Version == HttpVersion.Version30 ? HttpVersion.Version30 : HttpVersion.Version20,
                RequestMessage = req,
            });
        });

        using var negotiation = new Http3NegotiationHandler(policy) { InnerHandler = transport };
        using var client = new HttpClient(negotiation) { BaseAddress = new Uri("https://api.solian.app/") };

        // Verify H3 first.
        using (var warmup = await client.GetAsync("/verify"))
            Assert.Equal(HttpVersion.Version30, warmup.Version);
        Assert.True(policy.IsVerified("https://api.solian.app:443"));

        // Mid-session failure on POST must demote future requests without replaying the POST.
        failH3 = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync("/mutate", new StringContent("{}")));
        Assert.Equal(1, postCalls);
        Assert.True(policy.IsDemoted("https://api.solian.app:443"));

        // Re-verify, then check mid-session failure on safe GET transparently retries on HTTP/2.
        policy.ResetAll();
        failH3 = false;
        using (var reverify = await client.GetAsync("/verify-2"))
            Assert.Equal(HttpVersion.Version30, reverify.Version);

        failH3 = true;
        using (var safeGet = await client.GetAsync("/safe-read"))
            Assert.Equal(HttpVersion.Version20, safeGet.Version);
        Assert.True(policy.IsDemoted("https://api.solian.app:443"));
    }

    [Fact]
    public async Task ExplicitCallerVersionOverridesArePreserved()
    {
        using var policy = new Http3ProtocolPolicy(isHttp3Supported: () => true);
        var seen = new List<(Version Version, HttpVersionPolicy Policy)>();
        using var transport = new RecordingHandler(req =>
        {
            seen.Add((req.Version, req.VersionPolicy));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req });
        });

        using var negotiation = new Http3NegotiationHandler(policy) { InnerHandler = transport };
        using var client = new HttpClient(negotiation) { BaseAddress = new Uri("https://api.solian.app/") };

        using (var pinnedH2 = new HttpRequestMessage(HttpMethod.Get, "/h2")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        })
            using (await client.SendAsync(pinnedH2)) { }

        using (var exactH11 = new HttpRequestMessage(HttpMethod.Get, "/h11")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        })
            using (await client.SendAsync(exactH11)) { }

        Assert.Equal(
            new[]
            {
                (HttpVersion.Version20, HttpVersionPolicy.RequestVersionOrLower),
                (HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact),
            },
            seen);
    }

    [Fact]
    public async Task RedirectToDifferentAuthorityDuringProbeDoesNotDemoteInitialAuthorityAndReleasesProbe()
    {
        using var policy = new Http3ProtocolPolicy(isHttp3Supported: () => true);
        var call = 0;

        using var transport = new RecordingHandler(req =>
        {
            call++;
            var resp = new HttpResponseMessage(HttpStatusCode.OK);
            if (call == 1)
            {
                resp.Version = HttpVersion.Version20;
                resp.RequestMessage = req;
                resp.Headers.TryAddWithoutValidation("Alt-Svc", "h3=\":443\"; ma=2592000");
            }
            else if (call == 2)
            {
                // Simulate transparent redirect inside SocketsHttpHandler to another host over HTTP/2.
                resp.Version = HttpVersion.Version20;
                resp.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://cdn.example.com/file.png");
            }
            else
            {
                // Subsequent request to initial authority can still probe and verify HTTP/3 (probe lock was released).
                resp.Version = HttpVersion.Version30;
                resp.RequestMessage = req;
            }

            return Task.FromResult(resp);
        });

        using var negotiation = new Http3NegotiationHandler(policy) { InnerHandler = transport };
        using var client = new HttpClient(negotiation) { BaseAddress = new Uri("https://api.solian.app/") };

        using (await client.GetAsync("/1")) { }
        using (await client.GetAsync("/2")) { }
        Assert.False(policy.IsDemoted("https://api.solian.app:443"));
        Assert.False(policy.IsVerified("https://api.solian.app:443"));

        using (var r3 = await client.GetAsync("/3"))
            Assert.Equal(HttpVersion.Version30, r3.Version);
        Assert.True(policy.IsVerified("https://api.solian.app:443"));
    }

    [Fact]
    public async Task PureTcpTimeoutsAndTlsCertificateErrorsAreNotRetriedTwiceOrFalselyDemoted()
    {
        using var policy = new Http3ProtocolPolicy(isHttp3Supported: () => true);
        var tcpTimeoutCalls = 0;
        var badTlsCalls = 0;

        using var transport = new RecordingHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/tcp-timeout")
            {
                tcpTimeoutCalls++;
                throw new TaskCanceledException("TCP connect timed out", new TimeoutException("ConnectTimeout"));
            }

            badTlsCalls++;
            throw new HttpRequestException(HttpRequestError.SecureConnectionError, "SSL certificate untrusted");
        });

        using var negotiation = new Http3NegotiationHandler(policy) { InnerHandler = transport };
        using var client = new HttpClient(negotiation) { BaseAddress = new Uri("https://api.solian.app/") };

        await Assert.ThrowsAsync<TaskCanceledException>(() => client.GetAsync("/tcp-timeout"));
        Assert.Equal(1, tcpTimeoutCalls);
        Assert.False(policy.IsDemoted("https://api.solian.app:443"));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("/bad-tls"));
        Assert.Equal(1, badTlsCalls);
        Assert.False(policy.IsDemoted("https://api.solian.app:443"));
    }

    [Fact]
    public async Task Http3ProtocolVersionFallbackErrorDemotesAndRetriesOnHttp2WhereasHttp2ProtocolErrorPropagates()
    {
        using var policy = new Http3ProtocolPolicy(isHttp3Supported: () => true);
        var h2ProtocolCalls = 0;

        using var transport = new RecordingHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/verify")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Version = HttpVersion.Version30,
                    RequestMessage = req,
                });
            }

            if (req.RequestUri.AbsolutePath == "/h3-fallback" && req.Version == HttpVersion.Version30)
            {
                // RFC 9114 H3_VERSION_FALLBACK = 0x0110
                throw new HttpProtocolException(0x0110, "H3_VERSION_FALLBACK", null);
            }

            if (req.RequestUri.AbsolutePath == "/h2-error")
            {
                h2ProtocolCalls++;
                // RFC 9113 HTTP/2 INTERNAL_ERROR = 0x02 (< 0x0100, not HTTP/3)
                throw new HttpProtocolException(0x02, "H2 INTERNAL_ERROR", null);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Version = HttpVersion.Version20,
                RequestMessage = req,
            });
        });

        using var negotiation = new Http3NegotiationHandler(policy) { InnerHandler = transport };
        using var client = new HttpClient(negotiation) { BaseAddress = new Uri("https://api.solian.app/") };

        using (await client.GetAsync("/verify")) { }
        Assert.True(policy.IsVerified("https://api.solian.app:443"));

        using (var fallback = await client.GetAsync("/h3-fallback"))
            Assert.Equal(HttpVersion.Version20, fallback.Version);
        Assert.True(policy.IsDemoted("https://api.solian.app:443"));

        // Verify H2 protocol error is not misclassified as QUIC failure.
        policy.ResetAll();
        await Assert.ThrowsAsync<HttpProtocolException>(() => client.GetAsync("/h2-error"));
        Assert.Equal(1, h2ProtocolCalls);
        Assert.False(policy.IsDemoted("https://api.solian.app:443"));
    }

    [Fact]
    public async Task CrossOriginRedirectQuicFailureDemotesRedirectTargetInsteadOfInitialOrigin()
    {
        using var policy = new Http3ProtocolPolicy(isHttp3Supported: () => true);

        using var transport = new RecordingHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/verify")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Version = HttpVersion.Version30,
                    RequestMessage = req,
                });
            }

            if (req.Version == HttpVersion.Version30)
            {
                // Simulate RedirectHandler mutating request.RequestUri to CDN target before QUIC handshake fails.
                req.RequestUri = new Uri("https://cdn.broken.example/asset.bin");
                throw new HttpRequestException(
                    HttpRequestError.ConnectionError,
                    "CDN QUIC failed",
                    new QuicException(QuicError.ConnectionRefused, null, "Refused"));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Version = HttpVersion.Version20,
                RequestMessage = req,
            });
        });

        using var negotiation = new Http3NegotiationHandler(policy) { InnerHandler = transport };
        using var client = new HttpClient(negotiation) { BaseAddress = new Uri("https://api.solian.app/") };

        using (await client.GetAsync("/verify")) { }
        Assert.True(policy.IsVerified("https://api.solian.app:443"));

        using (var redirected = await client.GetAsync("/redirect-to-cdn"))
            Assert.Equal(HttpVersion.Version20, redirected.Version);

        Assert.True(policy.IsDemoted("https://cdn.broken.example:443"));
        Assert.False(policy.IsDemoted("https://api.solian.app:443"));
        Assert.True(policy.IsVerified("https://api.solian.app:443"));
    }

    [Theory]
    [InlineData("h3=\":443\"; ma=2592000", Http3NegotiationHandler.AltSvcKind.Http3)]
    [InlineData("h2=\":443\", h3=\":443\"; ma=86400", Http3NegotiationHandler.AltSvcKind.Http3)]
    [InlineData("h3-29=\":443\"; ma=86400", Http3NegotiationHandler.AltSvcKind.None)]
    [InlineData("clear", Http3NegotiationHandler.AltSvcKind.Clear)]
    public void AltSvcHeaderClassifierRecognizesFinalHttp3AndClear(string headerValue, object expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("Alt-Svc", headerValue);
        Assert.Equal((Http3NegotiationHandler.AltSvcKind)expected, Http3NegotiationHandler.ClassifyAltSvc(response));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public RecordingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
            : this((req, _) => handler(req))
        {
        }

        public RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }

    private sealed class ConfiguredFactory(HttpMessageHandler handler, Version version, HttpVersionPolicy policy) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri(SolarApiClient.BaseUrl),
            DefaultRequestVersion = version,
            DefaultVersionPolicy = policy,
        };
    }

    private sealed class StubDevice : IMlsDeviceIdProvider
    {
        public ValueTask<string> GetDeviceIdAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult("test-device");
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
