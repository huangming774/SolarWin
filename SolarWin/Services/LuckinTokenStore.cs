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

    private readonly string _defaultFilePath;
    private readonly string _rootDirectory;
    private readonly Func<string?>? _legacyReader;
    private readonly Action? _legacyRemover;
    private readonly Func<byte[], byte[]> _protect;
    private readonly Func<byte[], byte[]> _unprotect;
    private readonly object _sync = new();
    private bool _isAccountScoped;
    private Guid? _accountId;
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
        _defaultFilePath = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(AppPaths.RootDirectory, "luckin-mcp-token.dpapi")
            : filePath;
        _rootDirectory = Path.GetDirectoryName(_defaultFilePath) is { Length: > 0 } dir
            ? dir
            : AppPaths.RootDirectory;
        _legacyReader = legacyReader;
        _legacyRemover = legacyRemover;
    }

    public Guid? BoundAccountId
    {
        get
        {
            lock (_sync)
            {
                return _accountId;
            }
        }
    }

    public static void DeleteAccountTokenFile(Guid accountId, string? rootDirectory = null)
    {
        if (accountId == Guid.Empty)
        {
            return;
        }

        try
        {
            var dir = string.IsNullOrWhiteSpace(rootDirectory) ? AppPaths.RootDirectory : rootDirectory;
            var path = Path.Combine(dir, $"luckin-token-{accountId:N}.dat");
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup on account removal.
        }
    }

    /// <summary>
    /// Scopes token persistence to the active SolarWin account (<c>luckin-token-{accountId:N}.dat</c>).
    /// Passing <see langword="null"/> or <see cref="Guid.Empty"/> unbinds any active account so logged-out
    /// or newly switched sessions never inherit a previous user's Luckin MCP token.
    /// </summary>
    public void BindAccount(Guid? accountId)
    {
        var normalized = accountId is { } id && id != Guid.Empty ? id : (Guid?)null;
        lock (_sync)
        {
            if (_isAccountScoped && _accountId == normalized)
            {
                return;
            }

            _isAccountScoped = true;
            _accountId = normalized;
            _cachedToken = null;
            _loaded = false;
        }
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
            var targetPath = ResolveActiveFilePath_NoLock();
            if (targetPath is null)
            {
                throw new InvalidOperationException("当前未登录账号，无法保存瑞幸 MCP 密钥");
            }

            WriteProtectedFile(targetPath, normalized);
            _cachedToken = normalized;
            _loaded = true;
            if (_isAccountScoped)
            {
                MarkLegacyMigratedAndCleanup_NoLock();
            }
            else
            {
                TryInvokeLegacyRemover();
            }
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

            var activePath = ResolveActiveFilePath_NoLock();
            if (activePath is null)
            {
                _cachedToken = null;
                _loaded = true;
                return null;
            }

            var stored = TryReadProtectedFile(activePath);
            if (!string.IsNullOrWhiteSpace(stored))
            {
                _cachedToken = stored;
                _loaded = true;
                return stored;
            }

            if (_isAccountScoped)
            {
                var migrated = TryMigrateLegacyOnce_NoLock(activePath);
                _cachedToken = migrated;
                _loaded = true;
                return migrated;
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
                WriteProtectedFile(activePath, legacy);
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
            var activePath = ResolveActiveFilePath_NoLock();
            if (activePath is not null)
            {
                try
                {
                    if (File.Exists(activePath))
                    {
                        File.Delete(activePath);
                    }
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }

            _cachedToken = null;
            _loaded = true;
            if (!_isAccountScoped)
            {
                TryInvokeLegacyRemover();
            }
        }
    }

    private string? ResolveActiveFilePath_NoLock()
    {
        if (!_isAccountScoped)
        {
            return _defaultFilePath;
        }

        return _accountId is { } id && id != Guid.Empty
            ? Path.Combine(_rootDirectory, $"luckin-token-{id:N}.dat")
            : null;
    }

    private string GetLegacyMigrationMarkerPath_NoLock()
        => Path.Combine(_rootDirectory, "luckin-mcp-token.migrated");

    private string? TryMigrateLegacyOnce_NoLock(string targetAccountPath)
    {
        var markerPath = GetLegacyMigrationMarkerPath_NoLock();
        if (File.Exists(markerPath))
        {
            return null;
        }

        var legacyFromGlobalFile = TryReadProtectedFile(_defaultFilePath);
        string? candidate = legacyFromGlobalFile;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            string? legacyVaultRaw = null;
            try
            {
                legacyVaultRaw = _legacyReader?.Invoke();
            }
            catch
            {
                // Ignore legacy vault read errors.
            }

            var normalizedVault = NormalizeToken(legacyVaultRaw);
            if (!string.IsNullOrWhiteSpace(normalizedVault) && normalizedVault.IndexOfAny(['\r', '\n']) < 0)
            {
                candidate = normalizedVault;
            }
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        try
        {
            WriteProtectedFile(targetAccountPath, candidate);
        }
        catch
        {
            // Still retire global legacy artifacts below so a second account cannot inherit them.
        }

        MarkLegacyMigratedAndCleanup_NoLock();
        return candidate;
    }

    private void MarkLegacyMigratedAndCleanup_NoLock()
    {
        try
        {
            Directory.CreateDirectory(_rootDirectory);
            var markerPath = GetLegacyMigrationMarkerPath_NoLock();
            if (!File.Exists(markerPath))
            {
                File.WriteAllText(markerPath, "1", Encoding.ASCII);
            }
        }
        catch
        {
            // Best-effort marker write.
        }

        try
        {
            if (File.Exists(_defaultFilePath))
            {
                File.Delete(_defaultFilePath);
            }
        }
        catch
        {
            // Best-effort legacy global file removal.
        }

        TryInvokeLegacyRemover();
    }

    private string? TryReadProtectedFile(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        byte[]? protectedBytes = null;
        byte[]? plaintext = null;
        try
        {
            protectedBytes = File.ReadAllBytes(path);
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

    private void WriteProtectedFile(string targetPath, string normalizedToken)
    {
        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var plaintext = Encoding.UTF8.GetBytes(normalizedToken);
        byte[]? protectedBytes = null;
        var temporary = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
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

            File.Move(temporary, targetPath, overwrite: true);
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
