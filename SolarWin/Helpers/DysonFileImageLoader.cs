using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml.Media.Imaging;
using SolarWin.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SolarWin.Helpers;

/// <summary>
/// Dual-path image loader for Solar cloud files.
/// <list type="bullet">
/// <item>
/// <b>GPU path (posts)</b>: <see cref="LoadImageAsync"/> / <see cref="TryAcquireCached"/> return a
/// <see cref="CanvasBitmapLease"/> over a shared <see cref="CanvasDevice"/> VRAM LRU
/// (<see cref="GpuCacheMaxBytes"/> = 64 MiB). Callers (typically <c>FastWin2DImage</c>) must dispose the lease
/// when the bitmap leaves the screen so eviction can free Direct3D textures immediately.
/// </item>
/// <item>
/// <b>Legacy path (profile / lightbox / non-migrated UI)</b>: <see cref="LoadAsync"/> / <see cref="LoadSafeAsync"/> /
/// <see cref="TryGetCached"/> return <see cref="BitmapImage"/> backed by a separate 64 MiB RAM LRU
/// (<see cref="LegacyCacheMaxBytes"/>). Combined budget stays within 128 MiB.
/// </item>
/// </list>
/// Decode widths: avatars 96px, chat/feed 640px, stickers 256px, detail 1440px. Single download hard-cap: 16 MiB.
/// All async loads honor <see cref="CancellationToken"/> and release intermediate streams/bitmaps on cancel.
/// <see cref="GpuCacheInvalidated"/> fires on <see cref="Clear"/> and device-lost so UI can re-acquire leases.
/// </summary>
public sealed class DysonFileImageLoader : IDisposable
{
    public const string ImageHttpClientName = "SolarImage";
    public const int AvatarDecodeWidth = 96;
    /// <summary>Sticker picker / bubble sticker decode side (max pixel width).</summary>
    public const int StickerThumbDecodeWidth = 256;
    public const int StickerDecodeWidth = 256;
    public const int ChatImageDecodeWidth = 640;
    public const int FeedImageDecodeWidth = 640;
    public const int ProfileDecodeWidth = 256;
    public const int BannerDecodeWidth = 1280;
    public const int DetailImageDecodeWidth = 1440;

    private const int MaxEntries = 160;
    private const int MaxDownloadBytes = 16 * 1024 * 1024;
    private const int PersistentThumbnailMaxDecodeWidth = FeedImageDecodeWidth;
    private const int PersistentThumbnailMaxFileBytes = 4 * 1024 * 1024;
    private const long PersistentThumbnailMaxTotalBytes = 256L * 1024 * 1024;
    private static readonly TimeSpan PersistentThumbnailMaxAge = TimeSpan.FromDays(30);

    /// <summary>RAM budget for legacy BitmapImage cache (chat / profile).</summary>
    private const long LegacyCacheMaxBytes = 64L * 1024 * 1024;

    /// <summary>
    /// VRAM budget for CanvasBitmap lease cache (lightbox / detail path).
    /// Feed/chat/avatar controls now cache single-copy CompositionDrawingSurfaces directly in ImageSurfaceCache (128 MiB).
    /// </summary>
    private const long GpuCacheMaxBytes = 48L * 1024 * 1024;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly MediaSession _mediaSession;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ImageLoadRegistry _inflight = new();
    private readonly ImageLoadRegistry _gpuInflight = new();
    private readonly ConcurrentDictionary<string, byte> _maintainedDiskScopes = new(StringComparer.OrdinalIgnoreCase);
    private readonly BoundedPriorityWorkQueue _diskQueue = new(4, 256, maxLowPriorityConcurrency: 3);
    private readonly BoundedPriorityWorkQueue _downloadQueue = new(8, 256, maxLowPriorityConcurrency: 5);
    private readonly BoundedPriorityWorkQueue _writeQueue = new(1, 4);
    private readonly BoundedPriorityWorkQueue _decodeQueue;
    private readonly BoundedPriorityWorkQueue _uploadQueue = new(2, 32, maxLowPriorityConcurrency: 1);
    // Bound intermediate software frames, including ones waiting to upload.
    private readonly SemaphoreSlim _frameSlots = new(5, 5);
    private readonly LeasedLruCache<string, CanvasBitmap> _gpuCache;
    private readonly object _deviceGate = new();
    private readonly object _evictGate = new();
    private CanvasDevice _device;
    private long _deviceGeneration;
    private int _deviceRecoveryInProgress;
    private long _estimatedTotalBytes;
    private int _disposed;
    private long _lookaheadUntil;

