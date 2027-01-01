using System.Collections.Specialized;
using System.Windows.Input;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SolarWin.Models.Analytics;
using Windows.Foundation;
using Windows.UI;

namespace SolarWin.Controls;

/// <summary>
/// Single-layer Win2D GPU activity heatmap (7×24). Replaces ~200 XAML Button/TextBlock
/// elements with one Direct2D draw pass and O(1) pointer coordinate hit-testing.
/// </summary>
public sealed partial class ActivityHeatmapControl : UserControl
{
    private const float LabelColumnWidth = 66f;
    private const float HeaderRowHeight = 24f;
    private const float CellPitchX = 33f;
    private const float CellPitchY = 35f;
    private const float CellSize = 28f;
    private const float CellMargin = 2f;
    private const float CellCornerRadius = 5f;

    private static readonly string[] DayLabels =
        ["星期一", "星期二", "星期三", "星期四", "星期五", "星期六", "星期日"];

    private static readonly string[] HourLabels =
        Enumerable.Range(0, 24).Select(static h => h.ToString("00")).ToArray();

    private static readonly ActivityHeatmapCell[,] EmptyCells = CreateEmptyCells();

    private readonly ActivityHeatmapCell[,] _cells = new ActivityHeatmapCell[7, 24];
    private readonly CanvasTextFormat _hourTextFormat = new()
    {
        FontSize = 11f,
        HorizontalAlignment = CanvasHorizontalAlignment.Center,
        VerticalAlignment = CanvasVerticalAlignment.Center,
    };

    private readonly CanvasTextFormat _dayTextFormat = new()
    {
        FontSize = 12f,
        HorizontalAlignment = CanvasHorizontalAlignment.Left,
        VerticalAlignment = CanvasVerticalAlignment.Center,
    };

    private INotifyCollectionChanged? _observableItems;
    private bool _isLoaded;
    private int _hoverDay = -1;
    private int _hoverHour = -1;

    public ActivityHeatmapControl()
    {
        InitializeComponent();
        InitializeEmptyCells();

        ActualThemeChanged += (_, _) => HeatmapCanvas?.Invalidate();
        Loaded += (_, _) =>
        {
            _isLoaded = true;
            AttachCollection(ItemsSource);
            RebuildData();
        };
        Unloaded += (_, _) =>
        {
            _isLoaded = false;
            DetachCollection();
            ClearHover();
        };
    }

    public IEnumerable<ActivityHeatmapCell>? ItemsSource
    {
        get => (IEnumerable<ActivityHeatmapCell>?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource),
        typeof(IEnumerable<ActivityHeatmapCell>),
        typeof(ActivityHeatmapControl),
        new PropertyMetadata(null, OnItemsSourceChanged));

    public ICommand? CellClickCommand
    {
        get => (ICommand?)GetValue(CellClickCommandProperty);
        set => SetValue(CellClickCommandProperty, value);
    }

    public static readonly DependencyProperty CellClickCommandProperty = DependencyProperty.Register(
        nameof(CellClickCommand),
        typeof(ICommand),
        typeof(ActivityHeatmapControl),
        new PropertyMetadata(null));

    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (ActivityHeatmapControl)d;
        control.DetachCollection();
        if (control._isLoaded)
        {
            control.AttachCollection(e.NewValue as IEnumerable<ActivityHeatmapCell>);
        }

