using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SolarWin.Data;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Services;

/// <summary>
/// Padlock challenge-response auth for Solar Network.
/// Flow matches official Solian web client:
/// POST challenge → factors → PATCH password → (optional MFA) → POST token (grant_type=authorization_code).
/// Also supports QR login. Tokens live in PasswordVault only.
/// </summary>
public sealed class AuthService : IAuthService
{
    public const string AnonymousHttpClientName = "AuthAnonymous";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(400);
    private const int MaxPollAttempts = 15;
    private static readonly TimeSpan QrPollInterval = TimeSpan.FromSeconds(2);

    private readonly ISolarApiClient _api;
    private readonly ITokenStorage _tokenStorage;
    private readonly IAccountSessionService _sessions;
    private readonly IAccountDbContextFactory _accountDb;
    private readonly IChatWritePump _writePump;
    private readonly IMlsClientService _mls;
    private readonly object _mlsInitializationLock = new();
    private CancellationTokenSource? _mlsInitialization;
    private long? _mlsInitializationVersion;
    private readonly IHttpClientFactory _httpClientFactory;
    private DateTimeOffset? _accessExpiresAt;
    private readonly AuthSessionGate _session;
    private readonly IChatWebSocketService _ws;

    public AuthService(
        ISolarApiClient api,
        ITokenStorage tokenStorage,
        IAccountSessionService sessions,
        IAccountDbContextFactory accountDb,
        IChatWritePump writePump,
        IMlsClientService mls,
        IHttpClientFactory httpClientFactory, AuthSessionGate session, IChatWebSocketService ws)
    {
        _api = api;
        _tokenStorage = tokenStorage;
        _sessions = sessions;
        _accountDb = accountDb;
        _writePump = writePump;
        _mls = mls;
        _httpClientFactory = httpClientFactory;
        _session = session;
        _ws = ws;

        if (_sessions is AccountSessionService concreteSessions)
        {
            concreteSessions.RegisterActiveSessionCallbacks(
                id => CurrentAccount?.Id == id,
                HandleActiveAccountRemovedUnderLockAsync);
        }
    }

    public bool IsAuthenticated { get; private set; }

    public SnAccount? CurrentAccount { get; private set; }

