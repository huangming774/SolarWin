using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace SolarWin.Helpers;

/// <summary>
/// Disk-backed offline cache under %LOCALAPPDATA%\SolarWin\cache.
/// Stores single-pass UTF-8 JSON envelopes with optional TTL for multi-session reuse
/// (transparently reads legacy v2 string-payload envelopes as well).
/// </summary>
public static class OfflineCache
{
    private static readonly object PublicationLock = new();
    private static readonly Dictionary<string, long> KeyRemoveWatermarks = new(StringComparer.Ordinal);
    private static long _epoch;
    private static long _clearWatermark;
    internal static long Generation => Interlocked.Read(ref _epoch);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        TypeInfoResolver = JsonTypeInfoResolver.Combine(
            SolarJsonContext.Default,
            new DefaultJsonTypeInfoResolver()),
    };

    public static void SetJson<T>(string key, T value, TimeSpan? ttl = null)
        => SetJson(key, value, ttl, Generation);

    /// <summary>
    /// Enqueues cache serialization and atomic disk publication onto
    /// <see cref="BoundedPriorityWorkQueue.Shared"/> so UI threads never stall on NTFS I/O.
    /// </summary>
    public static void SetJsonInBackground<T>(string key, T value, TimeSpan? ttl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var generation = Generation;
        _ = BoundedPriorityWorkQueue.Shared.RunAsync(WorkPriority.Low, () =>
        {
            try
            {
                SetJson(key, value, ttl, generation);
            }
            catch
            {
                // Optional offline cache writes must never fail foreground flows.
            }

            return 0;
        });
    }

    internal static void SetJson<T>(string key, T value, TimeSpan? ttl, long generation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        AppPaths.EnsureDirectories();
        var now = DateTimeOffset.UtcNow;
        var envelope = new CacheEnvelope<T>
        {
            SavedAtUtc = now,
            ExpiresAtUtc = ttl is { } t ? now.Add(t) : null,
            Data = value,
        };
        var path = PathFor(key);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // Single-pass UTF-8 serialization directly to disk (zero intermediate string / double escaping).
            using (var fs = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 4096))
            {
                JsonSerializer.Serialize(fs, envelope, JsonOptions);
            }

            lock (PublicationLock)
            {
                var keyWatermark = KeyRemoveWatermarks.TryGetValue(key, out var kw) ? kw : 0L;
                if (generation >= _clearWatermark && generation >= keyWatermark)
                {
                    File.Move(temporary, path, overwrite: true);
                }
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch { }
            }
        }
    }

    public static Task<(bool Found, T? Value)> TryGetJsonAsync<T>(
        string key,
        bool allowExpired = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return BoundedPriorityWorkQueue.Shared.RunAsync(
            WorkPriority.Normal,
            () => TryGetJson<T>(key, out var value, allowExpired) ? (true, value) : (false, default),
            cancellationToken);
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

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096);
            using var doc = JsonDocument.Parse(fs);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!allowExpired
                && root.TryGetProperty("expires_at_utc", out var expEl)
                && expEl.ValueKind == JsonValueKind.String
                && expEl.TryGetDateTimeOffset(out var exp)
                && exp < DateTimeOffset.UtcNow)
            {
                return false;
            }

            // Single-pass v3 envelope: structured "data" JSON element.
            if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind != JsonValueKind.Null)
            {
                value = dataEl.Deserialize<T>(JsonOptions);
                return value is not null;
            }

            // Backward-compatible fallback for legacy v2 envelopes storing double-encoded "payload" string.
            if (root.TryGetProperty("payload", out var payloadEl) && payloadEl.ValueKind == JsonValueKind.String)
            {
                var payload = payloadEl.GetString();
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    value = JsonSerializer.Deserialize<T>(payload, JsonOptions);
                    return value is not null;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public static void Remove(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        try
        {
            var path = PathFor(key);
            lock (PublicationLock)
            {
                KeyRemoveWatermarks[key] = Interlocked.Increment(ref _epoch);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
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
            KeyRemoveWatermarks.Clear();
            _clearWatermark = Interlocked.Increment(ref _epoch);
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
        Span<byte> hash = stackalloc byte[32];
        var maxUtf8 = Encoding.UTF8.GetMaxByteCount(key.Length);
        if (maxUtf8 <= 512)
        {
            Span<byte> utf8 = stackalloc byte[maxUtf8];
            var written = Encoding.UTF8.GetBytes(key.AsSpan(), utf8);
            SHA256.TryHashData(utf8[..written], hash, out _);
        }
        else
        {
            var rented = ArrayPool<byte>.Shared.Rent(maxUtf8);
            try
            {
                var written = Encoding.UTF8.GetBytes(key.AsSpan(), rented);
                SHA256.TryHashData(rented.AsSpan(0, written), hash, out _);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        var name = "v2-" + Convert.ToHexString(hash);
        return Path.Combine(AppPaths.CacheDirectory, name + ".json");
    }

    private sealed class CacheEnvelope<T>
    {
        public DateTimeOffset SavedAtUtc { get; set; }

        public DateTimeOffset? ExpiresAtUtc { get; set; }

        public T? Data { get; set; }
    }
}