    // The image controls already keep a 360 DIP margin. Only extend it when
    // recent network reads were slow enough to warrant speculative work.
    internal bool NeedsScrollLookahead => Environment.TickCount64 < Volatile.Read(ref _lookaheadUntil);

    public DysonFileImageLoader(IHttpClientFactory httpClientFactory, MediaSession mediaSession)
    {
        _httpClientFactory = httpClientFactory;
        _mediaSession = mediaSession;
        _gpuCache = new(GpuCacheMaxBytes, StringComparer.OrdinalIgnoreCase,
            bitmap => BitmapReleasing?.Invoke(bitmap));
        MaxConcurrency = Math.Max(1, AppSettings.FileThumbnailMaxConcurrency);
        _decodeQueue = new BoundedPriorityWorkQueue(
            maxConcurrency: MaxConcurrency,
            maxQueueCapacity: 256,
            starvationAgingThreshold: 8,
            maxLowPriorityConcurrency: MaxConcurrency > 1 ? MaxConcurrency - 1 : 1,
            burstLowPriorityConcurrency: 1);
        _device = CanvasDevice.GetSharedDevice();
        _device.DeviceLost += OnDeviceLost;
    }

    public CanvasDevice Device
    {
        get
        {
            lock (_deviceGate)
            {
                return _device;
            }
        }
    }

    public long DeviceGeneration => Interlocked.Read(ref _deviceGeneration);

    public int MaxConcurrency { get; }

    public int CacheMaxEntries => MaxEntries;

    public long CacheMaxEstimatedBytes => LegacyCacheMaxBytes;

    public event EventHandler? GpuCacheInvalidated;
    internal event Action<CanvasBitmap>? BitmapReleasing;

    private sealed class CacheEntry
    {
        public required BitmapImage Image { get; init; }

        public long EstimatedBytes { get; init; }

        public long LastAccessTick;
    }

    public bool TryGetCached(string? fileIdOrUrl, out BitmapImage? image, int decodeWidth = 0)
    {
        image = null;
        var key = CacheKey(fileIdOrUrl);
        if (key is null || _mediaSession.Capture() is not { } scope)
        {
            return false;
        }

        var hit = TryGet(EffectiveKey(scope, key, decodeWidth), out var cached)
            || decodeWidth > 0 && TryGet(EffectiveKey(scope, key, 0), out cached);
        if (!hit || !_mediaSession.IsCurrent(scope)) return false;
        image = cached;
        return true;
    }

    public Task<BitmapImage?> LoadAsync(string? fileIdOrUrl, CancellationToken cancellationToken = default)
        => LoadAsync(fileIdOrUrl, decodeWidth: 0, cancellationToken);

    public async Task<BitmapImage?> LoadAsync(
        string? fileIdOrUrl,
        int decodeWidth,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = CacheKey(fileIdOrUrl);
        if (key is null || _mediaSession.Capture() is not { } scope)
        {
            return null;
        }

        var effectiveKey = EffectiveKey(scope, key, decodeWidth);
        if (TryGet(effectiveKey, out var hit)
            || decodeWidth > 0 && TryGet(EffectiveKey(scope, key, 0), out hit))
        {
            return _mediaSession.IsCurrent(scope) ? hit : null;
        }

        using var scopedCancellation = _mediaSession.LinkCancellation(scope, cancellationToken);
        try
        {
            var loaded = await _inflight.RunAsync("legacy:" + effectiveKey, WorkPriority.Normal,
                op => LoadCoreAsync(key, effectiveKey, scope, decodeWidth, op), scopedCancellation.Token)
                .ConfigureAwait(false);
            return loaded && _mediaSession.IsCurrent(scope) && TryGet(effectiveKey, out var image) ? image : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_mediaSession.IsCurrent(scope))
        {
            return null;
        }
    }

    public Task<BitmapImage?> LoadSafeAsync(string? fileIdOrUrl, CancellationToken cancellationToken = default)
        => LoadSafeAsync(fileIdOrUrl, decodeWidth: 0, cancellationToken);

