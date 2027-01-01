using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SolarWin.Services;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace SolarWin.Helpers;

/// <summary>
/// Shared lightbox for post / chat images with scroll-wheel zoom and multi-image left/right gallery switching.
/// <para>
/// ContentDialog cannot host <c>CanvasControl</c> reliably (blank surface).
/// GPU path: load <see cref="CanvasBitmap"/> via <see cref="DysonFileImageLoader.LoadImageAsync"/>,
/// blit into a <see cref="CanvasImageSource"/> (valid XAML <see cref="ImageSource"/>), show with
/// a normal <see cref="Image"/>. That keeps decode/cache on the shared Win2D device / VRAM LRU.
/// </para>
/// </summary>
public static class ImagePreviewHelper
{
    private const double MaxDisplayWidth = 1200;
    private const double MaxDisplayHeight = 900;
    private const double WheelZoomStep = 1.15;
    private const double OverlayMargin = 24;
    private const double PreviewPadding = 24;
    private const double PreviewChromeHeight = 160;

    /// <summary>
    /// Keep a single image preview open, including the ContentDialog fallback.
    /// </summary>
    private static readonly SemaphoreSlim DialogGate = new(1, 1);

    public static Task ShowAsync(
        XamlRoot? xamlRoot,
        ImageSource? image,
        string title = "图片预览",
        string? fullResUrl = null,
        DysonFileImageLoader? imageLoader = null)
        => ShowExclusiveAsync(xamlRoot, image, title, fullResUrl, imageLoader);

    /// <summary>Open a lightbox from a URL (file id or absolute URL) using the GPU cache when possible.</summary>
    public static Task ShowAsync(
        XamlRoot? xamlRoot,
        string? imageUrl,
        string title = "图片预览",
        string? fullResUrl = null,
        DysonFileImageLoader? imageLoader = null)
    {
        var primary = !string.IsNullOrWhiteSpace(fullResUrl) ? fullResUrl! : imageUrl;
        var seed = !string.IsNullOrWhiteSpace(imageUrl) ? imageUrl! : primary;
        if (string.IsNullOrWhiteSpace(primary) && string.IsNullOrWhiteSpace(seed))
        {
            return Task.CompletedTask;
        }

        var single = new[]
        {
            new ImagePreviewGalleryItem(seed ?? primary!, primary ?? seed!),
        };
        return ShowGalleryAsync(xamlRoot, single, initialIndex: 0, imageLoader, title);
    }

    /// <summary>
    /// Open a multi-image (or single-image) lightbox supporting left/right button &amp; keyboard arrow switching.
    /// </summary>
    public static async Task ShowGalleryAsync(
        XamlRoot? xamlRoot,
        IReadOnlyList<ImagePreviewGalleryItem>? items,
        int initialIndex = 0,
        DysonFileImageLoader? imageLoader = null,
        string baseTitle = "图片预览")
    {
        if (xamlRoot is null || items is null || items.Count == 0 || imageLoader is null)
        {
            return;
        }

        if (!await DialogGate.WaitAsync(0).ConfigureAwait(true))
        {
            return;
        }

        try
        {
            await ShowGalleryCoreAsync(xamlRoot, items, initialIndex, imageLoader, baseTitle).ConfigureAwait(true);
        }
        finally
        {
            DialogGate.Release();
        }
    }

    private static async Task ShowExclusiveAsync(
        XamlRoot? xamlRoot,
        ImageSource? image,
        string title,
        string? fullResUrl,
        DysonFileImageLoader? imageLoader)
    {
        if (xamlRoot is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(fullResUrl) && imageLoader is not null)
        {
            await ShowGalleryAsync(
                xamlRoot,
                (ImagePreviewGalleryItem[])[new ImagePreviewGalleryItem(fullResUrl, fullResUrl)],
                initialIndex: 0,
                imageLoader,
                title).ConfigureAwait(true);
            return;
        }

        if (image is null)
        {
            return;
        }

        if (!await DialogGate.WaitAsync(0).ConfigureAwait(true))
        {
            return;
        }

        try
        {
            await ShowImageDialogAsync(xamlRoot, image, title).ConfigureAwait(true);
        }
        finally
        {
            DialogGate.Release();
        }
    }