    public event EventHandler? AuthenticationStateChanged;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var version = _session.Version;
        _accessExpiresAt = await _tokenStorage.GetAccessTokenExpiresAtAsync(cancellationToken).ConfigureAwait(false);
        string? token;
        try
        {
            token = await GetTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SolarApiException { StatusCode: not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) }
                                   or HttpRequestException)
        {
            // Offline / 5xx while attempting to refresh an expired cached access token:
            // never attach the known-expired access token as Bearer; fall back to offline cache if refresh token exists.
            await _api.SetBearerTokenAsync(null, cancellationToken).ConfigureAwait(false);
            var hasRefresh = !string.IsNullOrWhiteSpace(await _tokenStorage.GetRefreshTokenAsync(cancellationToken).ConfigureAwait(false));
            if (hasRefresh
                && _sessions.ActiveAccountId is { } offlineAid
                && OfflineCache.TryGetJson<SnAccount>($"account_me_{offlineAid:N}", out var offlineCached, allowExpired: true)
                && offlineCached is not null)
            {
                CurrentAccount = offlineCached;
                IsAuthenticated = true;
                BindLocalDatabaseIfPossible();
            }
            else
            {
                CurrentAccount = null;
                IsAuthenticated = false;
            }

            _session.ThrowIfChanged(version);
            await RaiseAuthChangedAsync().ConfigureAwait(false);
            ScheduleMlsInitialization(version);
            return;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            IsAuthenticated = false;
            CurrentAccount = null;
            await RaiseAuthChangedAsync().ConfigureAwait(false);
            return;
        }

        // Cache-first startup: if a non-expired token and cached account exist locally,
        // hydrate and enter the shell immediately, then revalidate /me in the background.
        var tokenFresh = _accessExpiresAt is null || _accessExpiresAt.Value > DateTimeOffset.UtcNow.AddMinutes(1);
        if (tokenFresh
            && _sessions.ActiveAccountId is { } cachedAid
            && OfflineCache.TryGetJson<SnAccount>($"account_me_{cachedAid:N}", out var cachedMe, allowExpired: true)
            && cachedMe is { Id: var cid } && cid == cachedAid)
        {
            CurrentAccount = cachedMe;
            IsAuthenticated = true;
            BindLocalDatabaseIfPossible();
            _session.ThrowIfChanged(version);
            await RaiseAuthChangedAsync().ConfigureAwait(false);
            ScheduleMlsInitialization(version);
            _ = RevalidateSessionInBackgroundAsync(version);
            return;
        }

        try
        {
            var me = await GetMeAsync(cancellationToken).ConfigureAwait(false);
            if (me is not null)
            {
                var committed = await RememberProfileForSessionAsync(
                    me,
                    version,
                    requireActiveMatch: false,
                    onCommittedUnderLock: () =>
                    {
                        CurrentAccount = me;
                        IsAuthenticated = true;
                    },
                    cancellationToken).ConfigureAwait(false);
                if (!committed)
                {
                    _session.ThrowIfChanged(version);
                }
            }
            else
            {
                _session.ThrowIfChanged(version);
                CurrentAccount = null;
                IsAuthenticated = true;
            }

            BindLocalDatabaseIfPossible();
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            await _session.Mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
            var transitioning = false;
            try
            {
                _session.ThrowIfChanged(version);
                CancelMlsInitialization();
                transitioning = true;
                _session.BeginTransition();
                await _ws.DisconnectAsync().ConfigureAwait(false);
                await _sessions.OnLoggedOutAsync(removeProfile: false, cancellationToken).ConfigureAwait(false);
                await _api.SetBearerTokenAsync(null, cancellationToken).ConfigureAwait(false);
                _accessExpiresAt = null;
                IsAuthenticated = false;
                CurrentAccount = null;
            }
            finally
            {
                if (transitioning)
                {
                    _session.EndTransition();
                }

                _session.Mutex.Release();
            }

            await RaiseAuthChangedAsync().ConfigureAwait(false);
            return;
        }
        catch (Exception ex) when (ex is SolarApiException or HttpRequestException)
        {
            // Offline / 5xx: try disk cache for last account, keep tokens for retry.
            if (_sessions.ActiveAccountId is { } aid
                && OfflineCache.TryGetJson<SnAccount>($"account_me_{aid:N}", out var cached, allowExpired: true)
                && cached is not null)
            {
                CurrentAccount = cached;
                IsAuthenticated = true;
                BindLocalDatabaseIfPossible();
            }
            else
            {
                IsAuthenticated = !string.IsNullOrWhiteSpace(token);
                CurrentAccount = null;
            }
        }

        _session.ThrowIfChanged(version);
        await RaiseAuthChangedAsync().ConfigureAwait(false);
        ScheduleMlsInitialization(version);
    }

    private async Task RevalidateSessionInBackgroundAsync(long version)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var linked = _session.LinkCancellation(version, timeout.Token);
            var fresh = await GetMeAsync(linked.Token).ConfigureAwait(false);
            if (_session.Version != version || _session.IsTransitioning || fresh is null)
            {
                return;
            }

            var committed = await RememberProfileForSessionAsync(
                fresh,
                version,
                requireActiveMatch: true,
                onCommittedUnderLock: () =>
                {
                    CurrentAccount = fresh;
                    IsAuthenticated = true;
                },
                linked.Token).ConfigureAwait(false);

            if (!committed || _session.Version != version || _session.IsTransitioning)
            {
                return;
            }

            await RaiseAuthChangedAsync().ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            var shouldNotifyLogout = false;
            await _session.Mutex.WaitAsync().ConfigureAwait(false);
            var transitioning = false;
            try
            {
                if (_session.Version != version || _session.IsTransitioning)
                {
                    return;
                }

                CancelMlsInitialization();
                transitioning = true;
                _session.BeginTransition();
                try
                {
                    await _mls.ResetAsync().ConfigureAwait(false);
                }
                catch (Exception mlsEx) when (mlsEx is MlsClientException or MlsNativeException)
                {
                    System.Diagnostics.Debug.WriteLine($"[MLS] reset on revalidation 401 failed: {mlsEx.GetType().Name}");
                }

                await _ws.DisconnectAsync().ConfigureAwait(false);
                await _sessions.OnLoggedOutAsync(removeProfile: false).ConfigureAwait(false);
                await _api.SetBearerTokenAsync(null).ConfigureAwait(false);
                _accessExpiresAt = null;
                IsAuthenticated = false;
                CurrentAccount = null;
                shouldNotifyLogout = true;
            }
            finally
            {
                if (transitioning)
                {
                    _session.EndTransition();
                }

                _session.Mutex.Release();
            }

            if (shouldNotifyLogout)
            {
                await NotifyForcedLogoutAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // Offline / transient network timeout — keep cached session usable.
        }
    }

    public async Task<TokenExchangeResponse> LoginAsync(
        string accountName,
        string password,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountName);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        var expectedVersion = _session.Version;

        // 1) Create challenge
        SnAuthChallenge challenge;
        try
        {
            challenge = await StartChallengeAsync(accountName.Trim(), cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            throw new SolarApiException("账户不存在或无法创建登录挑战。", ex.StatusCode, ex.ResponseBody, ex);
        }

        // 2) Poll challenge status
        challenge = await PollChallengeAsync(challenge.Id, cancellationToken).ConfigureAwait(false);

        // 3) Resolve password factor + submit
        var factors = await GetChallengeFactorsAsync(challenge.Id, cancellationToken).ConfigureAwait(false);
        var passwordFactor = factors.FirstOrDefault(f => f.Type == AccountAuthFactorType.Password)
            ?? factors.FirstOrDefault();

        if (passwordFactor is null)
        {
            throw new SolarApiException("该账户没有可用的认证方式。");
        }

        try
        {
            challenge = await SubmitFactorAsync(challenge.Id, passwordFactor.Id, password, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
        {
            throw new SolarApiException("密码错误或验证失败。", ex.StatusCode, ex.ResponseBody, ex);
        }

        // Poll once — may still need more factors
        challenge = await PollChallengeUntilCompletedAsync(challenge, cancellationToken).ConfigureAwait(false);

        if (!challenge.IsCompleted)
        {
            var remaining = await GetRemainingFactorsAsync(challenge, passwordFactor.Id, cancellationToken)
                .ConfigureAwait(false);
            throw new MultiFactorRequiredException(challenge.Id, remaining, challenge);
        }

        return await FinishLoginAsync(challenge.Id, expectedVersion, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TokenExchangeResponse> CompleteFactorAsync(
        Guid challengeId,
        Guid factorId,
        string secret,
        CancellationToken cancellationToken = default)
    {
        if (challengeId == Guid.Empty)
        {
            throw new ArgumentException("challengeId 无效。", nameof(challengeId));
        }

        if (factorId == Guid.Empty)
        {
            throw new ArgumentException("factorId 无效。", nameof(factorId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(secret);

        var expectedVersion = _session.Version;

        SnAuthChallenge challenge;
        try
        {
            challenge = await SubmitFactorAsync(challengeId, factorId, secret.Trim(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
        {
            throw new SolarApiException("验证码或第二因素错误。", ex.StatusCode, ex.ResponseBody, ex);
        }

        challenge = await PollChallengeUntilCompletedAsync(challenge, cancellationToken).ConfigureAwait(false);

        if (!challenge.IsCompleted)
        {
            var remaining = await GetRemainingFactorsAsync(challenge, factorId, cancellationToken)
                .ConfigureAwait(false);
            throw new MultiFactorRequiredException(challenge.Id, remaining, challenge);
        }

        return await FinishLoginAsync(challenge.Id, expectedVersion, cancellationToken).ConfigureAwait(false);
    }

    public Task RequestFactorCodeAsync(Guid challengeId, Guid factorId, CancellationToken cancellationToken = default)
    {
        if (challengeId == Guid.Empty)
        {
            throw new ArgumentException("challengeId 无效。", nameof(challengeId));
        }

        if (factorId == Guid.Empty)
        {
            throw new ArgumentException("factorId 无效。", nameof(factorId));
        }

        return _api.RequestChallengeFactorAsync(challengeId, factorId, cancellationToken);
    }

    public async Task<TokenExchangeResponse> WaitForChallengeCompletionAsync(
        Guid challengeId,
        CancellationToken cancellationToken = default)
    {
        if (challengeId == Guid.Empty)
        {
            throw new ArgumentException("challengeId 无效。", nameof(challengeId));
        }

        var expectedVersion = _session.Version;

        // Longer poll window for in-app approval (up to ~3 minutes).
        var deadline = DateTimeOffset.UtcNow.AddMinutes(3);
        SnAuthChallenge challenge = await GetChallengeAsync(challengeId, cancellationToken).ConfigureAwait(false);

        while (!challenge.IsCompleted && DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (challenge.DeclinedAt is not null)
            {
                throw new SolarApiException("登录挑战已被拒绝。");
            }

            await Task.Delay(TimeSpan.FromSeconds(1.5), cancellationToken).ConfigureAwait(false);
            challenge = await GetChallengeAsync(challengeId, cancellationToken).ConfigureAwait(false);
        }

        if (!challenge.IsCompleted)
        {
            throw new SolarApiException("等待应用内确认超时。请在已登录设备上批准，或改用验证码。");
        }

        return await FinishLoginAsync(challenge.Id, expectedVersion, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TokenExchangeResponse> LoginWithQrAsync(
        Action<QrGenerateResponse> onQrGenerated,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onQrGenerated);

        var expectedVersion = _session.Version;

        // QR generate/status are public endpoints — use a bare HttpClient without Bearer.
        // Attaching a stale vault token via SolarApiClient can make Stargate return 401
        // and block the entire unauthenticated login flow.
        using var http = _httpClientFactory.CreateClient(AnonymousHttpClientName);

        var requestBody = new QrGenerateRequest
        {
            DeviceId = DeviceInfoHelper.GetDeviceId(),
            DeviceName = DeviceInfoHelper.GetDeviceName(),
            Platform = ClientPlatform.Windows,
        };

        using var genContent = new StringContent(
            JsonSerializer.Serialize(requestBody, JsonDefaults.Options),
            System.Text.Encoding.UTF8,
            "application/json");

        using var genResp = await http
            .PostAsync(QrLoginRoutes.Generate, genContent, cancellationToken)
            .ConfigureAwait(false);
        var genJson = await genResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!genResp.IsSuccessStatusCode)
        {
            throw new SolarApiException(
                "无法生成登录二维码。",
                genResp.StatusCode,
                genJson);
        }

        var generated = JsonSerializer.Deserialize<QrGenerateResponse>(genJson, JsonDefaults.Options)
            ?? throw new SolarApiException("二维码响应为空。", responseBody: genJson);

        if (generated.QrChallengeId == Guid.Empty)
        {
            throw new SolarApiException("二维码响应缺少 qr_challenge_id。", responseBody: genJson);
        }

        // Ensure phone-scannable payload even if server omits qr_data.
        if (string.IsNullOrWhiteSpace(generated.QrData))
        {
            generated.QrData = $"solian://auth/qr/{generated.QrChallengeId:D}";
        }

        onQrGenerated(generated);

        var deadline = generated.ExpiresAt
            ?? DateTimeOffset.UtcNow.AddSeconds(generated.ExpiresInSeconds > 0 ? generated.ExpiresInSeconds : 300);

        // Safety cap: never poll longer than 10 minutes.
        if (deadline > DateTimeOffset.UtcNow.AddMinutes(10))
        {
            deadline = DateTimeOffset.UtcNow.AddMinutes(10);
        }

        Guid? authChallengeId = generated.AuthChallengeId is { } id && id != Guid.Empty ? id : null;
        var consecutiveTransientErrors = 0;

        await Task.Delay(QrPollInterval, cancellationToken).ConfigureAwait(false);

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            HttpResponseMessage? statusResp = null;
            string statusJson;
            try
            {
                statusResp = await http
                    .GetAsync(QrLoginRoutes.Status(generated.QrChallengeId), cancellationToken)
                    .ConfigureAwait(false);
                statusJson = await statusResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (!cancellationToken.IsCancellationRequested)
            {
                consecutiveTransientErrors++;
                await Task.Delay(GetQrErrorDelay(consecutiveTransientErrors, retryAfter: null), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            using (statusResp)
            {
                if (statusResp.StatusCode is HttpStatusCode.NotFound)
                {
                    throw new SolarApiException("二维码已失效，请重新生成。", statusResp.StatusCode, statusJson);
                }

                if (!statusResp.IsSuccessStatusCode)
                {
                    // Transient errors — delay with backoff before next poll iteration.
                    consecutiveTransientErrors++;
                    await Task.Delay(
                            GetQrErrorDelay(consecutiveTransientErrors, statusResp.Headers.RetryAfter?.Delta),
                            cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                QrStatusResponse? status;
                try
                {
                    status = JsonSerializer.Deserialize<QrStatusResponse>(statusJson, JsonDefaults.Options);
                }
                catch (JsonException)
                {
                    status = null;
                }

                if (status is null)
                {
                    consecutiveTransientErrors++;
                    await Task.Delay(GetQrErrorDelay(consecutiveTransientErrors, retryAfter: null), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                consecutiveTransientErrors = 0;

                if (status.AuthChallengeId is { } aid && aid != Guid.Empty)
                {
                    authChallengeId = aid;
                }

                if (status.IsDeclined)
                {
                    throw new SolarApiException("已在手机上拒绝扫码登录。");
                }

                if (status.IsExpired)
                {
                    throw new SolarApiException("二维码已过期，请重新生成。");
                }

                if (!status.IsApproved)
                {
                    await Task.Delay(QrPollInterval, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // Phone approved — finish via auth challenge token exchange.
                if (authChallengeId is null || authChallengeId == Guid.Empty)
                {
                    throw new SolarApiException("扫码已批准，但缺少 auth_challenge_id，无法换票。");
                }

                var challenge = await GetChallengeAsync(authChallengeId.Value, cancellationToken).ConfigureAwait(false);
                challenge = await PollChallengeUntilCompletedAsync(challenge, cancellationToken).ConfigureAwait(false);

                if (!challenge.IsCompleted)
                {
                    // Some deployments complete the QR without step_remain==0 immediately — still try exchange.
                    try
                    {
                        return await FinishLoginAsync(authChallengeId.Value, expectedVersion, cancellationToken).ConfigureAwait(false);
                    }
                    catch (SolarApiException)
                    {
                        throw new SolarApiException("扫码已批准，但登录挑战尚未完成。请重试或改用密码登录。");
                    }
                }

                return await FinishLoginAsync(authChallengeId.Value, expectedVersion, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new SolarApiException("扫码登录超时，请重新生成二维码。");
    }

    public Task<SnAccount> RegisterAsync(AccountCreateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _api.RegisterAccountAsync(request, cancellationToken);
    }

    public async Task<TokenExchangeResponse> RecoverAsync(
        RecoveryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var expectedVersion = _session.Version;
        var tokens = await _api.RecoverAccountAsync(request, cancellationToken).ConfigureAwait(false);
        return await CommitExchangedTokensAsync(tokens, expectedVersion, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TokenExchangeResponse> RefreshTokenAsync(CancellationToken cancellationToken = default)
    {
        var tokens = await _api.RefreshAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        _accessExpiresAt = await _tokenStorage.GetAccessTokenExpiresAtAsync(cancellationToken).ConfigureAwait(false);
        return tokens;
    }

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        CancelMlsInitialization();
        try
        {
            await _api.PostAsync("/stargate/auth/logout", cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException)
        {
            // Best-effort server logout.
        }

        await _session.Mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CancelMlsInitialization();
            _session.BeginTransition();
            try
            {
                await _mls.ResetAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is MlsClientException or MlsNativeException)
            {
                System.Diagnostics.Debug.WriteLine($"[MLS] reset on logout failed: {ex.GetType().Name}");
            }

            await _ws.DisconnectAsync().ConfigureAwait(false);
            await _sessions.OnLoggedOutAsync(removeProfile: false, cancellationToken).ConfigureAwait(false);
            await _api.SetBearerTokenAsync(null, cancellationToken).ConfigureAwait(false);
            _accessExpiresAt = null;
            CurrentAccount = null;
            IsAuthenticated = false;
            await RaiseAuthChangedAsync().ConfigureAwait(false);
        }
        finally { _session.EndTransition(); _session.Mutex.Release(); }
    }

    public async Task SwitchAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await _session.Mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CancelMlsInitialization();
            _session.BeginTransition();
            CurrentAccount = null;
            IsAuthenticated = false;
            await RaiseAuthChangedAsync().ConfigureAwait(false);
            await _ws.DisconnectAsync().ConfigureAwait(false);
            await _sessions.SwitchToAsync(accountId, cancellationToken).ConfigureAwait(false);
            await _api.SetBearerTokenAsync(null, cancellationToken).ConfigureAwait(false);
            _accessExpiresAt = null;
        }
        finally { _session.EndTransition(); _session.Mutex.Release(); }
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (IsAuthenticated)
        {
            try { await _ws.ConnectAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { System.Diagnostics.Debug.WriteLine($"[Auth] reconnect after switch: {ex.GetType().Name}"); }
        }
    }

    public async Task<string?> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        var version = _session.Version;
        string? access;
        string? refresh;
        await _session.Mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _session.ThrowIfChanged(version);
            access = await _tokenStorage.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            _accessExpiresAt = await _tokenStorage.GetAccessTokenExpiresAtAsync(cancellationToken).ConfigureAwait(false);
            refresh = await _tokenStorage.GetRefreshTokenAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(access) && !IsAccessExpired())
            {
                await _api.SetBearerTokenAsync(access, cancellationToken).ConfigureAwait(false);
                IsAuthenticated = true;
                return access;
            }

            // Never attach a known-expired access token as active Bearer before attempting refresh.
            await _api.SetBearerTokenAsync(null, cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(refresh))
            {
                // If still before hard expiry (within the 30s pre-refresh skew window) and no refresh token exists,
                // allow using the remaining lifetime until hard expiry.
                if (!string.IsNullOrWhiteSpace(access)
                    && _accessExpiresAt is { } exp
                    && exp > DateTimeOffset.UtcNow)
                {
                    await _api.SetBearerTokenAsync(access, cancellationToken).ConfigureAwait(false);
                    IsAuthenticated = true;
                    return access;
                }

                IsAuthenticated = false;
                return null;
            }
        }
        finally { _session.Mutex.Release(); }

        try
        {
            var tokens = await RefreshTokenAsync(cancellationToken).ConfigureAwait(false);
            await _session.Mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _session.ThrowIfChanged(version);
                if (!string.IsNullOrWhiteSpace(tokens.Token))
                {
                    await _api.SetBearerTokenAsync(tokens.Token, cancellationToken).ConfigureAwait(false);
                    IsAuthenticated = true;
                }

                return tokens.Token;
            }
            finally { _session.Mutex.Release(); }
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            var cleared = false;
            await _session.Mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
            var transitioning = false;
            try
            {
                _session.ThrowIfChanged(version);
                var current = await _tokenStorage.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
                if (current != access) return current;
                CancelMlsInitialization();
                transitioning = true;
                _session.BeginTransition();
                await _ws.DisconnectAsync().ConfigureAwait(false);
                await _sessions.OnLoggedOutAsync(removeProfile: false, cancellationToken).ConfigureAwait(false);
                await _api.SetBearerTokenAsync(null, cancellationToken).ConfigureAwait(false);
                _accessExpiresAt = null;
                IsAuthenticated = false;
                CurrentAccount = null;
                cleared = true;
            }
            finally
            {
                if (transitioning)
                {
                    _session.EndTransition();
                }

                _session.Mutex.Release();
            }

            if (cleared)
            {
                await NotifyForcedLogoutAsync().ConfigureAwait(false);
            }

            return null;
        }
    }

    public Task<SnAccount> GetMeAsync(CancellationToken cancellationToken = default)
        => _api.GetMeAsync(cancellationToken);

    private Task<TokenExchangeResponse> FinishLoginAsync(
        Guid challengeId,
        long expectedVersion,
        CancellationToken cancellationToken)
        => FinishLoginCoreAsync(challengeId, expectedVersion, cancellationToken);

    private async Task<TokenExchangeResponse> FinishLoginCoreAsync(
        Guid challengeId,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        var tokens = await ExchangeTokenAsync(challengeId, expectedVersion, cancellationToken).ConfigureAwait(false);
        return await CommitExchangedTokensAsync(tokens, expectedVersion, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TokenExchangeResponse> CommitExchangedTokensAsync(
        TokenExchangeResponse tokens,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _session.ThrowIfChanged(expectedVersion);

        var version = await PersistTokensAsync(tokens, expectedVersion, cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadCurrentAccountBestEffortAsync(version, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _session.ThrowIfChanged(version);
            IsAuthenticated = true;
            await RaiseAuthChangedAsync().ConfigureAwait(false);
            ScheduleMlsInitialization(version);
            return tokens;
        }
        catch (OperationCanceledException)
        {
            await RollbackUncommittedLoginAsync(version).ConfigureAwait(false);
            throw;
        }
    }

    private async Task RollbackUncommittedLoginAsync(long uncommittedVersion)
    {
        await _session.Mutex.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        var transitioning = false;
        try
        {
            if (_session.Version != uncommittedVersion || IsAuthenticated)
            {
                return;
            }

            CancelMlsInitialization();
            transitioning = true;
            _session.BeginTransition();
            await _tokenStorage.ClearAsync(CancellationToken.None).ConfigureAwait(false);
            await _api.SetBearerTokenAsync(null, CancellationToken.None).ConfigureAwait(false);
            _accessExpiresAt = null;
            CurrentAccount = null;
            IsAuthenticated = false;
        }
        finally
        {
            if (transitioning)
            {
                _session.EndTransition();
            }

            _session.Mutex.Release();
        }
    }

    private async Task LoadCurrentAccountBestEffortAsync(long version, CancellationToken cancellationToken)
    {
        try
        {
            var me = await GetMeAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _session.ThrowIfChanged(version);
            if (me is not null)
            {
                await RememberProfileForSessionAsync(
                    me,
                    version,
                    requireActiveMatch: false,
                    onCommittedUnderLock: () => CurrentAccount = me,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                CurrentAccount = null;
            }

            BindLocalDatabaseIfPossible();
        }
        catch (Exception ex) when (ex is SolarApiException or HttpRequestException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _session.ThrowIfChanged(version);

            // Token is valid even if profile load fails; try offline cache.
            if (_sessions.ActiveAccountId is { } aid
                && OfflineCache.TryGetJson<SnAccount>($"account_me_{aid:N}", out var cached, allowExpired: true))
            {
                CurrentAccount = cached;
                BindLocalDatabaseIfPossible();
            }
            else
            {
                CurrentAccount = null;
            }
        }
    }

    private async Task<bool> RememberProfileForSessionAsync(
        SnAccount account,
        long expectedVersion,
        bool requireActiveMatch,
        Action? onCommittedUnderLock,
        CancellationToken cancellationToken)
    {
        if (_sessions is AccountSessionService concreteSessions)
        {
            return await concreteSessions
                .RememberProfileVersionedAsync(
                    account,
                    expectedVersion,
                    requireActiveMatch,
                    onCommittedUnderLock,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        _session.ThrowIfChanged(expectedVersion);
        if (requireActiveMatch && _sessions.ActiveAccountId != account.Id)
        {
            return false;
        }

        await _sessions.RememberProfileAsync(account, cancellationToken).ConfigureAwait(false);
        _session.ThrowIfChanged(expectedVersion);
        onCommittedUnderLock?.Invoke();
        return true;
    }

    private async Task<Func<Task>?> HandleActiveAccountRemovedUnderLockAsync(CancellationToken cancellationToken)
    {
        CancelMlsInitialization();
        try
        {
            await _mls.ResetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MlsClientException or MlsNativeException)
        {
            System.Diagnostics.Debug.WriteLine($"[MLS] reset on active account removal failed: {ex.GetType().Name}");
        }

        await _ws.DisconnectAsync().ConfigureAwait(false);
        await _api.SetBearerTokenAsync(null, cancellationToken).ConfigureAwait(false);
        _accessExpiresAt = null;
        CurrentAccount = null;
        IsAuthenticated = false;
        return NotifyForcedLogoutAsync;
    }

    private async Task NotifyForcedLogoutAsync()
    {
        try { App.Services?.GetService<IChatMessageNotifier>()?.Stop(); } catch { }
        try { App.Services?.GetService<IIncomingCallService>()?.Stop(); } catch { }

        await RaiseAuthChangedAsync().ConfigureAwait(false);
        await UiDispatcher.RunAsync(() =>
        {
            if (!IsAuthenticated && !_session.IsTransitioning && App.Window is MainWindow mainWindow)
            {
                mainWindow.NavigateToLogin();
            }
        }).ConfigureAwait(false);
    }

    private static TimeSpan GetQrErrorDelay(int consecutiveErrors, TimeSpan? retryAfter)
    {
        var backoffSeconds = Math.Min(10.0, QrPollInterval.TotalSeconds * Math.Pow(2, Math.Min(Math.Max(0, consecutiveErrors - 1), 3)));
        if (retryAfter is { } delta && delta > TimeSpan.Zero)
        {
            backoffSeconds = Math.Max(backoffSeconds, Math.Min(15.0, delta.TotalSeconds));
        }

        return TimeSpan.FromSeconds(backoffSeconds);
    }

    /// <summary>
    /// Bind per-account SQLite and kick off background MigrateAsync (design v1.0 Phase 1).
    /// Does not await readiness — L2 readers must WaitUntilReadyAsync first.
    /// </summary>
    private void BindLocalDatabaseIfPossible()
    {
        var id = CurrentAccount?.Id is { } cid && cid != Guid.Empty
            ? cid
            : _sessions.ActiveAccountId is { } aid && aid != Guid.Empty
                ? aid
                : (Guid?)null;

        if (id is not { } accountId)
        {
            return;
        }

        try
        {
            _accountDb.Bind(accountId);
            _writePump.EnsureRunning();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Auth] Local DB bind failed: {ex.Message}");
        }
    }

    private void ScheduleMlsInitialization(long version)
    {
        lock (_mlsInitializationLock)
        {
            if (!IsAuthenticated || CurrentAccount is not { } account || account.Id != _sessions.ActiveAccountId
                || version != _session.Version || _session.IsTransitioning || _mlsInitializationVersion == version)
            {
                return;
            }

            _mlsInitialization?.Cancel();
            var lifetime = new CancellationTokenSource();
            _mlsInitialization = lifetime;
            _mlsInitializationVersion = version;
            _ = Task.Run(async () =>
            {
                try
                {
                    _session.ThrowIfChanged(version);
                    await _mls.InitializeAsync(lifetime.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SolarApiException or MlsClientException or MlsNativeException
                    or DllNotFoundException or BadImageFormatException or System.Security.Cryptography.CryptographicException
                    or IOException or JsonException or System.Net.Http.HttpRequestException or OperationCanceledException or ObjectDisposedException)
                {
                    System.Diagnostics.Debug.WriteLine($"[MLS] background initialization unavailable: {ex.GetType().Name}");
                }
                finally
                {
                    lock (_mlsInitializationLock)
                    {
                        if (ReferenceEquals(_mlsInitialization, lifetime)) _mlsInitialization = null;
                        lifetime.Dispose();
                    }
                }
            });
        }
    }

    private void CancelMlsInitialization()
    {
        lock (_mlsInitializationLock)
        {
            _mlsInitialization?.Cancel();
            _mlsInitialization = null;
            _mlsInitializationVersion = null;
        }
    }

    private async Task<IReadOnlyList<SnAccountAuthFactor>> GetRemainingFactorsAsync(
        SnAuthChallenge challenge,
        Guid justUsedFactorId,
        CancellationToken cancellationToken)
    {
        var factors = await GetChallengeFactorsAsync(challenge.Id, cancellationToken).ConfigureAwait(false);
        var blacklist = challenge.BlacklistFactors is { Count: > 0 }
            ? new HashSet<Guid>(challenge.BlacklistFactors)
            : [];

        blacklist.Add(justUsedFactorId);

        return factors
            .Where(f => f.Id != Guid.Empty && !blacklist.Contains(f.Id))
            .Where(f => f.Type is not AccountAuthFactorType.Password and not AccountAuthFactorType.Passkey)
            .OrderBy(f => FactorSortOrder(f.Type))
            .ToList();
    }

    private static int FactorSortOrder(AccountAuthFactorType type) => type switch
    {
        AccountAuthFactorType.Totp => 0,
        AccountAuthFactorType.Email => 1,
        AccountAuthFactorType.PhoneCode => 2,
        AccountAuthFactorType.InApp => 3,
        AccountAuthFactorType.Recovery => 4,
        _ => 10,
    };

    private Task<SnAuthChallenge> StartChallengeAsync(string account, CancellationToken cancellationToken)
    {
        var request = new ChallengeRequest
        {
            Account = account,
            DeviceId = DeviceInfoHelper.GetDeviceId(),
            DeviceName = DeviceInfoHelper.GetDeviceName(),
            Platform = ClientPlatform.Windows, // = 5
        };

        return _api.PostAsync<ChallengeRequest, SnAuthChallenge>("/stargate/auth/challenge", request, cancellationToken);
    }

    private Task<SnAuthChallenge> GetChallengeAsync(Guid challengeId, CancellationToken cancellationToken)
        => _api.GetAsync<SnAuthChallenge>($"/stargate/auth/challenge/{challengeId}", cancellationToken);

    private async Task<IReadOnlyList<SnAccountAuthFactor>> GetChallengeFactorsAsync(
        Guid challengeId,
        CancellationToken cancellationToken)
    {
        var factors = await _api
            .GetAsync<List<SnAccountAuthFactor>>($"/stargate/auth/challenge/{challengeId}/factors", cancellationToken)
            .ConfigureAwait(false);
        return factors;
    }

    private Task<SnAuthChallenge> SubmitFactorAsync(
        Guid challengeId,
        Guid factorId,
        string password,
        CancellationToken cancellationToken)
    {
        var request = new PerformChallengeRequest
        {
            FactorId = factorId,
            Password = password,
        };

        return _api.PatchAsync<PerformChallengeRequest, SnAuthChallenge>(
            $"/stargate/auth/challenge/{challengeId}",
            request,
            cancellationToken);
    }

    private async Task<TokenExchangeResponse> ExchangeTokenAsync(
        Guid challengeId,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _session.ThrowIfChanged(expectedVersion);

        // Official Solian front-end:
        //   POST /stargate/auth/token  { grant_type: "authorization_code", code: challengeId }
        var primary = new TokenExchangeRequest
        {
            GrantType = "authorization_code",
            Code = challengeId.ToString(),
        };

        try
        {
            var tokens = await _api
                .PostAsync<TokenExchangeRequest, TokenExchangeResponse>("/stargate/auth/token", primary, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _session.ThrowIfChanged(expectedVersion);
            return tokens;
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.BadRequest)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _session.ThrowIfChanged(expectedVersion);

            // Fallback for older/experimental deployments.
            var fallback = new TokenExchangeRequest
            {
                GrantType = "challenge",
                Code = challengeId.ToString(),
            };

            try
            {
                var tokens = await _api
                    .PostAsync<TokenExchangeRequest, TokenExchangeResponse>("/stargate/auth/token", fallback, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                _session.ThrowIfChanged(expectedVersion);
                return tokens;
            }
            catch (SolarApiException)
            {
                throw new SolarApiException(
                    "令牌交换失败。服务端拒绝了 authorization_code / challenge 换票。",
                    ex.StatusCode,
                    ex.ResponseBody,
                    ex);
            }
        }
    }

    private async Task<SnAuthChallenge> PollChallengeAsync(Guid challengeId, CancellationToken cancellationToken)
    {
        SnAuthChallenge? last = null;
        for (var attempt = 0; attempt < MaxPollAttempts; attempt++)
        {
            last = await GetChallengeAsync(challengeId, cancellationToken).ConfigureAwait(false);
            // Ready when we can query factors (challenge exists and not declined).
            if (last.DeclinedAt is null && last.Id != Guid.Empty)
            {
                return last;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return last ?? throw new SolarApiException("登录挑战状态轮询超时。");
    }

    private async Task<SnAuthChallenge> PollChallengeUntilCompletedAsync(
        SnAuthChallenge challenge,
        CancellationToken cancellationToken)
    {
        if (challenge.IsCompleted)
        {
            return challenge;
        }

        for (var attempt = 0; attempt < MaxPollAttempts; attempt++)
        {
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            challenge = await GetChallengeAsync(challenge.Id, cancellationToken).ConfigureAwait(false);
            if (challenge.IsCompleted)
            {
                return challenge;
            }

            if (challenge.DeclinedAt is not null)
            {
                throw new SolarApiException("登录挑战已被拒绝。");
            }

            // If step_remain stopped decreasing, stop early so MFA UI can continue.
            if (challenge.StepRemain > 0 && attempt >= 3)
            {
                return challenge;
            }
        }

        return challenge;
    }

    private async Task<long> PersistTokensAsync(
        TokenExchangeResponse tokens,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(tokens.Token))
            throw new SolarApiException("令牌交换返回了空的 access token。");
        cancellationToken.ThrowIfCancellationRequested();
        _session.ThrowIfChanged(expectedVersion);

        await _session.Mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        var transitioning = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _session.ThrowIfChanged(expectedVersion);

            // Preserve any currently active account's tokens in its own slot before overwriting the active slot.
            if (_sessions.ActiveAccountId is { } prevId
                && prevId != Guid.Empty
                && _tokenStorage is IMultiAccountTokenStorage multi)
            {
                await multi.SaveActiveSlotToAccountAsync(prevId, cancellationToken).ConfigureAwait(false);
            }

            CancelMlsInitialization();
            transitioning = true;
            _session.BeginTransition();
            var newVersion = _session.Version;
            CurrentAccount = null;
            IsAuthenticated = false;
            await RaiseAuthChangedAsync().ConfigureAwait(false);
            await _ws.DisconnectAsync().ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                await _tokenStorage.ClearAsync(CancellationToken.None).ConfigureAwait(false);
                await _api.SetBearerTokenAsync(null, CancellationToken.None).ConfigureAwait(false);
                _accessExpiresAt = null;
                cancellationToken.ThrowIfCancellationRequested();
            }

            _accessExpiresAt = tokens.ExpiresIn > 0 ? DateTimeOffset.UtcNow.AddSeconds(tokens.ExpiresIn) : null;
            await _tokenStorage.SaveTokensAsync(tokens.Token, tokens.RefreshToken, _accessExpiresAt, cancellationToken).ConfigureAwait(false);
            await _api.SetBearerTokenAsync(tokens.Token, cancellationToken).ConfigureAwait(false);
            return newVersion;
        }
        finally
        {
            if (transitioning)
            {
                _session.EndTransition();
            }

            _session.Mutex.Release();
        }
    }

    private bool IsAccessExpired()
    {
        if (_accessExpiresAt is null)
        {
            // Unknown expiry: assume still valid until API rejects.
            return false;
        }

        return DateTimeOffset.UtcNow >= _accessExpiresAt.Value.AddSeconds(-30);
    }

    private Task RaiseAuthChangedAsync()
        => UiDispatcher.RunAsync(() => AuthenticationStateChanged?.Invoke(this, EventArgs.Empty));
}
