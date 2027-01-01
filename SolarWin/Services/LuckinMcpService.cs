using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SolarWin.Helpers;
using Windows.Security.Credentials;

namespace SolarWin.Services;

public sealed class LuckinAuthException : InvalidOperationException
{
    public LuckinAuthException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public interface ILuckinMcpService
{
    void BindAccount(Guid? accountId);
    Task<JsonElement> CallAsync(string tool, IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken = default);
    Task SaveTokenAsync(string token, CancellationToken cancellationToken = default);
    Task<string?> GetTokenAsync(CancellationToken cancellationToken = default);
    Task<bool> HasTokenAsync(CancellationToken cancellationToken = default);
    Task ClearTokenAsync(CancellationToken cancellationToken = default);
    Task ResetClientAsync(CancellationToken cancellationToken = default);
}

public sealed class LuckinMcpService : ILuckinMcpService, IAsyncDisposable
{
    private const string LegacyResource = "SolarWin.LuckinMcp";
    private const string LegacyUser = "bearer";
    private static readonly byte[] TokenEntropy = Encoding.UTF8.GetBytes("SolarWin.LuckinMcp.Token.v1");

    private readonly ILoggerFactory _loggerFactory;
    private readonly LuckinTokenStore _tokenStore;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private McpClient? _client;
    private string? _clientEndpoint;
    private string? _clientToken;
    private Guid? _clientAccountId;
    private Guid? _boundAccountId;
    private bool _hasAccountScope;

    public LuckinMcpService(ILoggerFactory loggerFactory)
        : this(loggerFactory, new LuckinTokenStore(
            protect: data => ProtectedData.Protect(data, TokenEntropy, DataProtectionScope.CurrentUser),
            unprotect: data => ProtectedData.Unprotect(data, TokenEntropy, DataProtectionScope.CurrentUser),
            legacyReader: ReadLegacyPasswordVaultToken,
            legacyRemover: RemoveLegacyPasswordVaultToken))
    {
    }

    internal LuckinMcpService(ILoggerFactory loggerFactory, LuckinTokenStore tokenStore)
    {
        _loggerFactory = loggerFactory;
        _tokenStore = tokenStore;
    }

    public void BindAccount(Guid? accountId)
    {
        var normalized = accountId is { } id && id != Guid.Empty ? id : (Guid?)null;
        if (_hasAccountScope && _boundAccountId == normalized)
        {
            return;
        }

        _hasAccountScope = true;
        _boundAccountId = normalized;
        _tokenStore.BindAccount(normalized);
        _ = DisposeClientAsync();
    }

    public async Task SaveTokenAsync(string token, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _tokenStore.SaveToken(token);
        await DisposeClientAsync().ConfigureAwait(false);
    }