    private static async Task ShowGalleryCoreAsync(
        XamlRoot xamlRoot,
        IReadOnlyList<ImagePreviewGalleryItem> items,
        int initialIndex,
        DysonFileImageLoader imageLoader,
        string baseTitle)
    {
        var count = items.Count;
        var currentIndex = ImagePreviewLayout.ClampIndex(initialIndex, count);
        var isMulti = count > 1;
        var loadGeneration = 0;
        using var sessionCts = new CancellationTokenSource();
        CancellationTokenSource? navCts = null;

        var preview = new Image
        {
            Stretch = Stretch.Uniform,
            MaxWidth = MaxDisplayWidth,
            MaxHeight = MaxDisplayHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var viewer = CreateZoomScrollViewer(preview);
        var loadingRing = new ProgressRing
        {
            Width = 34,
            Height = 34,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            IsActive = false,
        };

        var prevButton = CreateFloatingNavButton("\uE76B", "上一张 (←)");
        var nextButton = CreateFloatingNavButton("\uE76C", "下一张 (→)");
        prevButton.HorizontalAlignment = HorizontalAlignment.Left;
        prevButton.Margin = new Thickness(12, 0, 0, 0);
        nextButton.HorizontalAlignment = HorizontalAlignment.Right;
        nextButton.Margin = new Thickness(0, 0, 12, 0);
        prevButton.Visibility = isMulti ? Visibility.Visible : Visibility.Collapsed;
        nextButton.Visibility = isMulti ? Visibility.Visible : Visibility.Collapsed;

        var titleBlock = new TextBlock
        {
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };

        var counterPillText = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
        };
        var counterPill = new Border
        {
            Padding = new Thickness(12, 4, 12, 4),
            CornerRadius = new CornerRadius(999),
            Background = new SolidColorBrush(Color.FromArgb(168, 20, 20, 26)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 10),
            IsHitTestVisible = false,
            Visibility = isMulti ? Visibility.Visible : Visibility.Collapsed,
            Child = counterPillText,
        };

        var stage = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        stage.Children.Add(viewer);
        stage.Children.Add(loadingRing);
        stage.Children.Add(prevButton);
        stage.Children.Add(nextButton);
        stage.Children.Add(counterPill);

        void UpdateLayout()
        {
            var availableWidth = Math.Max(1, Math.Min(MaxDisplayWidth,
                xamlRoot.Size.Width - 2 * (OverlayMargin + PreviewPadding)));
            var availableHeight = Math.Max(1, Math.Min(MaxDisplayHeight,
                xamlRoot.Size.Height - 2 * OverlayMargin - PreviewChromeHeight));

            var (width, height) = preview.Source switch
            {
                CanvasImageSource canvas => (canvas.Size.Width, canvas.Size.Height),
                BitmapSource bitmap when bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0
                    => ((double)bitmap.PixelWidth, (double)bitmap.PixelHeight),
                _ => (Math.Min(720, availableWidth), Math.Min(480, availableHeight)),
            };

            var size = ImagePreviewLayout.Fit(width, height, availableWidth, availableHeight);
            preview.MinWidth = 0;
            preview.MinHeight = 0;
            preview.Width = size.Width;
            preview.Height = size.Height;

            if (isMulti)
            {
                // Keep a steady gallery stage width/height across portrait & landscape switches
                // so the ‹ / › buttons remain stationary under the user's cursor.
                var stageWidth = Math.Min(availableWidth, Math.Max(Math.Min(availableWidth, 760), size.Width));
                var stageHeight = Math.Min(availableHeight, Math.Max(Math.Min(availableHeight, 540), size.Height));
                viewer.Width = stageWidth;
                viewer.Height = stageHeight;
                stage.Width = stageWidth;
                stage.Height = stageHeight;
            }
            else
            {
                viewer.Width = Math.Min(availableWidth, Math.Max(200, size.Width));
                viewer.Height = Math.Min(availableHeight, Math.Max(160, size.Height));
                stage.Width = viewer.Width;
                stage.Height = viewer.Height;
            }
        }

        void RefreshNavState()
        {
            titleBlock.Text = ImagePreviewLayout.FormatGalleryTitle(baseTitle, currentIndex, count);
            counterPillText.Text = $"{currentIndex + 1} / {count}";
            var canPrev = ImagePreviewLayout.CanGoPrevious(currentIndex, count);
            var canNext = ImagePreviewLayout.CanGoNext(currentIndex, count);
            prevButton.IsEnabled = canPrev;
            prevButton.Opacity = canPrev ? 1.0 : 0.30;
            nextButton.IsEnabled = canNext;
            nextButton.Opacity = canNext ? 1.0 : 0.30;
        }

        async Task NavigateToIndexAsync(int targetIndex)
        {
            currentIndex = ImagePreviewLayout.ClampIndex(targetIndex, count);
            var generation = ++loadGeneration;
            try { navCts?.Cancel(); } catch { }
            navCts?.Dispose();
            var currentNavCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token);
            navCts = currentNavCts;
            var navToken = currentNavCts.Token;
            RefreshNavState();

            viewer.ChangeView(0, 0, 1f, disableAnimation: true);
            loadingRing.IsActive = true;

            var entry = items[currentIndex];
            try
            {
                var loaded = await LoadBestImageSourceAsync(entry.FullUrl, entry.SeedUrl, imageLoader, navToken)
                    .ConfigureAwait(true);
                if (generation != loadGeneration || navToken.IsCancellationRequested)
                {
                    return;
                }

                if (loaded is not null)
                {
                    preview.Source = loaded;
                    UpdateLayout();
                }
                else
                {
                    // Legacy fallback with progressive upgrade
                    var legacySeed = await TryLoadLegacyBitmapAsync(entry.SeedUrl, DysonFileImageLoader.FeedImageDecodeWidth, imageLoader, navToken)
                        .ConfigureAwait(true);
                    if (generation != loadGeneration || navToken.IsCancellationRequested)
                    {
                        return;
                    }

                    preview.Source = legacySeed;
                    UpdateLayout();

                    if (!string.IsNullOrWhiteSpace(entry.FullUrl)
                        && !string.Equals(entry.FullUrl, entry.SeedUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        var upgraded = await TryLoadLegacyBitmapAsync(entry.FullUrl, DysonFileImageLoader.DetailImageDecodeWidth, imageLoader, navToken)
                            .ConfigureAwait(true);
                        if (upgraded is not null && generation == loadGeneration && !navToken.IsCancellationRequested)
                        {
                            preview.Source = upgraded;
                            UpdateLayout();
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by gallery switch or lightbox close.
            }
            finally
            {
                if (generation == loadGeneration)
                {
                    loadingRing.IsActive = false;
                }
            }
        }

        void TryStep(int delta)
        {
            if (ImagePreviewLayout.TryStepIndex(currentIndex, delta, count, out var nextIdx))
            {
                _ = NavigateToIndexAsync(nextIdx);
            }
        }

        prevButton.Click += (_, _) => TryStep(-1);
        nextButton.Click += (_, _) => TryStep(1);

        var wheelHandler = new PointerEventHandler((sender, args) =>
        {
            if (isMulti && sender is ScrollViewer sv)
            {
                var pt = args.GetCurrentPoint(sv);
                if (pt.Properties.IsHorizontalMouseWheel && sv.ZoomFactor <= 1.02f)
                {
                    var delta = pt.Properties.MouseWheelDelta;
                    if (delta != 0)
                    {
                        TryStep(delta > 0 ? 1 : -1);
                        args.Handled = true;
                        return;
                    }
                }
            }

            ZoomViewer_OnPointerWheelChanged(sender, args);
        });
        viewer.AddHandler(UIElement.PointerWheelChangedEvent, wheelHandler, handledEventsToo: true);

        void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateLayout();
        void OnImageOpened(object sender, RoutedEventArgs args) => UpdateLayout();

        var sourceToken = preview.RegisterPropertyChangedCallback(Image.SourceProperty, (_, _) => UpdateLayout());
        xamlRoot.Changed += OnRootChanged;
        preview.ImageOpened += OnImageOpened;

        try
        {
            RefreshNavState();
            UpdateLayout();
            // Kick off initial image load right away so first frame appears immediately.
            var initialLoadTask = NavigateToIndexAsync(currentIndex);

            if (xamlRoot.Content is Grid windowRoot)
            {
                await ShowWindowGalleryOverlayAsync(
                    windowRoot,
                    stage,
                    titleBlock,
                    isMulti,
                    stepBy: TryStep,
                    jumpTo: idx => _ = NavigateToIndexAsync(idx),
                    totalCount: count,
                    canPanHorizontally: () => viewer.ZoomFactor > 1.02f && viewer.ScrollableWidth > 1.0)
                    .ConfigureAwait(true);
            }
            else
            {
                await initialLoadTask.ConfigureAwait(true);
                var dialog = new ContentDialog
                {
                    Title = titleBlock,
                    Content = stage,
                    CloseButtonText = "关闭",
                    XamlRoot = xamlRoot,
                };
                dialog.Resources["ContentDialogMaxWidth"] = MaxDisplayWidth + 2 * PreviewPadding;
                await dialog.ShowSafeAsync();
            }
        }
        finally
        {
            try { navCts?.Cancel(); } catch { }
            navCts?.Dispose();
            navCts = null;
            sessionCts.Cancel();
            xamlRoot.Changed -= OnRootChanged;
            preview.ImageOpened -= OnImageOpened;
            preview.UnregisterPropertyChangedCallback(Image.SourceProperty, sourceToken);
            viewer.RemoveHandler(UIElement.PointerWheelChangedEvent, wheelHandler);
        }
    }

    private static async Task<ImageSource?> LoadBestImageSourceAsync(
        string primaryUrl,
        string? seedUrl,
        DysonFileImageLoader imageLoader,
        CancellationToken cancellationToken)
    {
        DysonFileImageLoader.CanvasBitmapLease? lease = null;
        try
        {
            lease = await imageLoader
                .LoadImageAsync(primaryUrl, DysonFileImageLoader.DetailImageDecodeWidth, cancellationToken)
                .ConfigureAwait(true);

            if ((lease is null || !lease.TryGetBitmap(out var bmp) || bmp is null)
                && !string.IsNullOrWhiteSpace(seedUrl)
                && !string.Equals(seedUrl, primaryUrl, StringComparison.OrdinalIgnoreCase))
            {
                lease?.Dispose();
                lease = await imageLoader
                    .LoadImageAsync(seedUrl, DysonFileImageLoader.FeedImageDecodeWidth, cancellationToken)
                    .ConfigureAwait(true);
            }

            if (lease is null || !lease.TryGetBitmap(out bmp) || bmp is null)
            {
                return null;
            }

            return CreateImageSourceFromBitmap(imageLoader.Device, bmp);
        }
        catch
        {
            return null;
        }
        finally
        {
            // Release VRAM lease immediately once blitted into CanvasImageSource.
            lease?.Dispose();
        }
    }

    private static async Task<BitmapImage?> TryLoadLegacyBitmapAsync(
        string? url,
        int decodeWidth,
        DysonFileImageLoader imageLoader,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        try
        {
            return await imageLoader.LoadAsync(url, decodeWidth, cancellationToken).ConfigureAwait(true);
        }
        catch
        {
            return null;
        }
    }

    private static CanvasImageSource? CreateImageSourceFromBitmap(CanvasDevice device, CanvasBitmap bitmap)
    {
        try
        {
            var pixelW = (double)bitmap.SizeInPixels.Width;
            var pixelH = (double)bitmap.SizeInPixels.Height;
            if (pixelW <= 0 || pixelH <= 0)
            {
                return null;
            }

            var scale = Math.Min(1d, Math.Min(MaxDisplayWidth / pixelW, MaxDisplayHeight / pixelH));
            var dispW = Math.Max(1f, (float)Math.Round(pixelW * scale));
            var dispH = Math.Max(1f, (float)Math.Round(pixelH * scale));

            var imageSource = new CanvasImageSource(device, dispW, dispH, 96);
            using (var session = imageSource.CreateDrawingSession(Color.FromArgb(0, 0, 0, 0)))
            {
                session.DrawImage(
                    bitmap,
                    new Rect(0, 0, dispW, dispH),
                    new Rect(0, 0, pixelW, pixelH));
            }

            return imageSource;
        }
        catch
        {
            return null;
        }
    }

    private static ScrollViewer CreateZoomScrollViewer(Image preview)
        => new()
        {
            Content = preview,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollMode = ScrollMode.Auto,
            ZoomMode = ZoomMode.Enabled,
            MinZoomFactor = 0.25f,
            MaxZoomFactor = 5f,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

    private static Button CreateFloatingNavButton(string glyph, string tooltip)
    {
        var btn = new Button
        {
            Width = 44,
            Height = 44,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(22),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(172, 24, 24, 30)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(64, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            Content = new FontIcon
            {
                Glyph = glyph,
                FontSize = 16,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            },
        };
        ToolTipService.SetToolTip(btn, tooltip);
        return btn;
    }

    private static Task ShowImageDialogAsync(XamlRoot xamlRoot, ImageSource image, string title)
    {
        var preview = new Image
        {
            Source = image,
            Stretch = Stretch.Uniform,
            MaxWidth = MaxDisplayWidth,
            MaxHeight = MaxDisplayHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        return ShowSingleZoomPreviewAsync(xamlRoot, title, preview);
    }

    private static async Task ShowSingleZoomPreviewAsync(XamlRoot xamlRoot, string title, Image preview)
    {
        var viewer = CreateZoomScrollViewer(preview);
        var wheelHandler = new PointerEventHandler(ZoomViewer_OnPointerWheelChanged);
        viewer.AddHandler(UIElement.PointerWheelChangedEvent, wheelHandler, handledEventsToo: true);

        void UpdateLayout()
        {
            var availableWidth = Math.Max(1, Math.Min(MaxDisplayWidth,
                xamlRoot.Size.Width - 2 * (OverlayMargin + PreviewPadding)));
            var availableHeight = Math.Max(1, Math.Min(MaxDisplayHeight,
                xamlRoot.Size.Height - 2 * OverlayMargin - PreviewChromeHeight));
            var (width, height) = preview.Source switch
            {
                CanvasImageSource canvas => (canvas.Size.Width, canvas.Size.Height),
                BitmapSource bitmap => ((double)bitmap.PixelWidth, (double)bitmap.PixelHeight),
                _ => (0d, 0d),
            };
            var size = ImagePreviewLayout.Fit(width, height, availableWidth, availableHeight);
            preview.MinWidth = 0;
            preview.MinHeight = 0;
            preview.Width = size.Width;
            preview.Height = size.Height;
            viewer.Width = Math.Min(availableWidth, Math.Max(200, size.Width));
            viewer.Height = Math.Min(availableHeight, Math.Max(160, size.Height));
        }

        void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateLayout();
        void OnImageOpened(object sender, RoutedEventArgs args) => UpdateLayout();

        var sourceToken = preview.RegisterPropertyChangedCallback(Image.SourceProperty, (_, _) => UpdateLayout());
        xamlRoot.Changed += OnRootChanged;
        preview.ImageOpened += OnImageOpened;
        try
        {
            UpdateLayout();
            if (xamlRoot.Content is Grid windowRoot)
            {
                var titleBlock = new TextBlock
                {
                    Text = title,
                    FontSize = 18,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                };
                await ShowWindowGalleryOverlayAsync(
                    windowRoot,
                    viewer,
                    titleBlock,
                    isMulti: false,
                    stepBy: _ => { },
                    jumpTo: _ => { },
                    totalCount: 1,
                    canPanHorizontally: () => false).ConfigureAwait(true);
            }
            else
            {
                var dialog = new ContentDialog
                {
                    Title = title,
                    Content = viewer,
                    CloseButtonText = "关闭",
                    XamlRoot = xamlRoot,
                };
                dialog.Resources["ContentDialogMaxWidth"] = MaxDisplayWidth + 2 * PreviewPadding;
                await dialog.ShowSafeAsync();
            }
        }
        finally
        {
            xamlRoot.Changed -= OnRootChanged;
            preview.ImageOpened -= OnImageOpened;
            preview.UnregisterPropertyChangedCallback(Image.SourceProperty, sourceToken);
            viewer.RemoveHandler(UIElement.PointerWheelChangedEvent, wheelHandler);
        }
    }

    private static async Task ShowWindowGalleryOverlayAsync(
        Grid windowRoot,
        FrameworkElement stageElement,
        TextBlock titleBlock,
        bool isMulti,
        Action<int> stepBy,
        Action<int> jumpTo,
        int totalCount,
        Func<bool> canPanHorizontally)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousFocus = FocusManager.GetFocusedElement(windowRoot.XamlRoot) as Control;

        var headerGrid = new Grid { ColumnSpacing = 12 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.Children.Add(titleBlock);

        if (isMulti)
        {
            var shortcutHint = new TextBlock
            {
                Text = "← / → 左右切换 · 滚轮缩放 · Esc 关闭",
                FontSize = 12,
                Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(shortcutHint, 1);
            headerGrid.Children.Add(shortcutHint);
        }

        var closeButton = new Button
        {
            Content = "关闭",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 38,
            CornerRadius = new CornerRadius(8),
        };

        var content = new Grid { RowSpacing = 14 };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.Children.Add(headerGrid);
        Grid.SetRow(stageElement, 1);
        content.Children.Add(stageElement);
        Grid.SetRow(closeButton, 2);
        content.Children.Add(closeButton);

        var card = new Border
        {
            Padding = new Thickness(PreviewPadding),
            CornerRadius = new CornerRadius(12),
            Child = content,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var overlay = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(132, 0, 0, 0)),
            TabFocusNavigation = KeyboardNavigationMode.Cycle,
        };
        overlay.Children.Add(card);
        Grid.SetRowSpan(overlay, Math.Max(1, windowRoot.RowDefinitions.Count));
        Grid.SetColumnSpan(overlay, Math.Max(1, windowRoot.ColumnDefinitions.Count));

        void UpdateCard()
        {
            var stageWidth = stageElement.Width > 0 ? stageElement.Width : Math.Max(320, stageElement.ActualWidth);
            card.Width = stageWidth + 2 * PreviewPadding;
            card.Background = new SolidColorBrush(windowRoot.ActualTheme == ElementTheme.Dark
                ? Color.FromArgb(255, 32, 32, 36)
                : Color.FromArgb(255, 250, 250, 252));
        }

        void OnStageSizeChanged(object sender, SizeChangedEventArgs args) => UpdateCard();
        void OnThemeChanged(FrameworkElement sender, object args) => UpdateCard();
        void OnUnloaded(object sender, RoutedEventArgs args) => completion.TrySetResult();

        void OnOverlayPointerPressed(object sender, PointerRoutedEventArgs args)
        {
            // Clicking the dark backdrop outside the card closes the preview.
            if (ReferenceEquals(args.OriginalSource, overlay))
            {
                args.Handled = true;
                completion.TrySetResult();
            }
        }

        void OnPreviewKeyDown(object sender, KeyRoutedEventArgs args)
        {
            if (args.Key == VirtualKey.Escape)
            {
                args.Handled = true;
                completion.TrySetResult();
                return;
            }

            if (!isMulti)
            {
                return;
            }

            switch (args.Key)
            {
                case VirtualKey.Left when !canPanHorizontally():
                case VirtualKey.PageUp:
                    args.Handled = true;
                    stepBy(-1);
                    break;
                case VirtualKey.Right when !canPanHorizontally():
                case VirtualKey.PageDown:
                    args.Handled = true;
                    stepBy(1);
                    break;
                case VirtualKey.Home when !canPanHorizontally():
                    args.Handled = true;
                    jumpTo(0);
                    break;
                case VirtualKey.End when !canPanHorizontally():
                    args.Handled = true;
                    jumpTo(totalCount - 1);
                    break;
            }
        }

        void OnClose(object sender, RoutedEventArgs args) => completion.TrySetResult();

        void OnCardLoaded(object sender, RoutedEventArgs args)
        {
            CompositionMotion.FadeIn(overlay, durationMs: 180);
            CompositionMotion.ScaleFadeIn(card, fromScale: 0.94f, durationMs: 200);
        }

        card.Loaded += OnCardLoaded;
        stageElement.SizeChanged += OnStageSizeChanged;
        windowRoot.ActualThemeChanged += OnThemeChanged;
        overlay.Unloaded += OnUnloaded;
        overlay.PointerPressed += OnOverlayPointerPressed;
        overlay.PreviewKeyDown += OnPreviewKeyDown;
        closeButton.Click += OnClose;
        try
        {
            UpdateCard();
            windowRoot.Children.Add(overlay);
            closeButton.Focus(FocusState.Programmatic);
            await completion.Task;
        }
        finally
        {
            card.Loaded -= OnCardLoaded;
            stageElement.SizeChanged -= OnStageSizeChanged;
            windowRoot.ActualThemeChanged -= OnThemeChanged;
            overlay.Unloaded -= OnUnloaded;
            overlay.PointerPressed -= OnOverlayPointerPressed;
            overlay.PreviewKeyDown -= OnPreviewKeyDown;
            closeButton.Click -= OnClose;
            windowRoot.Children.Remove(overlay);
            previousFocus?.Focus(FocusState.Programmatic);
        }
    }

    private static void ZoomViewer_OnPointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (sender is not ScrollViewer viewer)
        {
            return;
        }

        var wheelDelta = args.GetCurrentPoint(viewer).Properties.MouseWheelDelta;
        if (wheelDelta == 0)
        {
            return;
        }

        var oldZoom = Math.Max(viewer.MinZoomFactor, viewer.ZoomFactor);
        var zoomMultiplier = Math.Pow(WheelZoomStep, wheelDelta / 120d);
        var newZoom = (float)Math.Clamp(
            oldZoom * zoomMultiplier,
            viewer.MinZoomFactor,
            viewer.MaxZoomFactor);

        if (Math.Abs(newZoom - oldZoom) < 0.001f)
        {
            args.Handled = true;
            return;
        }

        var pointer = args.GetCurrentPoint(viewer).Position;
        if (viewer.Content is not FrameworkElement content)
        {
            return;
        }

        var horizontalOffset = ImagePreviewLayout.ZoomOffset(
            viewer.HorizontalOffset, pointer.X, viewer.ViewportWidth, content.ActualWidth, oldZoom, newZoom);
        var verticalOffset = ImagePreviewLayout.ZoomOffset(
            viewer.VerticalOffset, pointer.Y, viewer.ViewportHeight, content.ActualHeight, oldZoom, newZoom);

        viewer.ChangeView(horizontalOffset, verticalOffset, newZoom, disableAnimation: true);
        args.Handled = true;
    }
}