    public async Task<BitmapImage?> LoadSafeAsync(
        string? fileIdOrUrl,
        int decodeWidth,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await LoadAsync(fileIdOrUrl, decodeWidth, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public bool TryAcquireCached(
        string? fileIdOrUrl,
        int decodeWidth,
        out CanvasBitmapLease? lease)
    {
        lease = null;
        var key = CacheKey(fileIdOrUrl);
        if (key is null || _mediaSession.Capture() is not { } scope) return false;
        lease = AcquireCanvasBitmapOrHigherTier(scope, key, decodeWidth);
        return lease is not null;
    }

    public Task<CanvasBitmapLease?> LoadImageAsync(
        string? fileIdOrUrl,
        int decodeWidth,
        CancellationToken cancellationToken = default)
        => LoadImageAsync(fileIdOrUrl, decodeWidth, WorkPriority.Normal, cancellationToken);

    public async Task<CanvasBitmapLease?> LoadImageAsync(
        string? fileIdOrUrl,
        int decodeWidth,
        WorkPriority priority,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(decodeWidth);

        var key = CacheKey(fileIdOrUrl);
        if (key is null || _mediaSession.Capture() is not { } scope)
        {
            return null;
        }

        if (AcquireCanvasBitmapOrHigherTier(scope, key, decodeWidth) is { } cached) return cached;

        var effectiveKey = EffectiveKey(scope, key, decodeWidth);
        var workKey = FormatBitmapWorkKey(effectiveKey);
        using var scopedCancellation = _mediaSession.LinkCancellation(scope, cancellationToken);
        try
        {
            var loaded = await _gpuInflight.RunAsync(workKey, priority,
                op => LoadGpuCoreAsync(key, effectiveKey, scope, decodeWidth, op), scopedCancellation.Token)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return loaded ? AcquireCanvasBitmap(scope, effectiveKey) : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_mediaSession.IsCurrent(scope))
        {
            return null;
        }
    }

    internal bool TryBuildSurfaceKey(
        string? fileIdOrUrl,
        out MediaSession.Scope scope,
        out string key)
    {
        scope = default;
        var normalized = CacheKey(fileIdOrUrl);
        if (normalized is null || _mediaSession.Capture() is not { } captured)
        {
            key = string.Empty;
            return false;
        }

        scope = captured;
        key = normalized;
        return true;
    }

    internal bool IsScopeCurrent(MediaSession.Scope scope) => _mediaSession.IsCurrent(scope);

    internal CancellationTokenSource LinkScopeCancellation(MediaSession.Scope scope, CancellationToken token)
        => _mediaSession.LinkCancellation(scope, token);

    internal bool IsDeviceGenerationCurrent(CanvasDevice device, long generation)
    {
        lock (_deviceGate)
        {
            return generation == _deviceGeneration && ReferenceEquals(device, _device);
        }
    }

    internal sealed class DecodedSoftwareFrame(
        SoftwareBitmap bitmap,
        uint width,
        uint height,
        CanvasDevice uploadDevice,
        long deviceGeneration) : IDisposable
    {
        public SoftwareBitmap Bitmap { get; } = bitmap;
        public uint Width { get; } = width;
        public uint Height { get; } = height;
        public CanvasDevice UploadDevice { get; } = uploadDevice;
        public long DeviceGeneration { get; } = deviceGeneration;

        public void Dispose() => Bitmap.Dispose();
    }

    internal async Task<bool> LoadAndUploadAsync(
        string key, MediaSession.Scope scope, int decodeWidth, ImageLoadRegistry.Operation op,
        Func<DecodedSoftwareFrame, bool> upload)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var bytes = await GetImageBytesAsync(key, scope, decodeWidth, op).ConfigureAwait(false);
        if (bytes is not { Length: > 0 }) return false;

        // Decode workers never wait for network I/O. Backpressure starts before allocating pixels.
        var ownsSlot = false;
        try
        {
            using var decoded = await op.RunStageAsync(_decodeQueue, async ct =>
            {
                await _frameSlots.WaitAsync(ct).ConfigureAwait(false);
                ownsSlot = true;
                return await DecodeSoftwareBitmapCoreAsync(bytes, scope, decodeWidth, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
            bytes = null;
            if (decoded is null) return false;

            return await op.RunStageAsync(_uploadQueue, ct =>
            {
                ct.ThrowIfCancellationRequested();
                _mediaSession.EnsureCurrent(scope);
                if (!IsDeviceGenerationCurrent(decoded.UploadDevice, decoded.DeviceGeneration))
                    return Task.FromResult(false);
                return Task.FromResult(upload(decoded));
            }).ConfigureAwait(false);
        }
        finally
        {
            if (ownsSlot) _frameSlots.Release();
        }
    }

    internal void NotifyScrollActivity(int durationMs = 220)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            _diskQueue.NotifyBurstActivity(durationMs);
            _downloadQueue.NotifyBurstActivity(durationMs);
            _decodeQueue.NotifyBurstActivity(durationMs);
            _uploadQueue.NotifyBurstActivity(durationMs);
        }
    }

    private async Task<DecodedSoftwareFrame?> DecodeSoftwareBitmapCoreAsync(
        byte[] bytes,
        MediaSession.Scope scope,
        int decodeWidth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _mediaSession.EnsureCurrent(scope);

        using var stream = CreateZeroCopyImageStream(bytes);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var sourceWidth = decoder.OrientedPixelWidth;
        var sourceHeight = decoder.OrientedPixelHeight;
        var (targetWidth, targetHeight) = ImageDecodePolicy.Fit(sourceWidth, sourceHeight, decodeWidth);
        var transform = new BitmapTransform
        {
            ScaledWidth = targetWidth,
            ScaledHeight = targetHeight,
            InterpolationMode = decodeWidth <= FeedImageDecodeWidth
                ? BitmapInterpolationMode.Linear
                : BitmapInterpolationMode.Cubic,
        };

        var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.ColorManageToSRgb)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _mediaSession.EnsureCurrent(scope);

            CanvasDevice uploadDevice;
            long uploadGeneration;
            lock (_deviceGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                uploadDevice = _device;
                uploadGeneration = _deviceGeneration;
            }

            return new DecodedSoftwareFrame(softwareBitmap, targetWidth, targetHeight, uploadDevice, uploadGeneration);
        }
        catch
        {
            softwareBitmap.Dispose();
            throw;
        }
    }

