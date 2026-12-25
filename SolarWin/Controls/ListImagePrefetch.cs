using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using SolarWin.Helpers;
using SolarWin.ViewModels;

namespace SolarWin.Controls;

/// <summary>Warm existing shared surfaces without realizing XAML containers or pinning leases.</summary>
internal sealed class ListImagePrefetch
{
    private readonly ListView _list;
    private readonly ImageSurfaceCache _cache;
    private readonly DysonFileImageLoader _loader;
    private readonly IReadOnlyList<object> _items;
    private long _nextSample;
    private readonly ScrollPrediction _prediction = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int), byte> _pending = new();
    private ScrollViewer? _scroll;
    private Microsoft.UI.Composition.Compositor? _compositor;
    private CancellationTokenSource? _direction;

    internal ListImagePrefetch(ListView list, IReadOnlyList<object> items, DysonFileImageLoader loader)
    {
        _list = list;
        _items = items;
        _loader = loader;
        _cache = ImageSurfaceCache.ForCurrentThread(loader);
        list.Loaded += OnLoaded;
        list.Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        _compositor ??= ElementCompositionPreview.GetElementVisual(_list).Compositor;
        if (_scroll is not null || FindScroller(_list) is not { } viewer) return;
        _scroll = viewer;
        _prediction.Reset(viewer.VerticalOffset, Environment.TickCount64);
        viewer.ViewChanged += OnScroll;
    }

    private static ScrollViewer? FindScroller(DependencyObject parent)
    {
        if (parent is ScrollViewer viewer) return viewer;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindScroller(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
        return null;
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (_scroll is not null) _scroll.ViewChanged -= OnScroll;
        _scroll = null;
        Cancel();
    }

    private void Cancel()
    {
        var previous = _direction;
        _direction = null;
        _pending.Clear();
        previous?.Cancel();
        previous?.Dispose();
    }

    private void OnScroll(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        // Avoid native panel/index queries on every composited scroll tick.
        var now = Environment.TickCount64;
        if (_scroll is null || now < _nextSample) return;
        _nextSample = now + 48;
        if (!_loader.NeedsScrollLookahead)
        {
            if (_direction is not null) Cancel();
            return;
        }
        if (_list.ItemsPanelRoot is not ItemsStackPanel panel) return;
        int first = panel.FirstVisibleIndex, last = panel.LastVisibleIndex;
        var (step, rows, cancel) = _prediction.Sample(_scroll.VerticalOffset, _scroll.ViewportHeight,
            first, last, now);
        if (cancel) Cancel();
        if (rows == 0) return;

        var edge = step > 0 ? last : first;
        var scale = _list.XamlRoot?.RasterizationScale ?? 1;
        var budget = (rows == 1 ? 2 : 4) - _pending.Count;
        for (var i = 1; i <= rows && budget > 0; i++)
        {
            var index = edge + i * step;
            if ((uint)index >= (uint)_items.Count) break;
            var item = _items[index];
            if (item is PostItemViewModel post)
            {
                if (post.HasSingleImage)
                    Warm(post.FirstImageUrl, ImageDecodePolicy.ResolveDecodeWidth(640,
                        Math.Min(640, 360 * post.FirstImageAspectRatio), scale), ref budget);
                else if (post.HasMultipleImages)
                    foreach (var image in post.PreviewImages)
                    {
                        Warm(image.ThumbnailUrl, 480, ref budget);
                        if (budget <= 0) break;
                    }
                if (post.HasStickers)
                    foreach (var sticker in post.Stickers)
                    {
                        Warm(sticker.FileId, ImageDecodePolicy.ResolveDecodeWidth(256, sticker.MaxSide, scale), ref budget);
                        if (budget <= 0) break;
                    }
                if (post.HasForwardedStickers)
                    foreach (var sticker in post.ForwardedStickers)
                    {
                        Warm(sticker.FileId, ImageDecodePolicy.ResolveDecodeWidth(256, sticker.MaxSide, scale), ref budget);
                        if (budget <= 0) break;
                    }
                Warm(post.AvatarUrl, 96, ref budget);
            }
            else if (item is MessageItemViewModel message)
            {
                if (message.HasImages)
                    foreach (var file in message.Attachments)
                        if (file.IsImage) Warm(file.ImageSourceKey, ImageDecodePolicy.ResolveDecodeWidth(640,
                            Math.Min(280, 240 * file.ImageAspectRatio), scale), ref budget);
                if (message.HasStickers)
                    foreach (var sticker in message.Stickers)
                        Warm(sticker.FileId, ImageDecodePolicy.ResolveDecodeWidth(256, sticker.MaxSide, scale), ref budget);
                if (message.ShowSenderName) Warm(message.AvatarUrl, 96, ref budget);
            }
        }
    }

    private void Warm(string? source, int width, ref int budget)
    {
        if (budget <= 0 || string.IsNullOrWhiteSpace(source) || _compositor is null) return;
        // Skip already-cached surfaces without allocating an async state machine.
        if (_cache.TryAcquireCached(source, width, out var cached, out var request))
        {
            cached?.Dispose();
            return;
        }
        if (request is null || !_pending.TryAdd((source, width), 0)) return;
        _direction ??= new CancellationTokenSource();
        if (!WarmAsync(source, width, request, _compositor, _direction).IsCompleted) budget--;
    }

    private async Task WarmAsync(string source, int width, ImageSurfaceCache.SurfaceKey? request,
        Microsoft.UI.Composition.Compositor compositor, CancellationTokenSource direction)
    {
        try
        {
            using var lease = await _cache.LoadMissingAsync(request, compositor, WorkPriority.Low, direction.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Prefetch] {ex.Message}"); }
        finally
        {
            if (ReferenceEquals(direction, _direction)) _pending.TryRemove((source, width), out _);
        }
    }
}
