using System.Security.Cryptography;
using System.Text;
using SolarWin.Helpers;

namespace SolarWin.Services;

/// <summary>
/// Persists the Luckin MCP Bearer token encrypted with Windows DPAPI (CurrentUser)
/// under %LOCALAPPDATA%\SolarWin, avoiding PasswordVault length/unpackaged quirks
/// while transparently migrating any legacy PasswordVault entry.
/// </summary>
public sealed class LuckinTokenStore
{
    public const string DefaultEndpoint = "https://gwmcp.lkcoffee.com/order/user/mcp";

    private readonly string _filePath;
    private readonly Func<string?>? _legacyReader;
    private readonly Action? _legacyRemover;
    private readonly Func<byte[], byte[]> _protect;
    private readonly Func<byte[], byte[]> _unprotect;
    private readonly object _sync = new();
    private bool _loaded;
    private string? _cachedToken;

    public LuckinTokenStore(
        Func<byte[], byte[]> protect,
        Func<byte[], byte[]> unprotect,
        string? filePath = null,
        Func<string?>? legacyReader = null,
        Action? legacyRemover = null)
    {
        ArgumentNullException.ThrowIfNull(protect);
        ArgumentNullException.ThrowIfNull(unprotect);
        _protect = protect;
        _unprotect = unprotect;
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(AppPaths.RootDirectory, "luckin-mcp-token.dpapi")
            : filePath;
        _legacyReader = legacyReader;
        _legacyRemover = legacyRemover;
    }

    /// <summary>
    /// Trims whitespace and strips optional "Authorization:" / "Bearer " prefixes.
    /// Returns empty string when blank.
    /// </summary>
    public static string NormalizeToken(string? rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return string.Empty;
        }

        var value = rawToken.Trim();
        if (value.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
        {
            value = value["Authorization:".Length..].Trim();
        }

        while (value.StartsWith("Bearer", StringComparison.OrdinalIgnoreCase)
            && value.Length > "Bearer".Length
            && char.IsWhiteSpace(value["Bearer".Length]))
        {
            value = value["Bearer".Length..].Trim();
        }

        return value;
    }

    /// <summary>
    /// Validates and normalizes the token for persistence and HTTP Authorization header use.
    /// </summary>
    public static string ValidateAndNormalizeToken(string? rawToken)
    {
        var normalized = NormalizeToken(rawToken);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException("请输入瑞幸 MCP 密钥", nameof(rawToken));
        }

        if (normalized.IndexOfAny(['\r', '\n']) >= 0)
        {
            throw new ArgumentException("密钥格式无效，请粘贴单行 Bearer 密钥（不含换行）", nameof(rawToken));
        }

        return normalized;
    }

    /// <summary>
    /// Validates and normalizes the MCP HTTP endpoint URL; blank resets to DefaultEndpoint.
    /// </summary>
    public static bool TryNormalizeEndpoint(string? rawEndpoint, out string normalizedEndpoint, out string? error)
    {
        var trimmed = rawEndpoint?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            normalizedEndpoint = DefaultEndpoint;
            error = null;
            return true;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            normalizedEndpoint = uri.AbsoluteUri;
            error = null;
            return true;
        }

        normalizedEndpoint = DefaultEndpoint;
        error = "MCP API 地址格式无效，请输入完整的 https:// 或 http:// 地址";
        return false;
    }

    public string SaveToken(string rawToken)
    {
        var normalized = ValidateAndNormalizeToken(rawToken);
        lock (_sync)
        {
            WriteProtectedFile(normalized);
            _cachedToken = normalized;
            _loaded = true;
            TryInvokeLegacyRemover();
        }

        return normalized;
    }

    public string? GetToken()
    {
        lock (_sync)
        {
            if (_loaded)
            {
                return _cachedToken;
            }

            var stored = TryReadProtectedFile();
            if (!string.IsNullOrWhiteSpace(stored))
            {
                _cachedToken = stored;
                _loaded = true;
                return stored;
            }

            string? legacyRaw = null;
            try
            {
                legacyRaw = _legacyReader?.Invoke();
            }
            catch
            {
                // Ignore legacy vault read errors.
            }

            var legacy = NormalizeToken(legacyRaw);
            if (string.IsNullOrWhiteSpace(legacy) || legacy.IndexOfAny(['\r', '\n']) >= 0)
            {
                _cachedToken = null;
                _loaded = true;
                return null;
            }

            // Transparently migrate legacy PasswordVault token into the DPAPI file.
            try
            {
                WriteProtectedFile(legacy);
            }
            catch
            {
                // Best-effort migration; still return the recovered token.
            }

            _cachedToken = legacy;
            _loaded = true;
            return legacy;
        }
    }

    public bool HasToken() => !string.IsNullOrWhiteSpace(GetToken());

    public void ClearToken()
    {
        lock (_sync)
        {
            try
            {
                if (File.Exists(_filePath))
                {
                    File.Delete(_filePath);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }

            _cachedToken = null;
            _loaded = true;
            TryInvokeLegacyRemover();
        }
    }

    private string? TryReadProtectedFile()
    {
        if (!File.Exists(_filePath))
        {
            return null;
        }

        byte[]? protectedBytes = null;
        byte[]? plaintext = null;
        try
        {
            protectedBytes = File.ReadAllBytes(_filePath);
            if (protectedBytes.Length == 0)
            {
                return null;
            }

            plaintext = _unprotect(protectedBytes);
            var raw = Encoding.UTF8.GetString(plaintext);
            var normalized = NormalizeToken(raw);
            return string.IsNullOrWhiteSpace(normalized) || normalized.IndexOfAny(['\r', '\n']) >= 0
                ? null
                : normalized;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
            if (protectedBytes is not null) CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    private void WriteProtectedFile(string normalizedToken)
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var plaintext = Encoding.UTF8.GetBytes(normalizedToken);
        byte[]? protectedBytes = null;
        var temporary = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            protectedBytes = _protect(plaintext);
            using (var stream = new FileStream(
                temporary,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough))
            {
                stream.Write(protectedBytes, 0, protectedBytes.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _filePath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (protectedBytes is not null) CryptographicOperations.ZeroMemory(protectedBytes);
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
        }
    }

    private void TryInvokeLegacyRemover()
    {
        try
        {
            _legacyRemover?.Invoke();
        }
        catch
        {
            // Ignore legacy vault removal errors.
        }
    }
}