    private CanvasBitmapLease? AcquireCanvasBitmapOrHigherTier(
        MediaSession.Scope scope,
        string key,
        int decodeWidth)
    {
        Span<int> tiers = stackalloc int[ImageDecodePolicy.StandardBuckets.Length + 1];
        ImageDecodePolicy.GetLookupTiers(decodeWidth, tiers, out var count);
        for (var i = 0; i < count; i++)
        {
            if (AcquireCanvasBitmap(scope, EffectiveKey(scope, key, tiers[i])) is { } lease)
            {
                return lease;
            }
        }

        return null;
    }

    private CanvasBitmapLease? AcquireCanvasBitmap(MediaSession.Scope scope, string effectiveKey)
    {
        if (!_gpuCache.TryAcquire(effectiveKey, out var cached) || cached is null) return null;
        if (_mediaSession.IsCurrent(scope)) return new CanvasBitmapLease(cached);
        cached.Dispose();
        return null;
    }

    private Task<bool> LoadGpuCoreAsync(string key, string effectiveKey, MediaSession.Scope scope,
        int decodeWidth, ImageLoadRegistry.Operation op)
    {
        if (_gpuCache.TryAcquire(effectiveKey, out var existing) && existing is not null)
        {
            existing.Dispose();
            return Task.FromResult(true);
        }
        return LoadAndUploadAsync(key, scope, decodeWidth, op,
            decoded => PublishBitmap(decoded, effectiveKey, scope, op.Token));
    }

    private bool PublishBitmap(DecodedSoftwareFrame decoded, string effectiveKey,
        MediaSession.Scope scope, CancellationToken cancellationToken)
    {
        CanvasBitmap? bitmap = null;
        try
        {
            bitmap = CanvasBitmap.CreateFromSoftwareBitmap(decoded.UploadDevice, decoded.Bitmap);
            cancellationToken.ThrowIfCancellationRequested();
            _mediaSession.EnsureCurrent(scope);

            // DeviceLost may invalidate a texture between decode and upload. Do not put
            // a bitmap from the old generation into the new device cache.
            lock (_deviceGate)
            {
                if (decoded.DeviceGeneration != _deviceGeneration
                    || !ReferenceEquals(decoded.UploadDevice, _device))
                {
                    return false;
                }

                var estimatedBytes = Math.Max(1L, (long)decoded.Width * decoded.Height * 4);
                var cacheLease = _gpuCache.AddOrAcquire(effectiveKey, bitmap, estimatedBytes);
                bitmap = null;
                if (cacheLease is null)
                {
                    return false;
                }

                cacheLease.Dispose();
            }

            return true;
        }
        finally
        {
            bitmap?.Dispose();
        }
    }

