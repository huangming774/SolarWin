using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SolarWin.ViewModels;
using Windows.Foundation;

namespace SolarWin.Controls;

/// <summary>Restore a variable-height feed by first visible post and its offset, after layout.</summary>
internal sealed class PostFeedViewport
{
    private readonly ListView _list;
    private readonly IReadOnlyList<PostItemViewModel> _rows;
    private PostFeedAnchor? _pending;
    private int _version;

    internal PostFeedViewport(ListView list, IReadOnlyList<PostItemViewModel> rows)
    {
        _list = list;
        _rows = rows;
        list.Loaded += (_, _) =>
        {
            if (_pending is { } anchor) Restore(anchor);
        };
    }

    private ScrollViewer? FindViewer()
    {
        for (DependencyObject? p = _list.ItemsPanelRoot; p is not null && p != _list; p = VisualTreeHelper.GetParent(p))
            if (p is ScrollViewer viewer) return viewer;
        return null;
    }

    internal PostFeedAnchor Capture()
    {
        if (_pending.HasValue) return _pending.Value;
        if (_list.ItemsPanelRoot is not ItemsStackPanel panel || FindViewer() is not { } viewer ||
            viewer.VerticalOffset < 1) return default;
        var index = panel.FirstVisibleIndex;
        if ((uint)index >= (uint)_rows.Count || _list.ContainerFromIndex(index) is not UIElement container)
            return new PostFeedAnchor(Guid.Empty, 0, viewer.VerticalOffset);

        var top = container.TransformToVisual(viewer).TransformPoint(new Point()).Y;
        return new PostFeedAnchor(_rows[index].Id, top, viewer.VerticalOffset);
    }

    internal void Cancel()
    {
        _version++;
        _pending = null;
        _list.LayoutUpdated -= OnArranged;
    }

    internal void Restore(PostFeedAnchor anchor)
    {
        Cancel();
        _pending = anchor;
        if (!_list.IsLoaded) return;
        var version = _version;
        if (!_list.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (version != _version || !_list.IsLoaded) return;
            var index = IndexOf(anchor.Id);
            if (index >= 0 && _list.ContainerFromIndex(index) is null)
            {
                _list.LayoutUpdated += OnArranged;
                _list.ScrollIntoView(_rows[index], ScrollIntoViewAlignment.Leading);
                return;
            }
            ApplyOffset(anchor, index);
        })) Cancel();
    }

    private int IndexOf(Guid id)
    {
        if (id != Guid.Empty)
            for (var i = 0; i < _rows.Count; i++)
                if (_rows[i].Id == id) return i;
        return -1;
    }

    private void OnArranged(object? sender, object args)
    {
        _list.LayoutUpdated -= OnArranged;
        if (_pending is not { } anchor) return;
        var version = _version;
        if (!_list.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (version == _version && _list.IsLoaded) ApplyOffset(anchor, IndexOf(anchor.Id));
        })) Cancel();
    }

    private void ApplyOffset(PostFeedAnchor anchor, int index)
    {
        _pending = null;
        if (FindViewer() is not { } viewer) return;
        var offset = anchor.Offset;
        if (index >= 0 && _list.ContainerFromIndex(index) is UIElement container)
        {
            var top = container.TransformToVisual(viewer).TransformPoint(new Point()).Y;
            offset = viewer.VerticalOffset + top - anchor.Top;
        }
        if (Math.Abs(offset - viewer.VerticalOffset) > 0.5)
            viewer.ChangeView(null, Math.Clamp(offset, 0, viewer.ScrollableHeight), null, true);
    }
}
