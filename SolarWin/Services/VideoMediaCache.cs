using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using SolarWin.Helpers;

namespace SolarWin.Services;

/// <summary>
/// Authenticated on-disk video cache plus native Media Foundation/D3D11 thumbnail extraction.
/// Videos are never decoded on the UI thread.
/// </summary>
public sealed class VideoMediaCache
{
    private const long MaxCachedVideoBytes = 1024L * 1024 * 1024;

    /// <summary>List thumbnails must not download a full movie just to grab one frame.</summary>
    private const long MaxThumbnailSourceBytes = 32L * 1024 * 1024;
    private const long MaxCacheBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxQueuedThumbnailOperations = 24;
    private static readonly TimeSpan MaxCacheAge = TimeSpan.FromDays(14);
    private static readonly TimeSpan OrphanedTemporaryFileAge = TimeSpan.FromDays(1);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly MediaSession _mediaSession;
    private readonly ConcurrentDictionary<string, byte> _activeTemporaryFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _createdDirectories = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _knownThumbnails = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _playbackDownloadGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SharedOperation> _inflight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _thumbnailQueueSlots = new(MaxQueuedThumbnailOperations, MaxQueuedThumbnailOperations);
    private readonly SemaphoreSlim _thumbnailWorkGate = new(2, 2);
    private readonly object _maintenanceLock = new();
    private long _nextMaintenanceAt;
    private bool _maintenanceQueued;
    private bool _maintenanceRequested;
    private readonly string _videoRoot;
    private readonly string _thumbnailRoot;

    public VideoMediaCache(
        IHttpClientFactory httpClientFactory,
        MediaSession mediaSession)
        : this(httpClientFactory, mediaSession, AppPaths.CacheDirectory)
    {
    }

    internal VideoMediaCache(
        IHttpClientFactory httpClientFactory,
        MediaSession mediaSession,
        string cacheDirectory)
    {
        _httpClientFactory = httpClientFactory;
        _mediaSession = mediaSession;
        _videoRoot = Path.Combine(cacheDirectory, "videos");
        _thumbnailRoot = Path.Combine(cacheDirectory, "video-thumbnails");
        Directory.CreateDirectory(_videoRoot);
        Directory.CreateDirectory(_thumbnailRoot);
        ScheduleMaintenance();
    }

    public async Task<string?> GetThumbnailAsync(
        string source,
        string? fileName,
        string? mimeType,
        int width,
        int height,
        CancellationToken cancellationToken = default)
    {
        var url = NormalizeSource(source);
        if (url is null || _mediaSession.Capture() is not { } scope) return null;

        var key = Hash(url);
        var thumbnailDirectory = Path.Combine(_thumbnailRoot, scope.DirectoryName);
        var outputPath = Path.Combine(thumbnailDirectory, $"{key}-{width}x{height}.png");
        if (_knownThumbnails.TryGetValue(outputPath, out _) && _mediaSession.IsCurrent(scope))
        {
            return outputPath;
        }

        using var scopedCancellation = _mediaSession.LinkCancellation(scope, cancellationToken);
        try
        {
            var result = await RunSharedAsync(
                $"{scope.OperationKey}:thumb:{outputPath}",
                async sharedToken =>
                {
                    var cached = await Task.Run(() =>
                    {
                        _mediaSession.EnsureCurrent(scope);
                        EnsureDirectory(thumbnailDirectory);
                        if (!IsUsable(outputPath)) return null;
                        TouchIfStale(outputPath);
                        _knownThumbnails[outputPath] = Environment.TickCount64;
                        return outputPath;
                    }, sharedToken).ConfigureAwait(false);
                    if (cached is not null) return cached;

                    if (!await _thumbnailQueueSlots.WaitAsync(0, sharedToken).ConfigureAwait(false))
                        return null;

                    try
                    {
                        await _thumbnailWorkGate.WaitAsync(sharedToken).ConfigureAwait(false);
                        try
                        {
                            _mediaSession.EnsureCurrent(scope);
                            var localVideo = await GetLocalVideoAsync(
                                url, fileName, mimeType, scope, sharedToken, MaxThumbnailSourceBytes).ConfigureAwait(false);
                            if (localVideo is null) return null;

                            var tempPath = TrackTemporaryFile(outputPath, ".tmp-");
                            try
                            {
                                var generated = await NativeVideoThumbnailer.GenerateAsync(
                                    localVideo, tempPath, width, height, TimeSpan.FromSeconds(1), sharedToken).ConfigureAwait(false);
                                if (!generated) return null;

                                var published = await _mediaSession.PublishAsync(scope, () =>
                                {
                                    if (IsUsable(outputPath))
                                    {
                                        TouchIfStale(outputPath);
                                        _knownThumbnails[outputPath] = Environment.TickCount64;
                                        return outputPath;
                                    }

                                    File.Move(tempPath, outputPath, overwrite: true);
                                    _knownThumbnails[outputPath] = Environment.TickCount64;
                                    ScheduleMaintenance();
                                    return outputPath;
                                }, sharedToken).ConfigureAwait(false);
                                return published;
                            }
                            finally { DeleteTemporaryFile(tempPath); }
                        }
                        finally { _thumbnailWorkGate.Release(); }
                    }
                    finally { _thumbnailQueueSlots.Release(); }
                },
                scopedCancellation.Token).ConfigureAwait(false);
            return _mediaSession.IsCurrent(scope) ? result : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_mediaSession.IsCurrent(scope))
        {
            return null;
        }
    }

