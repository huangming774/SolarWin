using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SolarWin.Helpers;

namespace SolarWin.Services;

public sealed record MlsSecureIdentity(byte[] DatabaseKey, byte[] Signer, byte[] PublicKey);

public interface IMlsSecureStore
{
    Task<MlsSecureIdentity?> LoadAsync(Guid accountId, CancellationToken cancellationToken = default);
    Task<byte[]> GetOrCreateDatabaseKeyAsync(Guid accountId, CancellationToken cancellationToken = default);
    Task SaveAsync(Guid accountId, MlsSecureIdentity identity, CancellationToken cancellationToken = default);
    string GetDatabasePath(Guid accountId);
}

public sealed class MlsSecureStore : IMlsSecureStore
{
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("SolarWin.MLS.Identity.v1");

    public string GetDatabasePath(Guid accountId)
        => Path.Combine(GetAccountDirectory(accountId), "mls_encrypted.db");

    public async Task<MlsSecureIdentity?> LoadAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var path = GetIdentityPath(accountId);
        if (!File.Exists(path)) return null;
        var protectedBytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        try
        {
            var plaintext = ProtectedData.Unprotect(protectedBytes, GetEntropy(accountId), DataProtectionScope.CurrentUser);
            try
            {
                var identity = JsonSerializer.Deserialize<MlsSecureIdentity>(plaintext, JsonDefaults.Options)
                    ?? throw new CryptographicException("MLS identity file is empty.");
                if (identity.DatabaseKey is not { Length: 32 } || identity.Signer is not { Length: > 0 }
                    || identity.PublicKey is not { Length: > 0 })
                    throw new CryptographicException("MLS identity file has invalid key material.");
                return identity;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    public async Task<byte[]> GetOrCreateDatabaseKeyAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var directory = GetAccountDirectory(accountId);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "database-key.dpapi");
        byte[] entropy = GetEntropy(accountId);
        if (!File.Exists(path))
        {
            var database = GetDatabasePath(accountId);
            if (File.Exists(database) && new FileInfo(database).Length > 0)
            {
                throw new CryptographicException("The existing MLS database has no saved key.");
            }

            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                var protectedKey = ProtectedData.Protect(key, entropy, DataProtectionScope.CurrentUser);
                try
                {
                    await WriteProtectedAsync(path, protectedKey, overwrite: false, cancellationToken).ConfigureAwait(false);
                }
                catch (IOException) when (File.Exists(path))
                {
                    // A concurrent initializer published the key first.
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var result = ProtectedData.Unprotect(bytes, entropy, DataProtectionScope.CurrentUser);
        if (result.Length != 32)
        {
            CryptographicOperations.ZeroMemory(result);
            throw new CryptographicException("MLS database key has invalid length.");
        }

        return result;
    }

    public async Task SaveAsync(Guid accountId, MlsSecureIdentity identity, CancellationToken cancellationToken = default)
    {
        var directory = GetAccountDirectory(accountId);
        Directory.CreateDirectory(directory);
        var path = GetIdentityPath(accountId);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(identity, JsonDefaults.Options);
        byte[]? protectedBytes = null;
        try
        {
            protectedBytes = ProtectedData.Protect(plaintext, GetEntropy(accountId), DataProtectionScope.CurrentUser);
            await WriteProtectedAsync(path, protectedBytes, overwrite: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (protectedBytes is not null) CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    private static async Task WriteProtectedAsync(
        string path, byte[] bytes, bool overwrite, CancellationToken cancellationToken)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string GetAccountDirectory(Guid accountId)
        => Path.Combine(AppPaths.RootDirectory, "mls", accountId.ToString("N"));

    private static string GetIdentityPath(Guid accountId)
        => Path.Combine(GetAccountDirectory(accountId), "identity.dpapi");

    private static byte[] GetEntropy(Guid accountId)
    {
        var entropy = new byte[Purpose.Length + 16];
        Purpose.CopyTo(entropy, 0);
        accountId.TryWriteBytes(entropy.AsSpan(Purpose.Length));
        return entropy;
    }
}