        control.RebuildData();
    }

    private void AttachCollection(IEnumerable<ActivityHeatmapCell>? items)
    {
        DetachCollection();
        if (items is INotifyCollectionChanged observable)
        {
            _observableItems = observable;
            observable.CollectionChanged += Items_CollectionChanged;
        }
    }

    private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => RebuildData();

    private void DetachCollection()
    {
        if (_observableItems is not null)
        {
            _observableItems.CollectionChanged -= Items_CollectionChanged;
            _observableItems = null;
        }
    }

    private static ActivityHeatmapCell[,] CreateEmptyCells()
    {
        var cells = new ActivityHeatmapCell[7, 24];
        for (var day = 0; day < 7; day++)
        {
            for (var hour = 0; hour < 24; hour++)
            {
                cells[day, hour] = new ActivityHeatmapCell
                {
                    DayOfWeekIndex = day,
                    DayLabel = DayLabels[day],
                    Hour = hour,
                };
            }
        }

        return cells;
    }

    private void InitializeEmptyCells()
        => Array.Copy(EmptyCells, _cells, EmptyCells.Length);

    private void RebuildData()
    {
        var hasData = false;
        var filledCount = 0;
        if (ItemsSource is IReadOnlyList<ActivityHeatmapCell> { Count: 168 } fullList)
        {
            for (var i = 0; i < 168; i++)
            {
                var cell = fullList[i];
                if ((uint)cell.DayOfWeekIndex < 7 && (uint)cell.Hour < 24)
                {
                    _cells[cell.DayOfWeekIndex, cell.Hour] = cell;
                    if (cell.MessageCount > 0) hasData = true;
                    filledCount++;
                }
            }
        }

        if (filledCount != 168)
        {
            InitializeEmptyCells();
            hasData = false;
            if (ItemsSource is not null)
            {
                foreach (var cell in ItemsSource)
                {
                    if (cell.DayOfWeekIndex is >= 0 and < 7 && cell.Hour is >= 0 and < 24)
                    {
                        _cells[cell.DayOfWeekIndex, cell.Hour] = cell;
                        if (cell.MessageCount > 0) hasData = true;
                    }
                }
            }
        }

        if (EmptyOverlay is not null)
        {
            EmptyOverlay.Visibility = hasData ? Visibility.Collapsed : Visibility.Visible;
        }

        HeatmapCanvas?.Invalidate();
    }

    private void HeatmapCanvas_OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        var dark = ActualTheme == ElementTheme.Dark
                   || (ActualTheme == ElementTheme.Default
                       && Application.Current.RequestedTheme == ApplicationTheme.Dark);

        var lowColor = dark ? Color.FromArgb(255, 46, 48, 54) : Color.FromArgb(255, 237, 241, 246);
        var accentColor = ResolveAccentColor();
        var hourLabelColor = dark ? Color.FromArgb(148, 255, 255, 255) : Color.FromArgb(148, 0, 0, 0);
        var dayLabelColor = dark ? Color.FromArgb(184, 255, 255, 255) : Color.FromArgb(184, 0, 0, 0);
        var hoverStroke = dark ? Color.FromArgb(220, 255, 255, 255) : Color.FromArgb(190, 20, 24, 32);

        // Draw 24 hour column headers.
        for (var hour = 0; hour < 24; hour++)
        {
            var x = LabelColumnWidth + hour * CellPitchX;
            ds.DrawText(
                HourLabels[hour],
                new Rect(x, 0, CellPitchX, HeaderRowHeight - 2),
                hourLabelColor,
                _hourTextFormat);
        }

        // Draw 7 day labels and 7×24 rounded cells in a single GPU pass.
        for (var day = 0; day < 7; day++)
        {
            var rowY = HeaderRowHeight + day * CellPitchY;
            ds.DrawText(
                DayLabels[day],
                new Rect(0, rowY, LabelColumnWidth - 6, CellPitchY),
                dayLabelColor,
                _dayTextFormat);

            for (var hour = 0; hour < 24; hour++)
            {
                var cell = _cells[day, hour];
                var intensity = Math.Clamp(cell.Intensity, 0, 1);
                var amount = intensity <= 0 ? 0 : 0.18 + intensity * 0.82;
                var fill = Blend(lowColor, accentColor, amount);

                var cellX = LabelColumnWidth + hour * CellPitchX + CellMargin;
                var cellY = rowY + CellMargin;
                ds.FillRoundedRectangle(cellX, cellY, CellSize, CellSize, CellCornerRadius, CellCornerRadius, fill);

                if (day == _hoverDay && hour == _hoverHour)
                {
                    ds.DrawRoundedRectangle(
                        cellX + 0.75f,
                        cellY + 0.75f,
                        CellSize - 1.5f,
                        CellSize - 1.5f,
                        CellCornerRadius,
                        CellCornerRadius,
                        hoverStroke,
                        1.5f);
                }
            }
        }
    }

    private void HeatmapCanvas_OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(HeatmapCanvas).Position;
        if (TryHitTest(pos, out var day, out var hour))
        {
            if (day != _hoverDay || hour != _hoverHour)
            {
                _hoverDay = day;
                _hoverHour = hour;
                ToolTipService.SetToolTip(HeatmapCanvas, _cells[day, hour].TooltipText);
                HeatmapCanvas.Invalidate();
            }
        }
        else
        {
            ClearHover();
        }
    }

    private void HeatmapCanvas_OnPointerExited(object sender, PointerRoutedEventArgs e)
        => ClearHover();

    private void HeatmapCanvas_OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(HeatmapCanvas).Position;
        if (!TryHitTest(pos, out var day, out var hour)) return;

        var cell = _cells[day, hour];
        if (CellClickCommand is { } command && command.CanExecute(cell))
        {
            command.Execute(cell);
        }
    }

    private void ClearHover()
    {
        if (_hoverDay < 0 && _hoverHour < 0) return;

        _hoverDay = -1;
        _hoverHour = -1;
        ToolTipService.SetToolTip(HeatmapCanvas, null);
        HeatmapCanvas?.Invalidate();
    }

    private static bool TryHitTest(Point point, out int day, out int hour)
    {
        var localX = point.X - LabelColumnWidth;
        var localY = point.Y - HeaderRowHeight;
        if (localX < 0 || localY < 0)
        {
            day = -1;
            hour = -1;
            return false;
        }

        hour = (int)(localX / CellPitchX);
        day = (int)(localY / CellPitchY);
        if (day is < 0 or >= 7 || hour is < 0 or >= 24)
        {
            day = -1;
            hour = -1;
            return false;
        }

        var inCellX = localX - hour * CellPitchX;
        var inCellY = localY - day * CellPitchY;
        return inCellX >= CellMargin && inCellX <= CellMargin + CellSize
            && inCellY >= CellMargin && inCellY <= CellMargin + CellSize;
    }

    private static Color ResolveAccentColor()
    {
        try
        {
            if (Application.Current.Resources.TryGetValue("SystemAccentColor", out var value)
                && value is Color color)
            {
                return color;
            }
        }
        catch
        {
            // fall back below
        }

        return Color.FromArgb(255, 54, 123, 245);
    }

    private static Color Blend(Color from, Color to, double amount)
        => Color.FromArgb(
            255,
            (byte)Math.Round(from.R + (to.R - from.R) * amount),
            (byte)Math.Round(from.G + (to.G - from.G) * amount),
            (byte)Math.Round(from.B + (to.B - from.B) * amount));
}