    public async Task<string?> GetLocalVideoAsync(
        string source,
        string? fileName,
        string? mimeType,
        CancellationToken cancellationToken = default)
    {
        var url = NormalizeSource(source);
        if (url is null) return null;

        if (TryResolveLocalPath(url, out var directLocalPath))
        {
            return await Task.Run(() => IsUsable(directLocalPath) ? directLocalPath : null, cancellationToken)
                .ConfigureAwait(false);
        }

        if (_mediaSession.Capture() is not { } scope) return null;
        using var scopedCancellation = _mediaSession.LinkCancellation(scope, cancellationToken);
        try
        {
            var result = await GetLocalVideoAsync(url, fileName, mimeType, scope, scopedCancellation.Token, MaxCachedVideoBytes)
                .ConfigureAwait(false);
            return _mediaSession.IsCurrent(scope) ? result : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_mediaSession.IsCurrent(scope))
        {
            return null;
        }
    }

    private async Task<string?> GetLocalVideoAsync(
        string url,
        string? fileName,
        string? mimeType,
        MediaSession.Scope scope,
        CancellationToken cancellationToken,
        long maxBytes)
    {
        _mediaSession.EnsureCurrent(scope);
        if (TryResolveLocalPath(url, out var directLocalPath))
        {
            return await Task.Run(() =>
            {
                _mediaSession.EnsureCurrent(scope);
                return IsUsable(directLocalPath) ? directLocalPath : null;
            }, cancellationToken).ConfigureAwait(false);
        }

        var key = Hash(url);
        var directory = Path.Combine(_videoRoot, scope.DirectoryName);
        var extension = ResolveExtension(fileName, mimeType, url);
        var outputPath = Path.Combine(directory, key + extension);

        var localHit = await Task.Run(() =>
        {
            _mediaSession.EnsureCurrent(scope);
            EnsureDirectory(directory);
            return FindCachedVideo(directory, key);
        }, cancellationToken).ConfigureAwait(false);
        if (localHit is not null) return localHit;

        return await RunSharedAsync($"{scope.OperationKey}:video:{maxBytes}:{outputPath}", async sharedToken =>
        {
            // One playback download and up to two thumbnail sources cap in-progress bytes
            // at 1 GiB + 64 MiB, including servers that omit a Content-Length header.
            var playback = maxBytes == MaxCachedVideoBytes;
            if (playback)
                await _playbackDownloadGate.WaitAsync(sharedToken).ConfigureAwait(false);

            try
            {
                _mediaSession.EnsureCurrent(scope);
                if (FindCachedVideo(directory, key) is { } existing) return existing;
                return await DownloadAsync(url, key, directory, outputPath, scope, maxBytes, sharedToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                if (playback) _playbackDownloadGate.Release();
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> DownloadAsync(
        string url,
        string key,
        string directory,
        string outputPath,
        MediaSession.Scope scope,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(SolarApiClient.HttpClientName);
        using var request = HttpClientTransportDefaults.CreateRequest(client, HttpMethod.Get, url);
        if (TrustedMediaOrigin.IsTrusted(url))
        {
            var token = await _mediaSession.GetAccessTokenAsync(scope, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        _mediaSession.EnsureCurrent(scope);
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is long advertised && advertised > maxBytes)
            return null;

        _mediaSession.EnsureCurrent(scope);
        var tempPath = TrackTemporaryFile(outputPath, ".download-");
        try
        {
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            long total = 0;
            try
            {
                await using (var output = new FileStream(
                    tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    while (true)
                    {
                        var read = await input.ReadAsync(buffer.AsMemory(0, 128 * 1024), cancellationToken).ConfigureAwait(false);
                        if (read == 0) break;
                        _mediaSession.EnsureCurrent(scope);
                        total += read;
                        if (total > maxBytes) return null;
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }

                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (total == 0) return null;
            return await _mediaSession.PublishAsync(scope, () =>
            {
                if (FindCachedVideo(directory, key) is { } winner) return winner;
                File.Move(tempPath, outputPath, overwrite: true);
                ScheduleMaintenance();
                return outputPath;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { DeleteTemporaryFile(tempPath); }
    }

    private async Task<string?> RunSharedAsync(
        string key,
        Func<CancellationToken, Task<string?>> factory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        SharedOperation? candidate = null;
        candidate = new SharedOperation(
            token => RunAndRemoveAsync(key, candidate!, factory, token));
        var operation = _inflight.GetOrAdd(key, candidate);
        if (!ReferenceEquals(operation, candidate))
        {
            candidate.DisposeUnused();
        }

        try
        {
            return await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && operation.IsAbandoned)
        {
            // A previous last waiter canceled this shared operation just before this
            // caller joined. Remove only that instance and join a fresh operation.
            _inflight.TryRemove(new KeyValuePair<string, SharedOperation>(key, operation));
            return await RunSharedAsync(key, factory, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string?> RunAndRemoveAsync(
        string key,
        SharedOperation owner,
        Func<CancellationToken, Task<string?>> factory,
        CancellationToken cancellationToken)
    {
        try
        {
            return await factory(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _inflight.TryRemove(new KeyValuePair<string, SharedOperation>(key, owner));
            owner.MarkCompleted();
        }
    }

    /// <summary>
    /// Deduplicates identical work while allowing the underlying operation to stop once every
    /// interested page/container has canceled its wait.
    /// </summary>
    private sealed class SharedOperation
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Lazy<Task<string?>> _task;
        private int _waiterCount;
        private int _completed;
        private int _abandoned;
        public bool IsAbandoned => Volatile.Read(ref _abandoned) != 0;

        public SharedOperation(Func<CancellationToken, Task<string?>> factory)
        {
            _task = new Lazy<Task<string?>>(
                () => factory(_cancellation.Token),
                LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public async Task<string?> WaitAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _waiterCount);
            try
            {
                return await _task.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (Interlocked.Decrement(ref _waiterCount) == 0
                    && Volatile.Read(ref _completed) == 0)
                {
                    Interlocked.Exchange(ref _abandoned, 1);
                    try { _cancellation.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }
        }

        public void MarkCompleted() => Interlocked.Exchange(ref _completed, 1);

        public void DisposeUnused() => _cancellation.Dispose();
    }

    private static string? NormalizeSource(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        var trimmed = source.Trim();
        if (TryResolveLocalPath(trimmed, out var localPath)) return localPath;
        return trimmed.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : CloudFileUrlHelper.DriveFileUrl(trimmed);
    }

    private static bool TryResolveLocalPath(string candidate, out string localPath)
    {
        localPath = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile)
            {
                localPath = uri.LocalPath;
                return !string.IsNullOrWhiteSpace(localPath);
            }

            if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            {
                return false;
            }
        }

        if (Path.IsPathRooted(candidate))
        {
            localPath = candidate;
            return true;
        }

        return false;
    }

    private static string ResolveExtension(string? fileName, string? mimeType, string url)
    {
        var extension = Path.GetExtension(fileName);
        if (string.IsNullOrWhiteSpace(extension) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            extension = Path.GetExtension(uri.AbsolutePath);
        if (!string.IsNullOrWhiteSpace(extension) && extension.Length <= 8) return extension.ToLowerInvariant();
        return mimeType?.ToLowerInvariant() switch
        {
            "video/webm" => ".webm",
            "video/quicktime" => ".mov",
            "video/x-matroska" => ".mkv",
            "video/x-msvideo" => ".avi",
            _ => ".mp4",
        };
    }

    private static string Hash(string value)
    {
        Span<byte> hash = stackalloc byte[32];
        var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (maxBytes <= 512)
        {
            Span<byte> utf8 = stackalloc byte[maxBytes];
            var written = Encoding.UTF8.GetBytes(value, utf8);
            SHA256.HashData(utf8[..written], hash);
        }
        else
        {
            var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                var written = Encoding.UTF8.GetBytes(value, rented);
                SHA256.HashData(rented.AsSpan(0, written), hash);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        return Convert.ToHexStringLower(hash);
    }

    private static string? FindCachedVideo(string directory, string key)
    {
        try
        {
            if (!Directory.Exists(directory)) return null;
            foreach (var path in Directory.EnumerateFiles(directory, key + ".*"))
            {
                if (IsTemporaryPath(Path.GetFileName(path))) continue;
                if (IsUsable(path)) return TouchIfStale(path);
            }
        }
        catch
        {
            // A cache lookup must not turn into a download failure.
        }

        return null;
    }

    private static bool IsUsable(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0;
        }
        catch { return false; }
    }

    private static string TouchIfStale(string path)
    {
        try
        {
            var now = DateTime.UtcNow;
            if (now - File.GetLastWriteTimeUtc(path) > TimeSpan.FromHours(1))
            {
                File.SetLastWriteTimeUtc(path, now);
            }
        }
        catch { }
        return path;
    }

    private void ScheduleMaintenance()
    {
        lock (_maintenanceLock)
        {
            _maintenanceRequested = true;
            if (_maintenanceQueued) return;
            _maintenanceQueued = true;
        }

        _ = Task.Run(async () =>
        {
            while (true)
            {
                TimeSpan delay;
                lock (_maintenanceLock)
                {
                    if (!_maintenanceRequested)
                    {
                        _maintenanceQueued = false;
                        return;
                    }
                    delay = TimeSpan.FromMilliseconds(Math.Max(0, _nextMaintenanceAt - Environment.TickCount64));
                }

                await Task.Delay(delay).ConfigureAwait(false);
                lock (_maintenanceLock)
                {
                    _maintenanceRequested = false;
                    _nextMaintenanceAt = Environment.TickCount64 + (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
                }
                MaintainCache();
            }
        });
    }

    private void MaintainCache()
    {
        try
        {
            var files = new DirectoryInfo(_videoRoot).EnumerateFiles("*", SearchOption.AllDirectories)
                .Concat(new DirectoryInfo(_thumbnailRoot).EnumerateFiles("*", SearchOption.AllDirectories));
            var complete = new List<FileInfo>();
            var now = DateTime.UtcNow;
            foreach (var file in files)
            {
                if (IsTemporaryPath(file.Name))
                {
                    if (now - file.LastWriteTimeUtc > OrphanedTemporaryFileAge
                        && !_activeTemporaryFiles.ContainsKey(file.FullName))
                        TryDelete(file.FullName);
                }
                else
                {
                    complete.Add(file);
                }
            }

            long retained = 0;
            foreach (var file in complete.OrderByDescending(file => file.LastWriteTimeUtc))
            {
                if (now - file.LastWriteTimeUtc > MaxCacheAge || retained + file.Length > MaxCacheBytes)
                {
                    _knownThumbnails.TryRemove(file.FullName, out _);
                    TryDelete(file.FullName);
                }
                else
                    retained += file.Length;
            }
        }
        catch
        {
            // Cache maintenance must never affect app startup.
        }
    }

    private string TrackTemporaryFile(string outputPath, string suffix)
    {
        var path = outputPath + suffix + Guid.NewGuid().ToString("N");
        _activeTemporaryFiles.TryAdd(path, 0);
        return path;
    }

    private void DeleteTemporaryFile(string path)
    {
        TryDelete(path);
        _activeTemporaryFiles.TryRemove(path, out _);
    }

    private static bool IsTemporaryPath(string path)
    {
        const int guidLength = 32;
        if (path.Length <= guidLength) return false;
        var suffix = path.AsSpan(0, path.Length - guidLength);
        return (suffix.EndsWith(".download-", StringComparison.Ordinal)
                || suffix.EndsWith(".tmp-", StringComparison.Ordinal))
            && Guid.TryParseExact(path.AsSpan(path.Length - guidLength), "N", out _);
    }

    private void EnsureDirectory(string path)
    {
        if (_createdDirectories.TryAdd(path, 0))
        {
            Directory.CreateDirectory(path);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