    public Task<string?> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_tokenStore.GetToken());
    }

    public Task<bool> HasTokenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_tokenStore.HasToken());
    }

    public async Task ClearTokenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _tokenStore.ClearToken();
        await DisposeClientAsync().ConfigureAwait(false);
    }

    public Task ResetClientAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return DisposeClientAsync();
    }

    public async Task<JsonElement> CallAsync(string tool, IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken = default)
    {
        var result = await CallToolWithRecoveryAsync(tool, arguments, cancellationToken).ConfigureAwait(false);
        if (result.IsError == true)
        {
            var message = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(x => x.Text));
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? "瑞幸服务返回错误" : message);
        }

        if (result.StructuredContent is JsonElement structured)
        {
            LuckinJson.ThrowIfBusinessError(structured);
            return structured;
        }

        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(x => x.Text));
        var parsed = JsonSerializer.Deserialize<JsonElement>(text);
        LuckinJson.ThrowIfBusinessError(parsed);
        return parsed;
    }

    private async Task<CallToolResult> CallToolWithRecoveryAsync(
        string tool,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken)
    {
        var client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await client.CallToolAsync(tool, arguments, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            // StreamableHttp sessions can expire while the user is on another page or after idle time.
            // Always drop the broken client so subsequent operations reconnect cleanly.
            await DisposeClientIfSameAsync(client).ConfigureAwait(false);

            if (IsAuthFailure(ex))
            {
                throw new LuckinAuthException("瑞幸 MCP 密钥无效或已过期，请在「API 与密钥」中更新密钥", ex);
            }

            if (!IsIdempotentTool(tool))
            {
                throw;
            }

            // Read-only / idempotent tool: reconnect once with a fresh MCP session.
            var retryClient = await GetClientAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await retryClient.CallToolAsync(tool, arguments, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception retryEx) when (!cancellationToken.IsCancellationRequested && retryEx is not OperationCanceledException)
            {
                await DisposeClientIfSameAsync(retryClient).ConfigureAwait(false);
                if (IsAuthFailure(retryEx))
                {
                    throw new LuckinAuthException("瑞幸 MCP 密钥无效或已过期，请在「API 与密钥」中更新密钥", retryEx);
                }

                throw;
            }
        }
    }

    private async Task<McpClient> GetClientAsync(CancellationToken cancellationToken)
    {
        var expectedAccount = _boundAccountId;
        var hasScope = _hasAccountScope;
        if (hasScope && expectedAccount is null)
        {
            throw new LuckinAuthException("当前未登录账号，无法调用瑞幸点餐服务");
        }

        var token = _tokenStore.GetToken();
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new LuckinAuthException("请先填写并保存瑞幸 MCP 密钥");
        }

        if (!LuckinTokenStore.TryNormalizeEndpoint(AppSettings.LuckinMcpEndpoint, out var endpoint, out var endpointError))
        {
            throw new InvalidOperationException(endpointError ?? "MCP API 地址格式无效");
        }

        if (_client is { } existing
            && (!hasScope || _clientAccountId == expectedAccount)
            && string.Equals(_clientEndpoint, endpoint, StringComparison.Ordinal)
            && string.Equals(_clientToken, token, StringComparison.Ordinal))
        {
            return existing;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (hasScope && _boundAccountId != expectedAccount)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (_client is { } current
                && (!hasScope || _clientAccountId == expectedAccount)
                && string.Equals(_clientEndpoint, endpoint, StringComparison.Ordinal)
                && string.Equals(_clientToken, token, StringComparison.Ordinal))
            {
                return current;
            }

            if (_client is not null)
            {
                try { await _client.DisposeAsync().ConfigureAwait(false); } catch { }
                _client = null;
                _clientEndpoint = null;
                _clientToken = null;
                _clientAccountId = null;
            }

            var options = new HttpClientTransportOptions
            {
                Endpoint = new Uri(endpoint),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
            };
            var transport = new HttpClientTransport(options, _loggerFactory);
            try
            {
                _client = await McpClient.CreateAsync(transport, new McpClientOptions(), _loggerFactory, cancellationToken).ConfigureAwait(false);
                _clientEndpoint = endpoint;
                _clientToken = token;
                _clientAccountId = expectedAccount;
                return _client;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
            {
                if (IsAuthFailure(ex))
                {
                    throw new LuckinAuthException("瑞幸 MCP 密钥无效或已过期，请在「API 与密钥」中更新密钥", ex);
                }

                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static bool IsIdempotentTool(string tool) => tool is
        "queryShopList" or
        "searchProductForMcp" or
        "queryProductDetailInfo" or
        "switchProduct" or
        "previewOrder" or
        "queryOrderDetailInfo";

    private static bool IsAuthFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
            {
                return true;
            }

            if (current.Message.Contains("401", StringComparison.Ordinal)
                && (current.Message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase)
                    || current.Message.Contains("未授权", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private async Task DisposeClientIfSameAsync(McpClient candidate)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_client, candidate))
            {
                try { await _client.DisposeAsync().ConfigureAwait(false); } catch { }
                _client = null;
                _clientEndpoint = null;
                _clientToken = null;
                _clientAccountId = null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DisposeClientAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_client is not null)
            {
                try { await _client.DisposeAsync().ConfigureAwait(false); } catch { }
            }

            _client = null;
            _clientEndpoint = null;
            _clientToken = null;
            _clientAccountId = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string? ReadLegacyPasswordVaultToken()
    {
        try
        {
            var credential = new PasswordVault().Retrieve(LegacyResource, LegacyUser);
            credential.RetrievePassword();
            return credential.Password;
        }
        catch
        {
            return null;
        }
    }

    private static void RemoveLegacyPasswordVaultToken()
    {
        try
        {
            var vault = new PasswordVault();
            var credential = vault.Retrieve(LegacyResource, LegacyUser);
            vault.Remove(credential);
        }
        catch
        {
            // Absent or unavailable in unpackaged context.
        }
    }

    public ValueTask DisposeAsync() => new(DisposeClientAsync());
}
