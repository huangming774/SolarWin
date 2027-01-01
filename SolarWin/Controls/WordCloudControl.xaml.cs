using System.Collections.Specialized;
using System.Numerics;
using System.Windows.Input;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SolarWin.Helpers;
using SolarWin.Models.Analytics;
using Windows.Foundation;
using Windows.UI;

namespace SolarWin.Controls;

/// <summary>
/// Single-layer Win2D GPU word cloud renderer (DirectWrite text layouts + GPU draw pass).
/// Replaces ~100 XAML Button controls with one CanvasControl and direct bounding-box hit-testing.
/// </summary>
public sealed partial class WordCloudControl : UserControl
{
    private readonly DispatcherTimer _resizeDebounce;
    private readonly List<WordCloudItem> _items = [];
    private readonly List<RenderedWord> _rendered = [];
    // Structure-of-Arrays (SoA) bounds for SIMD Vector<float> pointer hit-testing.
    private float[] _hitLefts = [];
    private float[] _hitTops = [];
    private float[] _hitRights = [];
    private float[] _hitBottoms = [];
    private INotifyCollectionChanged? _observableItems;
    private CanvasDevice? _layoutDevice;
    private double _lastRequestedWidth;
    private double _lastRequestedHeight;
    private bool _isLoaded;
    private bool _layoutsDirty = true;
    private int _hoverIndex = -1;

    public WordCloudControl()
    {
        InitializeComponent();
        _resizeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        ActualThemeChanged += (_, _) =>
        {
            _layoutsDirty = true;
            CloudCanvas?.Invalidate();
        };
        Loaded += Control_OnLoaded;
        Unloaded += Control_OnUnloaded;
    }

    public event EventHandler<WordCloudSizeChangedEventArgs>? RelayoutRequested;

    public IEnumerable<WordCloudItem>? ItemsSource
    {
        get => (IEnumerable<WordCloudItem>?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource),
        typeof(IEnumerable<WordCloudItem>),
        typeof(WordCloudControl),
        new PropertyMetadata(null, OnItemsSourceChanged));

    public ICommand? WordClickCommand
    {
        get => (ICommand?)GetValue(WordClickCommandProperty);
        set => SetValue(WordClickCommandProperty, value);
    }

