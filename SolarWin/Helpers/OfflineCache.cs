using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace SolarWin.Helpers;

/// <summary>
/// Disk-backed offline cache under %LOCALAPPDATA%\SolarWin\cache.
/// Stores JSON payloads with optional TTL for multi-session reuse.
/// </summary>
public static class OfflineCache
{
    private static readonly object PublicationLock = new();
    private static long _generation;
    internal static long Generation => Interlocked.Read(ref _generation);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static void SetJson<T>(string key, T value, TimeSpan? ttl = null)
        => SetJson(key, value, ttl, Generation);

    internal static void SetJson<T>(string key, T value, TimeSpan? ttl, long generation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        AppPaths.EnsureDirectories();
        var envelope = new CacheEnvelope
        {
            SavedAtUtc = DateTimeOffset.UtcNow,
            ExpiresAtUtc = ttl is { } t ? DateTimeOffset.UtcNow.Add(t) : null,
            Payload = JsonSerializer.Serialize(value, JsonOptions),
        };
        var path = PathFor(key);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(envelope, JsonOptions));
            lock (PublicationLock)
            {
                if (generation == _generation) File.Move(temporary, path, overwrite: true);
            }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public static bool TryGetJson<T>(string key, out T? value, bool allowExpired = false)
    {
        value = default;
        try
        {
            var path = PathFor(key);
            if (!File.Exists(path))
            {
                return false;
            }

            var envelope = JsonSerializer.Deserialize<CacheEnvelope>(File.ReadAllText(path), JsonOptions);
            if (envelope is null || string.IsNullOrWhiteSpace(envelope.Payload))
            {
                return false;
            }

            if (!allowExpired
                && envelope.ExpiresAtUtc is { } exp
                && exp < DateTimeOffset.UtcNow)
            {
                return false;
            }

            value = JsonSerializer.Deserialize<T>(envelope.Payload, JsonOptions);
            return value is not null;
        }
        catch
        {
            return false;
        }
    }

    public static void Remove(string key)
    {
        try
        {
            var path = PathFor(key);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // ignore
        }
    }

    public static int ClearAll()
    {
        lock (PublicationLock)
        {
            Interlocked.Increment(ref _generation);
            return ClearJsonFiles(AppPaths.CacheDirectory);
        }
    }

    internal static int ClearJsonFiles(string directory)
    {
        var failed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                try { File.Delete(file); }
                catch (IOException) { failed++; }
                catch (UnauthorizedAccessException) { failed++; }
            }
        }
        catch (DirectoryNotFoundException) { }
        return failed;
    }

    internal static long DirectorySize(string directory, string pattern, bool recursive = false)
    {
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = recursive,
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            long bytes = 0;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(pattern, options))
            {
                try { bytes += file.Length; }
                catch (FileNotFoundException) { }
            }
            return bytes;
        }
        catch (DirectoryNotFoundException) when (!Directory.Exists(directory)) { return 0; }
    }

    private static string PathFor(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var name = "v2-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(AppPaths.CacheDirectory, name + ".json");
    }

    private sealed class CacheEnvelope
    {
        public DateTimeOffset SavedAtUtc { get; set; }

        public DateTimeOffset? ExpiresAtUtc { get; set; }

        public string? Payload { get; set; }
    }
}
