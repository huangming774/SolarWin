using System.Runtime.CompilerServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.Graphics.DirectX;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace SolarWin.Controls;

/// <summary>
/// Caches DirectComposition <see cref="CompositionDrawingSurface"/> instances keyed weakly
/// by their backing Win2D <see cref="CanvasBitmap"/>.
/// <para>
/// Unlike <c>CanvasImageSource</c> (which must be allocated and flushed synchronously on the
/// UI thread), <see cref="CompositionDrawingSurface"/> can be allocated and drawn off-thread
/// via <see cref="CanvasComposition"/>, keeping the 240Hz UI frame budget (4.16ms) free of
/// synchronous D2D flushes.
/// </para>
/// </summary>
internal sealed class ImageSurfaceCache
{
    [ThreadStatic] private static ImageSurfaceCache? _current;
    internal static ImageSurfaceCache Current => _current ??= new();

    private readonly object _sync = new();
    private readonly ConditionalWeakTable<CanvasBitmap, CompositionDrawingSurface> _surfaces = new();
    private Compositor? _compositor;
    private CanvasDevice? _canvasDevice;
    private CompositionGraphicsDevice? _graphicsDevice;

    internal event EventHandler? Invalidated;

    private ImageSurfaceCache()
    {
        CompositionTarget.SurfaceContentsLost += OnSurfaceContentsLost;
    }

    internal bool TryGetCached(CanvasBitmap bitmap, out CompositionDrawingSurface? surface)
    {
        lock (_sync)
        {
            return _surfaces.TryGetValue(bitmap, out surface);
        }
    }

    /// <summary>
    /// Ensures a <see cref="CompositionDrawingSurface"/> exists for <paramref name="bitmap"/>,
    /// performing GPU surface allocation and D2D blit on a background thread on cache miss.
    /// </summary>
    internal Task<CompositionDrawingSurface> GetOrCreateAsync(
        CanvasBitmap bitmap,
        Compositor compositor,
        CancellationToken cancellationToken)
    {
        if (TryGetCached(bitmap, out var cached) && cached is not null)
        {
            return Task.FromResult(cached);
        }

        var graphicsDevice = EnsureGraphicsDevice(compositor, bitmap.Device);
        return Task.Run(() => CreateAndCacheSurface(bitmap, graphicsDevice), cancellationToken);
    }

    private CompositionGraphicsDevice EnsureGraphicsDevice(Compositor compositor, CanvasDevice device)
    {
        lock (_sync)
        {
            if (_graphicsDevice is not null && ReferenceEquals(_compositor, compositor))
            {
                if (!ReferenceEquals(_canvasDevice, device))
                {
                    CanvasComposition.SetCanvasDevice(_graphicsDevice, device);
                    _canvasDevice = device;
                    _surfaces.Clear();
                }

                return _graphicsDevice;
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
            _surfaces.Clear();
            return _graphicsDevice;
        }
    }

    private CompositionDrawingSurface CreateAndCacheSurface(
        CanvasBitmap bitmap,
        CompositionGraphicsDevice graphicsDevice)
    {
        if (TryGetCached(bitmap, out var existing) && existing is not null)
        {
            return existing;
        }

        var pixels = bitmap.SizeInPixels;
        var width = Math.Max(1u, pixels.Width);
        var height = Math.Max(1u, pixels.Height);

        var surface = graphicsDevice.CreateDrawingSurface(
            new Size(width, height),
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            DirectXAlphaMode.Premultiplied);

        try
        {
            using var drawingSession = CanvasComposition.CreateDrawingSession(surface);
            drawingSession.Clear(Colors.Transparent);
            drawingSession.DrawImage(bitmap, new Rect(0, 0, width, height));
        }
        catch
        {
            surface.Dispose();
            throw;
        }

        lock (_sync)
        {
            if (_surfaces.TryGetValue(bitmap, out var winner) && winner is not null)
            {
                surface.Dispose();
                return winner;
            }

            _surfaces.Add(bitmap, surface);
            return surface;
        }
    }

    private void OnSurfaceContentsLost(object? sender, object args) => ClearAndNotify();

    private void OnRenderingDeviceReplaced(CompositionGraphicsDevice sender, RenderingDeviceReplacedEventArgs args)
        => ClearAndNotify();

    private void ClearAndNotify()
    {
        lock (_sync)
        {
            _surfaces.Clear();
        }

        Invalidated?.Invoke(this, EventArgs.Empty);
    }
}