    public static readonly DependencyProperty WordClickCommandProperty = DependencyProperty.Register(
        nameof(WordClickCommand),
        typeof(ICommand),
        typeof(WordCloudControl),
        new PropertyMetadata(null));

    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (WordCloudControl)d;
        control.DetachCollection();
        control.AttachCollection(e.NewValue as IEnumerable<WordCloudItem>);
        control.RefreshItems();
    }

    private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => RefreshItems();

    private void Root_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isLoaded || e.NewSize.Width < 80 || e.NewSize.Height < 60) return;
        if (Math.Abs(e.NewSize.Width - _lastRequestedWidth) < 8
            && Math.Abs(e.NewSize.Height - _lastRequestedHeight) < 8) return;
        _resizeDebounce.Stop();
        _resizeDebounce.Start();
    }

    private void ResizeDebounce_OnTick(object? sender, object e)
    {
        _resizeDebounce.Stop();
        if (!_isLoaded || ActualWidth < 80 || ActualHeight < 60) return;
        if (Math.Abs(ActualWidth - _lastRequestedWidth) < 8
            && Math.Abs(ActualHeight - _lastRequestedHeight) < 8) return;
        _lastRequestedWidth = ActualWidth;
        _lastRequestedHeight = ActualHeight;
        RelayoutRequested?.Invoke(this, new WordCloudSizeChangedEventArgs(ActualWidth, ActualHeight));
    }

    private void Control_OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        _resizeDebounce.Tick -= ResizeDebounce_OnTick;
        _resizeDebounce.Tick += ResizeDebounce_OnTick;
        if (CloudCanvas is not null)
        {
            CloudCanvas.CreateResources -= CloudCanvas_OnCreateResources;
            CloudCanvas.CreateResources += CloudCanvas_OnCreateResources;
        }

        AttachCollection(ItemsSource);
        RefreshItems();
    }

    private void Control_OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _resizeDebounce.Stop();
        _resizeDebounce.Tick -= ResizeDebounce_OnTick;
        if (CloudCanvas is not null)
        {
            CloudCanvas.CreateResources -= CloudCanvas_OnCreateResources;
        }

        DetachCollection();
        ClearHover();
        _layoutDevice = null;
        DisposeRenderedLayouts();
    }

    private void CloudCanvas_OnCreateResources(CanvasControl sender, Microsoft.Graphics.Canvas.UI.CanvasCreateResourcesEventArgs args)
    {
        _layoutsDirty = true;
        _layoutDevice = null;
        DisposeRenderedLayouts();
    }

    private void RefreshItems()
    {
        _items.Clear();
        if (ItemsSource is not null)
        {
            _items.AddRange(ItemsSource);
        }

        _hoverIndex = -1;
        _layoutsDirty = true;
        CloudCanvas?.Invalidate();
    }

    private void EnsureRenderedLayouts(ICanvasResourceCreator resourceCreator)
    {
        var currentDevice = resourceCreator.Device;
        if (!_layoutsDirty && ReferenceEquals(_layoutDevice, currentDevice)) return;
        _layoutsDirty = false;
        _layoutDevice = currentDevice;
        DisposeRenderedLayouts();

        foreach (var item in _items)
        {
            if (string.IsNullOrWhiteSpace(item.Word)) continue;

            using var format = new CanvasTextFormat
            {
                FontSize = (float)Math.Clamp(item.FontSize, 8, 96),
                FontWeight = item.FontSize >= 34 ? FontWeights.SemiBold : FontWeights.Normal,
                WordWrapping = CanvasWordWrapping.NoWrap,
            };

            var layout = new CanvasTextLayout(resourceCreator, item.Word, format, 4096f, 512f);
            var textBounds = layout.LayoutBounds;
            var w = Math.Max(4.0, textBounds.Width);
            var h = Math.Max(4.0, textBounds.Height);
            var rotated = Math.Abs(item.Rotation - 90.0) < 0.5;
            var hitRect = rotated
                ? new Rect(item.X, item.Y, h + 4, w + 4)
                : new Rect(item.X, item.Y, w + 4, h + 4);

            _rendered.Add(new RenderedWord(
                item,
                layout,
                hitRect,
                ResolveColor(item.ColorKey),
                rotated,
                (float)h));
        }

        SyncHitTestBuffers();
    }

    private void SyncHitTestBuffers()
    {
        var count = _rendered.Count;
        if (_hitLefts.Length < count)
        {
            _hitLefts = new float[count];
            _hitTops = new float[count];
            _hitRights = new float[count];
            _hitBottoms = new float[count];
        }

        for (var i = 0; i < count; i++)
        {
            var bounds = _rendered[i].Bounds;
            _hitLefts[i] = (float)bounds.X;
            _hitTops[i] = (float)bounds.Y;
            _hitRights[i] = (float)(bounds.X + bounds.Width);
            _hitBottoms[i] = (float)(bounds.Y + bounds.Height);
        }
    }

    private void CloudCanvas_OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        try
        {
            EnsureRenderedLayouts(sender);
            var ds = args.DrawingSession;
            var dark = ActualTheme == ElementTheme.Dark
                       || (ActualTheme == ElementTheme.Default
                           && Application.Current.RequestedTheme == ApplicationTheme.Dark);
            var hoverBg = dark ? Color.FromArgb(44, 255, 255, 255) : Color.FromArgb(28, 0, 0, 0);

            for (var i = 0; i < _rendered.Count; i++)
            {
                var entry = _rendered[i];
                if (i == _hoverIndex)
                {
                    ds.FillRoundedRectangle(
                        (float)(entry.Bounds.X - 3),
                        (float)(entry.Bounds.Y - 2),
                        (float)(entry.Bounds.Width + 6),
                        (float)(entry.Bounds.Height + 4),
                        6f,
                        6f,
                        hoverBg);
                }

                if (entry.IsRotated)
                {
                    var prevTransform = ds.Transform;
                    // Rotate 90° clockwise around origin, then shift into the laid-out bounding box.
                    ds.Transform = Matrix3x2.CreateRotation(MathF.PI * 0.5f)
                        * Matrix3x2.CreateTranslation((float)entry.Item.X + entry.TextHeight + 2f, (float)entry.Item.Y + 2f)
                        * prevTransform;
                    ds.DrawTextLayout(entry.Layout, 0f, 0f, entry.Color);
                    ds.Transform = prevTransform;
                }
                else
                {
                    ds.DrawTextLayout(entry.Layout, (float)entry.Item.X + 2f, (float)entry.Item.Y + 1f, entry.Color);
                }
            }
        }
        catch (Exception ex)
        {
            _layoutsDirty = true;
            _layoutDevice = null;
            DisposeRenderedLayouts();

            try
            {
                var device = sender.Device;
                if (device is not null && (device.IsDeviceLost(ex.HResult) || device.IsDeviceLost()))
                {
                    device.RaiseDeviceLost();
                    return;
                }
            }
            catch
            {
                // Device teardown race during recovery.
            }

            if (ex is System.Runtime.InteropServices.COMException)
            {
                sender.Invalidate();
                return;
            }

            throw;
        }
    }

    private void CloudCanvas_OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(CloudCanvas).Position;
        var hit = HitTest(pos);
        if (hit == _hoverIndex) return;

        _hoverIndex = hit;
        if (hit >= 0)
        {
            var item = _rendered[hit].Item;
            ToolTipService.SetToolTip(CloudCanvas, $"{item.Word}：{item.Count} 次");
        }
        else
        {
            ToolTipService.SetToolTip(CloudCanvas, null);
        }

        CloudCanvas.Invalidate();
    }

    private void CloudCanvas_OnPointerExited(object sender, PointerRoutedEventArgs e)
        => ClearHover();

    private void CloudCanvas_OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(CloudCanvas).Position;
        var hit = HitTest(pos);
        if (hit < 0) return;

        var item = _rendered[hit].Item;
        if (WordClickCommand is { } command && command.CanExecute(item))
        {
            command.Execute(item);
        }
    }

    private int HitTest(Point point)
        => SimdBoxHitTest.FindTopmostContaining(
            (float)point.X,
            (float)point.Y,
            _hitLefts,
            _hitTops,
            _hitRights,
            _hitBottoms,
            _rendered.Count);

    private void ClearHover()
    {
        if (_hoverIndex < 0) return;

        _hoverIndex = -1;
        ToolTipService.SetToolTip(CloudCanvas, null);
        CloudCanvas?.Invalidate();
    }

    private void DisposeRenderedLayouts()
    {
        foreach (var entry in _rendered)
        {
            entry.Layout.Dispose();
        }

        _rendered.Clear();
    }

    private void DetachCollection()
    {
        if (_observableItems is not null)
        {
            _observableItems.CollectionChanged -= Items_CollectionChanged;
            _observableItems = null;
        }
    }

    private void AttachCollection(IEnumerable<WordCloudItem>? items)
    {
        if (!_isLoaded || _observableItems is not null || items is not INotifyCollectionChanged observable) return;
        _observableItems = observable;
        observable.CollectionChanged += Items_CollectionChanged;
    }

    private Color ResolveColor(string key)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var resource)
                && resource is SolidColorBrush brush)
            {
                return brush.Color;
            }
        }
        catch
        {
            // fall back below
        }

        var dark = ActualTheme == ElementTheme.Dark
                   || (ActualTheme == ElementTheme.Default
                       && Application.Current.RequestedTheme == ApplicationTheme.Dark);
        return key switch
        {
            "SystemFillColorSuccessBrush" => dark ? Color.FromArgb(255, 70, 210, 150) : Color.FromArgb(255, 16, 130, 95),
            "SystemFillColorCautionBrush" => dark ? Color.FromArgb(250, 250, 190, 70) : Color.FromArgb(255, 180, 105, 0),
            "SystemFillColorCriticalBrush" => dark ? Color.FromArgb(255, 255, 110, 105) : Color.FromArgb(255, 190, 45, 45),
            "AccentTextFillColorPrimaryBrush" => dark ? Color.FromArgb(255, 105, 165, 255) : Color.FromArgb(255, 38, 95, 205),
            _ => dark ? Color.FromArgb(255, 235, 235, 235) : Color.FromArgb(255, 45, 45, 45),
        };
    }

    private readonly record struct RenderedWord(
        WordCloudItem Item,
        CanvasTextLayout Layout,
        Rect Bounds,
        Color Color,
        bool IsRotated,
        float TextHeight);
}

public sealed class WordCloudSizeChangedEventArgs(double width, double height) : EventArgs
{
    public double Width { get; } = width;
    public double Height { get; } = height;
}
