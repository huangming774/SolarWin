using System.Collections.Concurrent;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.Graphics.DirectX;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Media;
using SolarWin.Helpers;
using SolarWin.Services;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace SolarWin.Controls;

/// <summary>
/// Per-UI-thread DirectComposition image surface cache.
/// <para>
/// Decoded pixels are uploaded via a transient <see cref="CanvasBitmap"/> into one leased
/// <see cref="CompositionDrawingSurface"/> and the transient bitmap is disposed immediately so
/// only the display surface remains resident in this 128 MiB <see cref="LeasedLruCache{TKey, TValue}"/>
/// budget (configured alongside <see cref="DysonFileImageLoader"/>'s 48 MiB lightbox bitmap cache).
/// </para>
/// <para>
/// Supports higher-resolution tier reuse (an already-cached larger surface satisfies smaller requests
/// with zero extra download/decode), in-flight request deduplication with dynamic priority promotion,
/// and priority-ordered off-thread decoding via <see cref="DysonFileImageLoader"/>.
/// </para>
/// </summary>
internal sealed class ImageSurfaceCache
{
    private const long MaxSurfaceCacheBytes = 128L * 1024 * 1024;

    [ThreadStatic] private static ImageSurfaceCache? _current;
    internal static ImageSurfaceCache ForCurrentThread(DysonFileImageLoader loader) => _current ??= new(loader);