    private async Task<byte[]?> GetImageBytesAsync(
        string key, MediaSession.Scope scope, int decodeWidth, ImageLoadRegistry.Operation op)
    {
        string? cachePath = null;
        var local = Path.IsPathRooted(key);
        var cached = await op.RunStageAsync(_diskQueue, async ct =>
        {
            _mediaSession.EnsureCurrent(scope);
            if (local) return await DownloadBoundedAsync(key, scope, ct).ConfigureAwait(false);
            cachePath = GetPersistentThumbnailPath(key, scope, decodeWidth);
            return cachePath is null ? null : await TryReadPersistentThumbnailAsync(cachePath, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (cached is not null || local) return cached;

        var bytes = await op.RunStageAsync(_downloadQueue, ct => DownloadBoundedAsync(key, scope, ct))
            .ConfigureAwait(false);
        _mediaSession.EnsureCurrent(scope);
        if (cachePath is not null && bytes is { Length: > 0 and <= PersistentThumbnailMaxFileBytes })
            _ = WriteThumbnailInBackgroundAsync(cachePath, bytes, scope);
        return bytes;
    }

    private async Task WriteThumbnailInBackgroundAsync(string path, byte[] bytes, MediaSession.Scope scope)
    {
        // The single writer may drop speculative writes under load. Keep the account fence
        // even after the last visible row releases its image.
        try
        {
            using var cancel = _mediaSession.LinkCancellation(scope, CancellationToken.None);
            await _writeQueue.RunAsync(WorkPriority.Low, async ct =>
            {
                await TryWritePersistentThumbnailAsync(path, bytes, scope, ct).ConfigureAwait(false);
                return true;
            }, cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Thumbnail] {ex.Message}"); }
    }

    private async Task<byte[]?> DownloadBoundedAsync(string key, MediaSession.Scope scope, CancellationToken cancellationToken)
    {
        if (Path.IsPathRooted(key))
        {
            if (!File.Exists(key)) return null;
            var info = new FileInfo(key);
            if (info.Length <= 0 || info.Length > MaxDownloadBytes)
            {
                return null;
            }

            return await File.ReadAllBytesAsync(key, cancellationToken).ConfigureAwait(false);
        }

        var url = key.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? key
            : CloudFileUrlHelper.DriveFileUrl(key);
        var client = _httpClientFactory.CreateClient(ImageHttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (TrustedMediaOrigin.IsTrusted(url))
        {
            var token = await _mediaSession.GetAccessTokenAsync(scope, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(token))
            {
                request.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            }
        }

        _mediaSession.EnsureCurrent(scope);
        var started = Environment.TickCount64;
        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > MaxDownloadBytes)
        {
            return null;
        }

        var bytes = await ReadBoundedAsync(response.Content, cancellationToken).ConfigureAwait(false);
        var now = Environment.TickCount64;
        if (bytes is { Length: > 0 } && now - started >= 40)
            Volatile.Write(ref _lookaheadUntil, now + 15_000);
        return bytes;
    }

    private string? GetPersistentThumbnailPath(string key, MediaSession.Scope scope, int decodeWidth)
    {
        if (decodeWidth <= 0 || decodeWidth > PersistentThumbnailMaxDecodeWidth)
        {
            return null;
        }

        var directory = Path.Combine(AppPaths.CacheDirectory, "image-thumbnails", scope.DirectoryName);
        if (_maintainedDiskScopes.TryAdd(scope.DirectoryName, 0))
        {
            Directory.CreateDirectory(directory);
            _ = BoundedPriorityWorkQueue.Shared.RunAsync(WorkPriority.Low, () =>
            {
                MaintainPersistentThumbnailScope(directory);
                return 0;
            });
        }

        var hash = HashKeyHex(key);
        return Path.Combine(directory, $"{hash}.img");
    }

    private static string HashKeyHex(string key)
    {
        Span<byte> hash = stackalloc byte[32];
        var maxUtf8 = Encoding.UTF8.GetMaxByteCount(key.Length);
        if (maxUtf8 <= 1024)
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

        return Convert.ToHexString(hash);
    }

    private static async Task<byte[]?> TryReadPersistentThumbnailAsync(
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }

            if (info.Length <= 0
                || info.Length > PersistentThumbnailMaxFileBytes
                || DateTime.UtcNow - info.LastWriteTimeUtc > PersistentThumbnailMaxAge)
            {
                TryDeleteFile(path);
                return null;
            }

            return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task TryWritePersistentThumbnailAsync(
        string path,
        byte[] bytes,
        MediaSession.Scope scope,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken).ConfigureAwait(false);
            await _mediaSession.PublishAsync(scope, () =>
            {
                File.Move(temporaryPath, path, overwrite: true);
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A thumbnail cache write is optional.
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private static void MaintainPersistentThumbnailScope(string directory)
    {
        try
        {
            var cutoff = DateTime.UtcNow - PersistentThumbnailMaxAge;
            var files = new DirectoryInfo(directory)
                .EnumerateFiles("*.img", SearchOption.TopDirectoryOnly)
                .ToList();

            foreach (var file in files.Where(file => file.LastWriteTimeUtc < cutoff
                                                     || file.Length <= 0
                                                     || file.Length > PersistentThumbnailMaxFileBytes))
            {
                TryDeleteFile(file.FullName);
            }

            files = new DirectoryInfo(directory)
                .EnumerateFiles("*.img", SearchOption.TopDirectoryOnly)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ToList();
            var retainedBytes = 0L;
            foreach (var file in files)
            {
                retainedBytes += file.Length;
                if (retainedBytes > PersistentThumbnailMaxTotalBytes)
                {
                    TryDeleteFile(file.FullName);
                }
            }
        }
        catch
        {
            // Disk caching is opportunistic and must never block image display.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Best effort for stale or partial cache entries.
        }
    }

    private async Task<bool> LoadCoreAsync(
        string key, string effectiveKey, MediaSession.Scope scope, int decodeWidth, ImageLoadRegistry.Operation op)
    {
        var bytes = await GetImageBytesAsync(key, scope, decodeWidth, op).ConfigureAwait(false);
        if (bytes is not { Length: > 0 }) return false;
        return await op.RunStageAsync(_decodeQueue, async ct =>
        {
            // BitmapImage also needs a height bound for very tall files and original-size requests.
            uint targetWidth, targetHeight;
            using (var header = CreateZeroCopyImageStream(bytes))
            {
                var decoder = await BitmapDecoder.CreateAsync(header).AsTask(ct).ConfigureAwait(false);
                (targetWidth, targetHeight) = ImageDecodePolicy.Fit(decoder.OrientedPixelWidth,
                    decoder.OrientedPixelHeight, decodeWidth > 0 ? decodeWidth : ImageDecodePolicy.MaxSide);
            }
            ct.ThrowIfCancellationRequested();
            var stream = CreateZeroCopyImageStream(bytes);

            var tcs = new TaskCompletionSource<BitmapImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dispatcher = App.DispatcherQueue;
            if (dispatcher is null)
            {
                stream.Dispose();
                return false;
            }

            var queued = dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, async () =>
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    stream.Seek(0);
                    var image = new BitmapImage
                    {
                        DecodePixelWidth = (int)targetWidth,
                        DecodePixelHeight = (int)targetHeight
                    };

                    await image.SetSourceAsync(stream).AsTask(ct);
                    ct.ThrowIfCancellationRequested();
                    _mediaSession.EnsureCurrent(scope);
                    AddToCache(effectiveKey, image);
                    tcs.TrySetResult(image);
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled(ct);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    stream.Dispose();
                }
            });

            if (!queued)
            {
                stream.Dispose();
                return false;
            }

            return await tcs.Task.ConfigureAwait(false) is not null;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Wraps an already-downloaded byte buffer as a WinRT <see cref="IRandomAccessStream"/>
    /// with zero intermediate byte copying or async DataWriter flush overhead.
    /// </summary>
    private static IRandomAccessStream CreateZeroCopyImageStream(byte[] bytes)
        => new MemoryStream(bytes, 0, bytes.Length, writable: false, publiclyVisible: true)
            .AsRandomAccessStream();

    private static async Task<byte[]?> ReadBoundedAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        // Fast path: when Content-Length is known, read straight into one exact-size array
        // with zero MemoryStream growth copies and zero ToArray() duplication.
        if (content.Headers.ContentLength is > 0 and <= MaxDownloadBytes)
        {
            var expected = (int)content.Headers.ContentLength.Value;
            var exact = new byte[expected];
            var offset = 0;
            while (offset < expected)
            {
                var read = await source
                    .ReadAsync(exact.AsMemory(offset, expected - offset), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    return offset == 0 ? null : exact[..offset];
                }

                offset += read;
            }

            // Probe 1 extra byte to honor MaxDownloadBytes if a server misreported Content-Length.
            var extraProbe = ArrayPool<byte>.Shared.Rent(1);
            try
            {
                var extra = await source.ReadAsync(extraProbe.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
                if (extra == 0)
                {
                    return exact;
                }

                if (expected + 1 > MaxDownloadBytes)
                {
                    return null;
                }

                using var overflow = new MemoryStream(Math.Min(MaxDownloadBytes, expected + 65536));
                overflow.Write(exact, 0, expected);
                overflow.WriteByte(extraProbe[0]);
                return await DrainStreamWithPoolAsync(source, overflow, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(extraProbe);
            }
        }

        using var buffer = new MemoryStream(65536);
        return await DrainStreamWithPoolAsync(source, buffer, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]?> DrainStreamWithPoolAsync(
        Stream source,
        MemoryStream buffer,
        CancellationToken cancellationToken)
    {
        const int chunkSize = 65536; // 64 KiB: well below 85 KB LOH threshold, reused via ArrayPool.
        var readBuffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            while (true)
            {
                var read = await source
                    .ReadAsync(readBuffer.AsMemory(0, chunkSize), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    return buffer.TryGetBuffer(out var seg)
                        && seg.Offset == 0
                        && seg.Array is not null
                        && seg.Count == seg.Array.Length
                        ? seg.Array
                        : buffer.ToArray();
                }

                if (buffer.Length + read > MaxDownloadBytes)
                {
                    return null;
                }

                buffer.Write(readBuffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
        }
    }

    private bool TryGet(string key, out BitmapImage? image)
    {
        image = null;
        if (!_cache.TryGetValue(key, out var entry))
        {
            return false;
        }

        Interlocked.Exchange(ref entry.LastAccessTick, Environment.TickCount64);
        image = entry.Image;
        return true;
    }

    private void AddToCache(string key, BitmapImage image)
    {
        var estimated = Math.Max(1L, (long)image.PixelWidth * image.PixelHeight * 4);
        if (_cache.TryRemove(key, out var previous))
        {
            Interlocked.Add(ref _estimatedTotalBytes, -previous.EstimatedBytes);
        }

        _cache[key] = new CacheEntry
        {
            Image = image,
            EstimatedBytes = estimated,
            LastAccessTick = Environment.TickCount64,
        };
        Interlocked.Add(ref _estimatedTotalBytes, estimated);
        EvictIfNeeded();
    }

    private void EvictIfNeeded()
    {
        if (_cache.Count <= MaxEntries
            && Interlocked.Read(ref _estimatedTotalBytes) <= LegacyCacheMaxBytes)
        {
            return;
        }

        lock (_evictGate)
        {
            while (!_cache.IsEmpty
                   && (_cache.Count > MaxEntries
                       || Interlocked.Read(ref _estimatedTotalBytes) > LegacyCacheMaxBytes))
            {
                var oldest = _cache.MinBy(pair => Interlocked.Read(ref pair.Value.LastAccessTick));
                if (_cache.TryRemove(oldest.Key, out var removed))
                {
                    Interlocked.Add(ref _estimatedTotalBytes, -removed.EstimatedBytes);
                }
                else
                {
                    break;
                }
            }
        }
    }

    public void Clear()
    {
        Volatile.Write(ref _lookaheadUntil, 0);
        _gpuInflight.CancelAll();
        _inflight.CancelAll();

        _gpuCache.Clear();
        _cache.Clear();
        Interlocked.Exchange(ref _estimatedTotalBytes, 0);
        GpuCacheInvalidated?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_deviceGate)
        {
            _device.DeviceLost -= OnDeviceLost;
        }
        _gpuInflight.CancelAll();
        _inflight.CancelAll();

        _gpuCache.Dispose();
        _diskQueue.Dispose();
        _downloadQueue.Dispose();
        _writeQueue.Dispose();
        _decodeQueue.Dispose();
        _uploadQueue.Dispose();
    }

    private void OnDeviceLost(CanvasDevice sender, object args)
    {
        CanvasDevice lostDevice;
        lock (_deviceGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !ReferenceEquals(sender, _device))
            {
                return;
            }

            Interlocked.Increment(ref _deviceGeneration);
            _gpuCache.Clear();
            lostDevice = _device;
        }

        if (Interlocked.Exchange(ref _deviceRecoveryInProgress, 1) == 0)
        {
            _ = RecoverDeviceAsync(lostDevice);
        }
    }

    private async Task RecoverDeviceAsync(CanvasDevice lostDevice)
    {
        CanvasDevice? recovered = null;
        var rebound = false;
        try
        {
            recovered = CanvasDevice.GetSharedDevice();
            if (ReferenceEquals(recovered, lostDevice) || IsDeviceLost(recovered))
            {
                await Task.Delay(50).ConfigureAwait(false);
                recovered = CanvasDevice.GetSharedDevice();
            }
        }
        catch
        {
            // Win2D normally replaces the weak shared device during the first
            // GetSharedDevice call. Retry once if native recovery is still busy.
            try
            {
                await Task.Delay(50).ConfigureAwait(false);
                recovered = CanvasDevice.GetSharedDevice();
            }
            catch
            {
                recovered = null;
            }
        }

        if (recovered is null || ReferenceEquals(recovered, lostDevice) || IsDeviceLost(recovered))
        {
            try
            {
                // The bool overload is the supported Win2D fallback. It returns a
                // shared software device, so it is not owned or disposed here.
                recovered = CanvasDevice.GetSharedDevice(forceSoftwareRenderer: true);
            }
            catch
            {
                recovered = null;
            }
        }

        try
        {
            if (recovered is not null && !ReferenceEquals(recovered, lostDevice))
            {
                lock (_deviceGate)
                {
                    if (Volatile.Read(ref _disposed) == 0
                        && ReferenceEquals(_device, lostDevice))
                    {
                        lostDevice.DeviceLost -= OnDeviceLost;
                        _device = recovered;
                        _device.DeviceLost += OnDeviceLost;
                        rebound = true;
                    }
                }
            }

            if (!rebound)
            {
                return;
            }

            try
            {
                GpuCacheInvalidated?.Invoke(this, EventArgs.Empty);
            }
            catch
            {
                // A subscriber must not turn Win2D's DeviceLost callback into a UI crash.
            }
        }
        catch
        {
            // DeviceLost is raised from Win2D's native callback. Recovery failure
            // must remain contained; the next native loss can retry acquisition.
        }
        finally
        {
            Volatile.Write(ref _deviceRecoveryInProgress, 0);
        }
    }

    private static bool IsDeviceLost(CanvasDevice device)
    {
        try
        {
            return device.IsDeviceLost();
        }
        catch
        {
            return true;
        }
    }

    private static string EffectiveKey(MediaSession.Scope scope, string key, int decodeWidth)
        => $"{scope.OperationKey}:{decodeWidth}:{key}";

    private static string FormatBitmapWorkKey(string effectiveKey)
        => $"bmp:{effectiveKey}";

    private static string? CacheKey(string? fileIdOrUrl)
    {
        if (string.IsNullOrWhiteSpace(fileIdOrUrl))
        {
            return null;
        }

        var value = fileIdOrUrl.Trim();
        const string marker = "/drive/files/";
        var index = value.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            var rest = value[(index + marker.Length)..].Trim('/');
            return rest.Split('?', '#')[0];
        }

        return value;
    }

    public sealed class CanvasBitmapLease : IDisposable
    {
        private LeasedLruCache<string, CanvasBitmap>.Lease? _lease;

        internal CanvasBitmapLease(LeasedLruCache<string, CanvasBitmap>.Lease lease)
        {
            _lease = lease;
        }

        public bool TryGetBitmap(out CanvasBitmap? bitmap)
        {
            var lease = Volatile.Read(ref _lease);
            if (lease is null)
            {
                bitmap = null;
                return false;
            }

            return lease.TryGetValue(out bitmap);
        }

        public void Dispose() => Interlocked.Exchange(ref _lease, null)?.Dispose();
    }
}
