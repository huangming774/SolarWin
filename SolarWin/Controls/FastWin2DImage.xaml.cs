using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using SolarWin.Helpers;
using Windows.Foundation;

namespace SolarWin.Controls;

/// <summary>
/// High-performance DirectComposition + Win2D image control for <see cref="DysonFileImageLoader"/> GPU bitmaps.
/// <list type="bullet">
/// <item>Renders directly through a <see cref="SpriteVisual"/> + <see cref="CompositionSurfaceBrush"/> backed by a <see cref="CompositionDrawingSurface"/>.</item>
/// <item>Allocates and blits surfaces off the UI thread via <see cref="ImageSurfaceCache"/> to keep 240Hz frames free of synchronous D2D flushes.</item>
/// <item>Applies rounded corner clipping, stretch and fade-in purely on the DWM GPU compositor thread.</item>
/// <item>Releases leases on Unloaded / far off-viewport / Source clear so VRAM can be reclaimed.</item>
/// </list>
/// </summary>
public sealed partial class FastWin2DImage : UserControl
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source),
        typeof(string),
        typeof(FastWin2DImage),
        new PropertyMetadata(null, OnImagePropertyChanged));

    public static readonly DependencyProperty FallbackSourceProperty = DependencyProperty.Register(
        nameof(FallbackSource),
        typeof(string),
        typeof(FastWin2DImage),
        new PropertyMetadata(null, OnImagePropertyChanged));

    /// <summary>Decode width in pixels (96 avatar / 640 feed / 1440 detail).</summary>
    public static readonly DependencyProperty DecodeWidthProperty = DependencyProperty.Register(
        nameof(DecodeWidth),
        typeof(int),
        typeof(FastWin2DImage),
        new PropertyMetadata(DysonFileImageLoader.FeedImageDecodeWidth, OnImagePropertyChanged));

    public static readonly DependencyProperty StretchProperty = DependencyProperty.Register(
        nameof(Stretch),
        typeof(Stretch),
        typeof(FastWin2DImage),
        new PropertyMetadata(Stretch.Uniform, OnVisualPropertyChanged));

    public static readonly DependencyProperty ShowPlaceholderProperty = DependencyProperty.Register(
        nameof(ShowPlaceholder),
        typeof(bool),
        typeof(FastWin2DImage),
        new PropertyMetadata(true, OnVisualPropertyChanged));

    public static readonly DependencyProperty EnableFadeInProperty = DependencyProperty.Register(
        nameof(EnableFadeIn),
        typeof(bool),
        typeof(FastWin2DImage),
        new PropertyMetadata(true));

    public static readonly DependencyProperty FadeInDurationProperty = DependencyProperty.Register(
        nameof(FadeInDuration),
        typeof(TimeSpan),
        typeof(FastWin2DImage),
        new PropertyMetadata(TimeSpan.FromMilliseconds(180)));

    public static readonly DependencyProperty IsLoadingProperty = DependencyProperty.Register(
        nameof(IsLoading),
        typeof(bool),
        typeof(FastWin2DImage),
        new PropertyMetadata(false));

    /// <summary>
    /// When true (default), release the GPU lease while EffectiveViewport is empty (ListView recycle).
    /// Set false for ContentDialog / overlays where viewport is unreliable.
    /// </summary>
    public static readonly DependencyProperty PauseWhenOffscreenProperty = DependencyProperty.Register(
        nameof(PauseWhenOffscreen),
        typeof(bool),
        typeof(FastWin2DImage),
        new PropertyMetadata(true, OnImagePropertyChanged));

    public static readonly DependencyProperty ReservedAspectRatioProperty = DependencyProperty.Register(
        nameof(ReservedAspectRatio), typeof(double), typeof(FastWin2DImage),
        new PropertyMetadata(0d, static (sender, _) => ((FastWin2DImage)sender).InvalidateMeasure()));

    /// <summary>Optional width/height ratio for layout, independent of texture availability.</summary>
    public double ReservedAspectRatio
    {
        get => (double)GetValue(ReservedAspectRatioProperty);
        set => SetValue(ReservedAspectRatioProperty, value);
    }

    private readonly DysonFileImageLoader _loader;
    private readonly ImageSurfaceCache _surfaces;
    private ImageSurfaceCache.SurfaceLease? _lease;
    private string? _activeSource;
    private string? _activeFallbackSource;
    private int _activeDecodeWidth;
    private int _activeEffectiveDecodeWidth;
    private CancellationTokenSource? _loadCancellation;
    private string? _inFlightSource;
    private string? _inFlightFallbackSource;
    private int _inFlightEffectiveDecodeWidth;
    private WorkPriority _inFlightPriority = WorkPriority.Low;
    private Compositor? _compositor;
    private SpriteVisual? _spriteVisual;
    private CompositionSurfaceBrush? _surfaceBrush;
    private CompositionRoundedRectangleGeometry? _clipGeometry;
    private CompositionGeometricClip? _geometricClip;
    private Vector2 _arrangedSize;
    private XamlRoot? _trackedXamlRoot;
    private double _lastRasterizationScale = 1.0;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _resolutionDebounceTimer;
    private bool _isInEffectiveViewport = true;
    private bool _isDirectlyVisible = true;
    private bool _hasViewportSample;
    private bool _viewportFallbackQueued;
    private bool _trackingViewport;
    private bool _isLoaded;
    private bool _loadScheduled;
    private double _naturalWidth;
    private double _naturalHeight;

    // Keep leases alive slightly outside the viewport so rapid scrolling and bounce
    // do not tear down and re-apply images on every 1px edge crossing.
    private const double ViewportHysteresisMargin = 360.0;
    private static readonly TimeSpan ResolutionUpgradeDebounce = TimeSpan.FromMilliseconds(150);

    public FastWin2DImage()
    {
        InitializeComponent();
        _loader = App.Services.GetRequiredService<DysonFileImageLoader>();
        _surfaces = ImageSurfaceCache.ForCurrentThread(_loader);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        RegisterPropertyChangedCallback(CornerRadiusProperty, OnCornerRadiusChanged);
        UpdateCorners();
        UpdatePlaceholder();
    }

    /// <summary>Image URL or drive file id / cache key resolved by <see cref="DysonFileImageLoader"/>.</summary>
    public string? Source
    {
        get => (string?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>Optional file id / URL used when <see cref="Source"/> cannot be downloaded or decoded.</summary>
    public string? FallbackSource
    {
        get => (string?)GetValue(FallbackSourceProperty);
        set => SetValue(FallbackSourceProperty, value);
    }

    /// <summary>Decode width (px). Use <see cref="DysonFileImageLoader.AvatarDecodeWidth"/>, Feed, or Detail constants.</summary>
    public int DecodeWidth
    {
        get => (int)GetValue(DecodeWidthProperty);
        set => SetValue(DecodeWidthProperty, value);
    }

    public Stretch Stretch
    {
        get => (Stretch)GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    /// <summary>Show a muted block while the bitmap is missing.</summary>
    public bool ShowPlaceholder
    {
        get => (bool)GetValue(ShowPlaceholderProperty);
        set => SetValue(ShowPlaceholderProperty, value);
    }

    /// <summary>Animate image opacity 0→1 when a new bitmap is ready.</summary>
    public bool EnableFadeIn
    {
        get => (bool)GetValue(EnableFadeInProperty);
        set => SetValue(EnableFadeInProperty, value);
    }

    public TimeSpan FadeInDuration
    {
        get => (TimeSpan)GetValue(FadeInDurationProperty);
        set => SetValue(FadeInDurationProperty, value);
    }

    /// <summary>True while a load is in flight (for ProgressRing overlays).</summary>
    public bool IsLoading
    {
        get => (bool)GetValue(IsLoadingProperty);
        private set => SetValue(IsLoadingProperty, value);
    }

    public bool PauseWhenOffscreen
    {
        get => (bool)GetValue(PauseWhenOffscreenProperty);
        set => SetValue(PauseWhenOffscreenProperty, value);
    }

    private static void OnImagePropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var control = (FastWin2DImage)sender;
        if (!control._isLoaded)
        {
            return;
        }

        control.ScheduleRestartLoad();
    }

    private void ScheduleRestartLoad()
    {
        if (_loadScheduled)
        {
            return;
        }

        var dq = DispatcherQueue;
        if (dq is null)
        {
            RestartLoad();
            return;
        }

        _loadScheduled = true;
        if (!dq.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, FlushScheduledLoad))
        {
            _loadScheduled = false;
            RestartLoad();
        }
    }

    private void FlushScheduledLoad()
    {
        _loadScheduled = false;
        if (!_isLoaded)
        {
            return;
        }

        RestartLoad();
    }

    private static void OnVisualPropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var control = (FastWin2DImage)sender;
        if (args.Property == StretchProperty)
        {
            if (control._surfaceBrush is { } brush)
            {
                brush.Stretch = MapStretch(control.Stretch);
            }

            if (control.ReservedAspectRatio <= 0 && (double.IsNaN(control.Width) || double.IsNaN(control.Height)))
            {
                control.InvalidateMeasure();
            }
        }
        else
        {
            control.UpdatePlaceholder();
        }
    }

    private static void OnCornerRadiusChanged(DependencyObject sender, DependencyProperty property)
        => ((FastWin2DImage)sender).UpdateCorners();

    private void EnsureCompositionVisual()
    {
        if (_spriteVisual is not null && _surfaceBrush is not null && _compositor is not null)
        {
            return;
        }

        var hostVisual = ElementCompositionPreview.GetElementVisual(ImageHost);
        var compositor = hostVisual.Compositor;
        var brush = compositor.CreateSurfaceBrush();
        brush.Stretch = MapStretch(Stretch);
        brush.BitmapInterpolationMode = CompositionBitmapInterpolationMode.MagLinearMinLinearMipLinear;
        brush.HorizontalAlignmentRatio = 0.5f;
        brush.VerticalAlignmentRatio = 0.5f;

        var sprite = compositor.CreateSpriteVisual();
        sprite.RelativeSizeAdjustment = Vector2.One;
        sprite.Brush = brush;

        ElementCompositionPreview.SetElementChildVisual(ImageHost, sprite);

        _compositor = compositor;
        _surfaceBrush = brush;
        _spriteVisual = sprite;
        UpdateVisualClip();
    }

    private static CompositionStretch MapStretch(Stretch stretch) => stretch switch
    {
        Stretch.None => CompositionStretch.None,
        Stretch.Fill => CompositionStretch.Fill,
        Stretch.UniformToFill => CompositionStretch.UniformToFill,
        _ => CompositionStretch.Uniform,
    };

    private void UpdateCorners()
    {
        Placeholder.CornerRadius = CornerRadius;
        UpdateVisualClip();
    }

    private void UpdateVisualClip()
    {
        if (_spriteVisual is null || _compositor is null)
        {
            return;
        }

        var cr = CornerRadius;
        var maxCorner = (float)Math.Max(
            Math.Max(cr.TopLeft, cr.TopRight),
            Math.Max(cr.BottomLeft, cr.BottomRight));

        if (maxCorner <= 0f || _arrangedSize.X <= 0f || _arrangedSize.Y <= 0f)
        {
            if (_spriteVisual.Clip is not null)
            {
                _spriteVisual.Clip = null;
            }

            return;
        }

        var clampedRadius = MathF.Min(maxCorner, MathF.Min(_arrangedSize.X, _arrangedSize.Y) * 0.5f);
        _clipGeometry ??= _compositor.CreateRoundedRectangleGeometry();
        _clipGeometry.Size = _arrangedSize;
        _clipGeometry.CornerRadius = new Vector2(clampedRadius, clampedRadius);

        _geometricClip ??= _compositor.CreateGeometricClip(_clipGeometry);
        if (!ReferenceEquals(_spriteVisual.Clip, _geometricClip))
        {
            _spriteVisual.Clip = _geometricClip;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_isLoaded) return;

        _isLoaded = true;
        TrackXamlRoot(XamlRoot);
        _surfaces.Invalidated += OnGpuCacheInvalidated;
        RestartLoad();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _isLoaded = false;
        _loadScheduled = false;
        StopResolutionDebounce();
        TrackXamlRoot(null);
        TrackViewport(false);
        _surfaces.Invalidated -= OnGpuCacheInvalidated;
        ReleaseImage();
    }

    private void TrackXamlRoot(XamlRoot? xamlRoot)
    {
        if (ReferenceEquals(_trackedXamlRoot, xamlRoot))
        {
            if (xamlRoot is not null)
            {
                _lastRasterizationScale = xamlRoot.RasterizationScale;
            }

            return;
        }

        if (_trackedXamlRoot is not null)
        {
            _trackedXamlRoot.Changed -= OnXamlRootChanged;
            _trackedXamlRoot = null;
        }

        if (xamlRoot is not null)
        {
            _trackedXamlRoot = xamlRoot;
            _lastRasterizationScale = xamlRoot.RasterizationScale;
            xamlRoot.Changed += OnXamlRootChanged;
        }
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (!_isLoaded)
        {
            return;
        }

        var scale = sender.RasterizationScale;
        if (Math.Abs(scale - _lastRasterizationScale) <= 0.001)
        {
            return;
        }

        _lastRasterizationScale = scale;
        MaybeScheduleResolutionUpgrade();
    }

    private void MaybeScheduleResolutionUpgrade()
    {
        if (!_isLoaded || !_isInEffectiveViewport || string.IsNullOrWhiteSpace(Source) || DecodeWidth <= 0)
        {
            return;
        }

        var currentTier = Math.Max(_activeEffectiveDecodeWidth, _inFlightEffectiveDecodeWidth);
        if (currentTier <= 0)
        {
            return;
        }

        var candidateWidth = ResolveEffectiveDecodeWidth(DecodeWidth);
        if (!ImageDecodePolicy.ShouldUpgradeDecodeBucket(currentTier, candidateWidth))
        {
            return;
        }

        if (_resolutionDebounceTimer is null)
        {
            var dq = DispatcherQueue;
            if (dq is null)
            {
                RestartLoad(preserveCurrentSurfaceOnUpgrade: true);
                return;
            }

            _resolutionDebounceTimer = dq.CreateTimer();
            _resolutionDebounceTimer.Interval = ResolutionUpgradeDebounce;
            _resolutionDebounceTimer.IsRepeating = false;
            _resolutionDebounceTimer.Tick += OnResolutionDebounceTick;
        }

        _resolutionDebounceTimer.Stop();
        _resolutionDebounceTimer.Start();
    }

    private void StopResolutionDebounce()
    {
        if (_resolutionDebounceTimer is null)
        {
            return;
        }

        _resolutionDebounceTimer.Stop();
        _resolutionDebounceTimer.Tick -= OnResolutionDebounceTick;
        _resolutionDebounceTimer = null;
    }

    private void OnResolutionDebounceTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (!_isLoaded || !_isInEffectiveViewport)
        {
            return;
        }

        var candidateWidth = ResolveEffectiveDecodeWidth(DecodeWidth);
        var currentTier = Math.Max(_activeEffectiveDecodeWidth, _inFlightEffectiveDecodeWidth);
        if (ImageDecodePolicy.ShouldUpgradeDecodeBucket(currentTier, candidateWidth))
        {
            RestartLoad(preserveCurrentSurfaceOnUpgrade: true);
        }
    }

    private void TrackViewport(bool enabled)
    {
        if (_trackingViewport == enabled) return;
        _trackingViewport = enabled;
        if (enabled)
        {
            _hasViewportSample = false;
            _isInEffectiveViewport = false;
            _isDirectlyVisible = false;
            EffectiveViewportChanged += OnEffectiveViewportChanged;
        }
        else
        {
            EffectiveViewportChanged -= OnEffectiveViewportChanged;
            _hasViewportSample = false;
            _viewportFallbackQueued = false;
            _isInEffectiveViewport = true;
            _isDirectlyVisible = true;
        }
    }

    private void ScheduleViewportFallback()
    {
        if (_viewportFallbackQueued || !_isLoaded) return;
        _viewportFallbackQueued = true;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _viewportFallbackQueued = false;
            if (!_isLoaded || !_trackingViewport || _hasViewportSample) return;
            _hasViewportSample = true;
            _isInEffectiveViewport = true;
            _isDirectlyVisible = false;
            RestartLoad();
        }))
        {
            _viewportFallbackQueued = false;
        }
    }

    private void OnEffectiveViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
    {
        if (!_trackingViewport) return;
        // ListView recycle / scroll-off: keep a small prefetch/hysteresis band around the
        // viewport so scrolling 1px past the edge does not churn CompositionSurfaceBrush & Placeholder.
        var viewport = args.EffectiveViewport;
        var directlyVisible = viewport.Width > 0 && viewport.Height > 0;
        var visible = directlyVisible
            || (Math.Abs(args.BringIntoViewDistanceY) <= ViewportHysteresisMargin
                && Math.Abs(args.BringIntoViewDistanceX) <= ViewportHysteresisMargin);
        var firstSample = !_hasViewportSample;
        _hasViewportSample = true;
        var wasDirectlyVisible = _isDirectlyVisible;
        _isDirectlyVisible = directlyVisible;

        if (!firstSample && (directlyVisible != wasDirectlyVisible || _isInEffectiveViewport != visible))
        {
            _loader.NotifyScrollActivity();
        }

        if (!firstSample && _isInEffectiveViewport == visible)
        {
            // Dynamic priority promotion: image scrolled from the 360px prefetch band into the
            // actual visible screen while its Low-priority decode is still queued.
            if (visible
                && directlyVisible
                && !wasDirectlyVisible
                && _loadCancellation is not null
                && _inFlightPriority > WorkPriority.High)
            {
                _inFlightPriority = WorkPriority.High;
                _surfaces.TryPromoteLoad(_inFlightSource, _inFlightEffectiveDecodeWidth, WorkPriority.High);
                if (!string.IsNullOrWhiteSpace(_inFlightFallbackSource))
                {
                    _surfaces.TryPromoteLoad(_inFlightFallbackSource, _inFlightEffectiveDecodeWidth, WorkPriority.High);
                }
            }

            return;
        }

        _isInEffectiveViewport = visible;
        if (visible)
        {
            RestartLoad();
        }
        else
        {
            // Drop GPU lease while far offscreen so LRU can dispose the CompositionDrawingSurface.
            ReleaseImage();
            UpdatePlaceholder();
        }
    }

    private void OnGpuCacheInvalidated(object? sender, EventArgs args)
    {
        void Reload()
        {
            if (!_isLoaded) return;
            ReleaseImage();
            RestartLoad();
        }

        if (DispatcherQueue.HasThreadAccess) Reload();
        else DispatcherQueue.TryEnqueue(Reload);
    }

    private int ResolveEffectiveDecodeWidth(int requestedWidth)
    {
        if (requestedWidth <= 0)
        {
            return 0;
        }

        var layoutWidth = _arrangedSize.X > 1f
            ? _arrangedSize.X
            : (!double.IsNaN(Width) && Width > 0
                ? Width
                : (!double.IsNaN(MaxWidth) && double.IsFinite(MaxWidth) && MaxWidth > 0 ? MaxWidth : 0));
        if (_arrangedSize.X <= 1f
            && ReservedAspectRatio > 0
            && !double.IsNaN(MaxHeight) && double.IsFinite(MaxHeight) && MaxHeight > 0)
        {
            var heightBoundWidth = MaxHeight * ReservedAspectRatio;
            layoutWidth = layoutWidth > 0 ? Math.Min(layoutWidth, heightBoundWidth) : heightBoundWidth;
        }
        var scale = XamlRoot?.RasterizationScale ?? 1.0;
        return ImageDecodePolicy.ResolveDecodeWidth(requestedWidth, layoutWidth, scale);
    }

    private void RestartLoad(bool preserveCurrentSurfaceOnUpgrade = false)
    {
        var source = Source;
        var fallbackSource = FallbackSource;
        var requestedWidth = DecodeWidth;
        TrackViewport(_isLoaded && PauseWhenOffscreen && !string.IsNullOrWhiteSpace(source) && requestedWidth > 0);

        if (_trackingViewport && !_hasViewportSample)
        {
            ScheduleViewportFallback();
            return;
        }

        if (!_isLoaded || !_isInEffectiveViewport || string.IsNullOrWhiteSpace(source) || requestedWidth <= 0)
        {
            ReleaseImage();
            if (string.IsNullOrWhiteSpace(source)) SetNaturalSize(0, 0);
            UpdatePlaceholder();
            return;
        }

        var effectiveWidth = ResolveEffectiveDecodeWidth(requestedWidth);
        var sameIdentity = string.Equals(_activeSource, source, StringComparison.Ordinal)
            && string.Equals(_activeFallbackSource, fallbackSource, StringComparison.Ordinal);

        // Already displaying this source at an equal or higher decode bucket — avoid churn.
        if (_lease is not null
            && sameIdentity
            && _activeDecodeWidth == requestedWidth
            && _activeEffectiveDecodeWidth >= effectiveWidth)
        {
            return;
        }

        // Cancel any obsolete in-flight async request without clearing the currently displayed surface yet.
        CancelInFlightLoad();

        // Fast path: CompositionDrawingSurface (exact or higher tier) is already cached.
        // Swap the brush surface synchronously on the UI thread in <0.01ms with zero D2D flush.
        if (_surfaces.TryAcquireCached(source, effectiveWidth, out var cached, out var surfaceRequest)
            && cached is not null
            && cached.TryGetSurface(out var cachedSurface, out var cachedPixels, out var cachedTierWidth)
            && cachedSurface is not null)
        {
            var resolvedTier = Math.Max(effectiveWidth, cachedTierWidth);
            ApplySurface(cached, cachedSurface, cachedPixels, source, fallbackSource, requestedWidth, resolvedTier, animate: false);
            return;
        }

        cached?.Dispose();

        // In-place DPI/resize bucket upgrade keeps the lower-tier surface visible (no placeholder flash)
        // until the sharper tier is ready.
        var keepCurrentSurface = preserveCurrentSurfaceOnUpgrade && _lease is not null && sameIdentity;
        if (!keepCurrentSurface)
        {
            ReleaseImage();
            SetNaturalSize(0, 0);
            UpdatePlaceholder();
        }

        EnsureCompositionVisual();
        if (_compositor is null)
        {
            return;
        }

        IsLoading = !keepCurrentSurface;
        var priority = _isDirectlyVisible ? WorkPriority.High : WorkPriority.Low;
        _inFlightSource = source;
        _inFlightFallbackSource = fallbackSource;
        _inFlightEffectiveDecodeWidth = effectiveWidth;
        _inFlightPriority = priority;
        _loadCancellation = new CancellationTokenSource();
        _ = LoadAsync(source, fallbackSource, requestedWidth, effectiveWidth, surfaceRequest,
            priority, keepCurrentSurface, _loadCancellation);
    }

    private async Task LoadAsync(
        string source,
        string? fallbackSource,
        int requestedDecodeWidth,
        int effectiveDecodeWidth,
        ImageSurfaceCache.SurfaceKey? surfaceRequest,
        WorkPriority priority,
        bool isInPlaceUpgrade,
        CancellationTokenSource request)
    {
        ImageSurfaceCache.SurfaceLease? lease = null;
        var applied = false;
        try
        {
            var compositor = _compositor;
            if (compositor is null)
            {
                return;
            }

            lease = await _surfaces
                .LoadMissingAsync(surfaceRequest, compositor, priority, request.Token)
                .ConfigureAwait(true);

            if (lease is null
                && !string.IsNullOrWhiteSpace(fallbackSource)
                && !string.Equals(source, fallbackSource, StringComparison.OrdinalIgnoreCase))
            {
                var fallbackPriority = _isDirectlyVisible ? WorkPriority.High : priority;
                lease = await _surfaces
                    .LoadSurfaceAsync(fallbackSource, effectiveDecodeWidth, compositor, fallbackPriority, request.Token)
                    .ConfigureAwait(true);
            }

            if (lease is null
                || !CanApply(request, source, fallbackSource, requestedDecodeWidth)
                || !lease.TryGetSurface(out var surface, out var pixels, out var tierWidth)
                || surface is null)
            {
                return;
            }

            applied = true;
            var resolvedTier = Math.Max(effectiveDecodeWidth, tierWidth);
            ApplySurface(
                lease,
                surface,
                pixels,
                source,
                fallbackSource,
                requestedDecodeWidth,
                resolvedTier,
                animate: EnableFadeIn && !isInPlaceUpgrade);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            HandleSurfaceError(ex);
        }
        finally
        {
            if (!applied)
            {
                lease?.Dispose();
            }

            if (ReferenceEquals(_loadCancellation, request))
            {
                _loadCancellation = null;
                _inFlightSource = null;
                _inFlightFallbackSource = null;
                _inFlightEffectiveDecodeWidth = 0;
                _inFlightPriority = WorkPriority.Low;
                IsLoading = false;
            }

            request.Dispose();
        }
    }

    private bool CanApply(
        CancellationTokenSource request,
        string source,
        string? fallbackSource,
        int decodeWidth)
        => !request.IsCancellationRequested
           && ReferenceEquals(_loadCancellation, request)
           && string.Equals(Source, source, StringComparison.Ordinal)
           && string.Equals(FallbackSource, fallbackSource, StringComparison.Ordinal)
           && DecodeWidth == decodeWidth
           && _isLoaded
           && _isInEffectiveViewport;

    private void ApplySurface(
        ImageSurfaceCache.SurfaceLease lease,
        CompositionDrawingSurface surface,
        Windows.Graphics.Imaging.BitmapSize pixels,
        string sourceKey,
        string? fallbackKey,
        int decodeWidth,
        int effectiveDecodeWidth,
        bool animate)
    {
        ImageSurfaceCache.SurfaceLease? previousLease = null;
        try
        {
            EnsureCompositionVisual();
            if (_spriteVisual is null || _surfaceBrush is null)
            {
                return;
            }

            if (!animate)
            {
                _spriteVisual.StopAnimation(nameof(_spriteVisual.Opacity));
                _spriteVisual.Opacity = 1f;
            }

            // Swap CompositionDrawingSurface atomically before releasing previous lease.
            _surfaceBrush.Surface = surface;
            previousLease = _lease;
            _lease = lease;
            _activeSource = sourceKey;
            _activeFallbackSource = fallbackKey;
            _activeDecodeWidth = decodeWidth;
            _activeEffectiveDecodeWidth = effectiveDecodeWidth;
            SetNaturalSize(pixels.Width, pixels.Height);
            if (animate && FadeInDuration > TimeSpan.Zero)
            {
                StartFadeIn();
            }
            else
            {
                _spriteVisual.Opacity = 1f;
            }
        }
        catch (Exception ex)
        {
            HandleSurfaceError(ex);
        }
        finally
        {
            previousLease?.Dispose();
            if (!ReferenceEquals(_lease, lease)) lease.Dispose();
            UpdatePlaceholder();
        }
    }

    private void HandleSurfaceError(Exception ex)
    {
        // Surface allocation can fail during a display/device change. Let the
        // existing device recovery path recreate the textures and rebind rows.
        System.Diagnostics.Debug.WriteLine($"[Win2D] Composition image surface unavailable: {ex.Message}");
        var device = _loader.Device;
        if (device.IsDeviceLost()) device.RaiseDeviceLost();
    }

    private void SetNaturalSize(double width, double height)
    {
        if (width == _naturalWidth && height == _naturalHeight) return;
        _naturalWidth = width;
        _naturalHeight = height;
        if (ReservedAspectRatio <= 0 && (double.IsNaN(Width) || double.IsNaN(Height))) InvalidateMeasure();
    }

    private void CancelInFlightLoad()
    {
        var cancellation = Interlocked.Exchange(ref _loadCancellation, null);
        _inFlightSource = null;
        _inFlightFallbackSource = null;
        _inFlightEffectiveDecodeWidth = 0;
        _inFlightPriority = WorkPriority.Low;
        if (cancellation is not null)
        {
            cancellation.Cancel();
            IsLoading = false;
        }
    }

    private void ReleaseImage()
    {
        CancelInFlightLoad();
        _resolutionDebounceTimer?.Stop();

        if (_lease is null) return;
        if (_spriteVisual is not null)
        {
            _spriteVisual.StopAnimation(nameof(_spriteVisual.Opacity));
            _spriteVisual.Opacity = 1f;
        }

        if (_surfaceBrush is not null)
        {
            _surfaceBrush.Surface = null;
        }

        _lease.Dispose();
        _lease = null;
        _activeSource = null;
        _activeFallbackSource = null;
        _activeDecodeWidth = 0;
        _activeEffectiveDecodeWidth = 0;
        // Keep the aspect ratio until the source changes. Scrolling a row out of
        // view or switching tabs must not resize it back to its placeholder.
    }

    private void UpdatePlaceholder()
    {
        var show = ShowPlaceholder && _lease is null && !string.IsNullOrWhiteSpace(Source);
        var target = show ? Visibility.Visible : Visibility.Collapsed;
        if (Placeholder.Visibility != target)
        {
            Placeholder.Visibility = target;
        }
    }

    private void StartFadeIn()
    {
        if (_spriteVisual is null || _compositor is null)
        {
            return;
        }

        var fade = _compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f);
        fade.Duration = FadeInDuration;
        _spriteVisual.StartAnimation(nameof(_spriteVisual.Opacity), fade);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var hasExplicitWidth = !double.IsNaN(Width);
        var hasExplicitHeight = !double.IsNaN(Height);
        if (hasExplicitWidth && hasExplicitHeight)
        {
            var explicitSize = new Size(Width, Height);
            RootGrid.Measure(explicitSize);
            return explicitSize;
        }

        var ratio = ReservedAspectRatio;
        if (ratio > 0 && double.IsFinite(ratio))
        {
            var width = hasExplicitWidth ? Width : Math.Min(availableSize.Width, MaxWidth);
            var height = hasExplicitHeight ? Height : Math.Min(availableSize.Height, MaxHeight);
            width = Math.Min(width, height * ratio);
            if (!double.IsFinite(width)) width = 200;
            var reserved = new Size(Math.Max(0, width), Math.Max(0, width / ratio));
            RootGrid.Measure(reserved);
            return reserved;
        }

        if (_naturalWidth <= 0 || _naturalHeight <= 0)
        {
            // ScrollViewer / ContentDialog pass infinite available size — never measure to 0×0.
            var fallbackW = !double.IsNaN(MinWidth) && MinWidth > 0 ? MinWidth : 200;
            var fallbackH = !double.IsNaN(MinHeight) && MinHeight > 0 ? MinHeight : 160;
            var w = hasExplicitWidth
                ? Width
                : double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
                    ? fallbackW
                    : availableSize.Width;
            var h = hasExplicitHeight
                ? Height
                : double.IsInfinity(availableSize.Height) || availableSize.Height <= 0
                    ? fallbackH
                    : availableSize.Height;
            if (!double.IsNaN(MaxWidth) && !double.IsInfinity(MaxWidth))
            {
                w = Math.Min(w, MaxWidth);
            }

            if (!double.IsNaN(MaxHeight) && !double.IsInfinity(MaxHeight))
            {
                h = Math.Min(h, MaxHeight);
            }

            var placeholder = new Size(Math.Max(1, w), Math.Max(1, h));
            RootGrid.Measure(placeholder);
            return placeholder;
        }

        var maxW = availableSize.Width;
        if (!double.IsNaN(MaxWidth))
        {
            maxW = Math.Min(maxW, MaxWidth);
        }

        if (hasExplicitWidth)
        {
            maxW = Width;
        }

        var maxH = availableSize.Height;
        if (!double.IsNaN(MaxHeight))
        {
            maxH = Math.Min(maxH, MaxHeight);
        }

        if (hasExplicitHeight)
        {
            maxH = Height;
        }

        if (double.IsInfinity(maxW) || maxW <= 0)
        {
            maxW = _naturalWidth;
        }

        if (double.IsInfinity(maxH) || maxH <= 0)
        {
            maxH = _naturalHeight;
        }

        Size desired;
        if (Stretch == Stretch.Fill)
        {
            desired = new Size(maxW, maxH);
        }
        else if (Stretch == Stretch.None)
        {
            desired = new Size(
                Math.Min(_naturalWidth, maxW),
                Math.Min(_naturalHeight, maxH));
        }
        else
        {
            var scaleX = maxW / _naturalWidth;
            var scaleY = maxH / _naturalHeight;
            var scale = Stretch == Stretch.UniformToFill
                ? Math.Max(scaleX, scaleY)
                : Math.Min(scaleX, scaleY);
            if (Stretch == Stretch.Uniform
                && double.IsInfinity(availableSize.Width)
                && double.IsInfinity(availableSize.Height))
            {
                scale = Math.Min(1, scale);
            }

            desired = new Size(_naturalWidth * scale, _naturalHeight * scale);
        }

        if (hasExplicitWidth)
        {
            desired.Width = Width;
        }

        if (hasExplicitHeight)
        {
            desired.Height = Height;
        }

        RootGrid.Measure(desired);
        return desired;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        RootGrid.Arrange(new Rect(0, 0, finalSize.Width, finalSize.Height));

        var newSize = new Vector2((float)finalSize.Width, (float)finalSize.Height);
        if (newSize != _arrangedSize)
        {
            var grew = newSize.X > _arrangedSize.X + 0.5f;
            _arrangedSize = newSize;
            UpdateVisualClip();
            if (grew)
            {
                MaybeScheduleResolutionUpgrade();
            }
        }

        return finalSize;
    }
}