    private readonly DysonFileImageLoader _loader;
    private readonly object _deviceSync = new();
    private readonly LeasedLruCache<string, CachedCompositionSurface> _cache =
        new(MaxSurfaceCacheBytes, StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SurfaceLoadOp> _inflight =
        new(StringComparer.OrdinalIgnoreCase);

    private Compositor? _compositor;
    private CanvasDevice? _canvasDevice;
    private CompositionGraphicsDevice? _graphicsDevice;
    private long _graphicsGeneration;

    internal event EventHandler? Invalidated;

    private ImageSurfaceCache(DysonFileImageLoader loader)
    {
        _loader = loader;
        _loader.GpuCacheInvalidated += OnLoaderInvalidated;
        CompositionTarget.SurfaceContentsLost += OnSurfaceContentsLost;
    }

    internal bool TryAcquireCached(
        string? fileIdOrUrl,
        int decodeWidth,
        out SurfaceLease? lease)
    {
        lease = null;
        if (decodeWidth <= 0 || !_loader.TryBuildSurfaceKey(fileIdOrUrl, out var scope, out var key))
        {
            return false;
        }

        lease = AcquireOrHigherTier(scope, key, decodeWidth);
        return lease is not null;
    }

    internal async Task<SurfaceLease?> LoadSurfaceAsync(
        string? fileIdOrUrl,
        int decodeWidth,
        Compositor compositor,
        WorkPriority priority,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (decodeWidth <= 0 || !_loader.TryBuildSurfaceKey(fileIdOrUrl, out var scope, out var key))
        {
            return null;
        }

        if (AcquireOrHigherTier(scope, key, decodeWidth) is { } cached)
        {
            return cached;
        }

        var effectiveKey = FormatKey(scope, key, decodeWidth);
        var workKey = FormatWorkKey(effectiveKey);
        using var scopedCancel = _loader.LinkScopeCancellation(scope, cancellationToken);
        var op = _inflight.GetOrAdd(effectiveKey, _ => new SurfaceLoadOp());
        op.AddWaiter();
        try
        {
            var (task, startedByCaller) = op.GetOrStart(
                () => RunSurfaceLoadAsync(op, key, effectiveKey, workKey, scope, decodeWidth, compositor, priority));
            if (!startedByCaller)
            {
                _loader.TryPromoteDecode(workKey, priority);
            }

            var loaded = await task
                .WaitAsync(scopedCancel.Token)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return loaded ? AcquireExact(scope, effectiveKey) : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_loader.IsScopeCurrent(scope))
        {
            return null;
        }
        finally
        {
            op.ReleaseWaiter();
        }
    }

    internal bool TryPromoteLoad(string? fileIdOrUrl, int decodeWidth, WorkPriority priority)
    {
        if (decodeWidth <= 0 || !_loader.TryBuildSurfaceKey(fileIdOrUrl, out var scope, out var key))
        {
            return false;
        }

        var effectiveKey = FormatKey(scope, key, decodeWidth);
        return _loader.TryPromoteDecode(FormatWorkKey(effectiveKey), priority);
    }

    private SurfaceLease? AcquireOrHigherTier(
        MediaSession.Scope scope,
        string key,
        int decodeWidth)
    {
        Span<int> tiers = stackalloc int[ImageDecodePolicy.StandardBuckets.Length + 1];
        ImageDecodePolicy.GetLookupTiers(decodeWidth, tiers, out var count);
        for (var i = 0; i < count; i++)
        {
            if (AcquireExact(scope, FormatKey(scope, key, tiers[i])) is { } lease)
            {
                return lease;
            }
        }

        return null;
    }

    private SurfaceLease? AcquireExact(MediaSession.Scope scope, string effectiveKey)
    {
        if (!_cache.TryAcquire(effectiveKey, out var inner) || inner is null)
        {
            return null;
        }

        if (_loader.IsScopeCurrent(scope))
        {
            return new SurfaceLease(inner);
        }

        inner.Dispose();
        return null;
    }

    private async Task<bool> RunSurfaceLoadAsync(
        SurfaceLoadOp op,
        string key,
        string effectiveKey,
        string workKey,
        MediaSession.Scope scope,
        int decodeWidth,
        Compositor compositor,
        WorkPriority priority)
    {
        try
        {
            if (_cache.TryAcquire(effectiveKey, out var existing) && existing is not null)
            {
                existing.Dispose();
                return true;
            }

            using var decoded = await _loader
                .DecodeSoftwareBitmapAsync(key, scope, decodeWidth, priority, op.Token, workKey)
                .ConfigureAwait(false);
            if (decoded is null)
            {
                return false;
            }

            op.Token.ThrowIfCancellationRequested();
            if (!_loader.IsScopeCurrent(scope)
                || !_loader.IsDeviceGenerationCurrent(decoded.UploadDevice, decoded.DeviceGeneration))
            {
                return false;
            }

            var (graphicsDevice, graphicsGen) = EnsureGraphicsDevice(compositor, decoded.UploadDevice);
            var surface = CreateSurfaceDirectly(decoded, graphicsDevice);
            var entry = new CachedCompositionSurface(
                surface,
                new BitmapSize { Width = decoded.Width, Height = decoded.Height },
                decodeWidth);

            try
            {
                if (Volatile.Read(ref _graphicsGeneration) != graphicsGen
                    || !_loader.IsScopeCurrent(scope)
                    || !_loader.IsDeviceGenerationCurrent(decoded.UploadDevice, decoded.DeviceGeneration))
                {
                    entry.Dispose();
                    return false;
                }

                var estimatedBytes = Math.Max(1L, (long)decoded.Width * decoded.Height * 4);
                var cacheLease = _cache.AddOrAcquire(effectiveKey, entry, estimatedBytes);
                if (cacheLease is null)
                {
                    return false;
                }

                cacheLease.Dispose();
                return true;
            }
            catch
            {
                entry.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Win2D] Direct surface load failed: {ex.Message}");
            return false;
        }
        finally
        {
            op.MarkCompleted();
            if (_inflight.TryGetValue(effectiveKey, out var current) && ReferenceEquals(current, op))
            {
                _inflight.TryRemove(effectiveKey, out _);
            }
        }
    }

    private static CompositionDrawingSurface CreateSurfaceDirectly(
        DysonFileImageLoader.DecodedSoftwareFrame decoded,
        CompositionGraphicsDevice graphicsDevice)
    {
        var width = Math.Max(1u, decoded.Width);
        var height = Math.Max(1u, decoded.Height);

        var surface = graphicsDevice.CreateDrawingSurface(
            new Size(width, height),
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            DirectXAlphaMode.Premultiplied);

        try
        {
            // Transient upload bitmap is disposed immediately after blitting into the DComp surface,
            // leaving only a single GPU resource resident in VRAM.
            using var transientBitmap = CanvasBitmap.CreateFromSoftwareBitmap(decoded.UploadDevice, decoded.Bitmap);
            using var drawingSession = CanvasComposition.CreateDrawingSession(surface);
            drawingSession.Clear(Colors.Transparent);
            drawingSession.DrawImage(transientBitmap, new Rect(0, 0, width, height));
        }
        catch
        {
            surface.Dispose();
            throw;
        }

        return surface;
    }

    private (CompositionGraphicsDevice Device, long Generation) EnsureGraphicsDevice(
        Compositor compositor,
        CanvasDevice device)
    {
        lock (_deviceSync)
        {
            if (_graphicsDevice is not null && ReferenceEquals(_compositor, compositor))
            {
                if (!ReferenceEquals(_canvasDevice, device))
                {
                    CanvasComposition.SetCanvasDevice(_graphicsDevice, device);
                    _canvasDevice = device;
                    var gen = Interlocked.Increment(ref _graphicsGeneration);
                    _cache.Clear();
                    return (_graphicsDevice, gen);
                }

                return (_graphicsDevice, Volatile.Read(ref _graphicsGeneration));
            }

            if (_graphicsDevice is not null)
            {
                _graphicsDevice.RenderingDeviceReplaced -= OnRenderingDeviceReplaced;
                _graphicsDevice.Dispose();
                _graphicsDevice = null;
            }

            _compositor = compositor;
            _canvasDevice = device;
            _graphicsDevice = CanvasComposition.CreateCompositionGraphicsDevice(compositor, device);
            _graphicsDevice.RenderingDeviceReplaced += OnRenderingDeviceReplaced;
            var nextGen = Interlocked.Increment(ref _graphicsGeneration);
            _cache.Clear();
            return (_graphicsDevice, nextGen);
        }
    }

    private void OnLoaderInvalidated(object? sender, EventArgs args) => ClearAndNotify();

    private void OnSurfaceContentsLost(object? sender, object args) => ClearAndNotify();

    private void OnRenderingDeviceReplaced(CompositionGraphicsDevice sender, RenderingDeviceReplacedEventArgs args)
        => ClearAndNotify();

    private void ClearAndNotify()
    {
        Interlocked.Increment(ref _graphicsGeneration);
        foreach (var op in _inflight.Values)
        {
            op.Cancel();
        }

        _cache.Clear();
        Invalidated?.Invoke(this, EventArgs.Empty);
    }

    private static string FormatKey(MediaSession.Scope scope, string key, int decodeWidth)
        => $"{scope.OperationKey}:{decodeWidth}:{key}";

    private static string FormatWorkKey(string effectiveKey)
        => $"surf:{effectiveKey}";

    internal sealed class CachedCompositionSurface(
        CompositionDrawingSurface surface,
        BitmapSize pixels,
        int tierWidth) : IDisposable
    {
        private int _disposed;

        public CompositionDrawingSurface Surface { get; } = surface;
        public BitmapSize Pixels { get; } = pixels;
        public int TierWidth { get; } = tierWidth;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { Surface.Dispose(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Win2D] Surface dispose: {ex.Message}"); }
            }
        }
    }

    internal sealed class SurfaceLease(LeasedLruCache<string, CachedCompositionSurface>.Lease inner) : IDisposable
    {
        private LeasedLruCache<string, CachedCompositionSurface>.Lease? _inner = inner;

        public bool TryGetSurface(out CompositionDrawingSurface? surface, out BitmapSize pixels)
            => TryGetSurface(out surface, out pixels, out _);

        public bool TryGetSurface(out CompositionDrawingSurface? surface, out BitmapSize pixels, out int tierWidth)
        {
            var lease = Volatile.Read(ref _inner);
            if (lease is not null && lease.TryGetValue(out var entry) && entry is not null)
            {
                surface = entry.Surface;
                pixels = entry.Pixels;
                tierWidth = entry.TierWidth;
                return true;
            }

            surface = null;
            pixels = default;
            tierWidth = 0;
            return false;
        }

        public void Dispose() => Interlocked.Exchange(ref _inner, null)?.Dispose();
    }

    private sealed class SurfaceLoadOp : IDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cts = new();
        private Task<bool>? _task;
        private int _waiters;
        private int _completed;
        private int _disposed;

        public CancellationToken Token => _cts.Token;

        public void AddWaiter() => Interlocked.Increment(ref _waiters);

        public (Task<bool> Task, bool StartedByCaller) GetOrStart(Func<Task<bool>> start)
        {
            lock (_gate)
            {
                if (_task is not null)
                {
                    return (_task, false);
                }

                _task = start();
                return (_task, true);
            }
        }

        public void ReleaseWaiter()
        {
            if (Interlocked.Decrement(ref _waiters) == 0)
            {
                if (Volatile.Read(ref _completed) == 0) Cancel();
                else Dispose();
            }
        }

        public void MarkCompleted()
        {
            Volatile.Write(ref _completed, 1);
            if (Volatile.Read(ref _waiters) == 0) Dispose();
        }

        public void Cancel()
        {
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) _cts.Dispose();
        }
    }
}
