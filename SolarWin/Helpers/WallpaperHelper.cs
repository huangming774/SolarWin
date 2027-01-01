using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.UI;

namespace SolarWin.Helpers;

/// <summary>App wallpaper: image path, opacity, blur strength, glass / frosted overlay.</summary>
public enum WallpaperEffectMode
{
    /// <summary>Image only (opacity applies).</summary>
    None = 0,

    /// <summary>Liquid glass — translucent acrylic, more of the wallpaper shows through.</summary>
    Glass = 1,

    /// <summary>Frosted / matte — denser tint, softer wash over the image.</summary>
    Frosted = 2,
}

/// <summary>
/// Persist + apply custom wallpaper behind shell content.
/// Local image is decoded with Win2D into a <see cref="CanvasImageSource"/> (GPU surface)
/// instead of a full-size <c>BitmapImage</c> in RAM.
/// </summary>
public static class WallpaperHelper
{
    private const string PathKey = "WallpaperPath";
    private const string OpacityKey = "WallpaperOpacity";
    private const string BlurKey = "WallpaperBlur";
    private const string EffectKey = "WallpaperEffect";
    private const string EnabledKey = "WallpaperEnabled";

    /// <summary>Max long edge for full-window wallpaper (keeps VRAM reasonable for 4K/8K sources).</summary>
    private const int FullMaxEdge = 2560;

    /// <summary>Hard upper bound on decoded pixel dimensions even if callers request larger.</summary>
    private const int HardDecodeMaxEdge = 3840;

    /// <summary>Settings page thumbnail long edge.</summary>
    private const int PreviewMaxEdge = 480;

    private readonly record struct LoadKey(string Path, DateTime WriteUtc, int MaxEdge, bool IsPreview, int BlurKey);

    private static readonly object CacheGate = new();
    private static readonly Dictionary<LoadKey, Task<ImageSource?>> InflightLoads = new();
    private static string? _cachedPath;
    private static DateTime _cachedWriteUtc;
    private static CanvasImageSource? _fullImageSource;
    private static int _fullEdge;
    private static int _fullBlurKey;
    private static CanvasImageSource? _previewImageSource;
    private static int _previewEdge;
    private static int _previewBlurKey;
    private static int _applyGeneration;

    public static event EventHandler? Changed;

    public static string WallpaperDirectory => Path.Combine(AppPaths.RootDirectory, "wallpaper");

    public static bool IsEnabled
    {
        get => SettingsStore.GetString(EnabledKey) is "1";
        set => SettingsStore.SetString(EnabledKey, value ? "1" : "0");
    }

    public static string? ImagePath
    {
        get => SettingsStore.GetString(PathKey);
        set => SettingsStore.SetString(PathKey, value ?? string.Empty);
    }

    /// <summary>Wallpaper image opacity 0–100 (default 100).</summary>
    public static double OpacityPercent
    {
        get => ClampPercent(ParseDouble(SettingsStore.GetString(OpacityKey), 100));
        set => SettingsStore.SetString(OpacityKey, ClampPercent(value).ToString("0"));
    }

    /// <summary>Blur / frost strength 0–100 (default 40).</summary>
    public static double BlurPercent
    {
        get => ClampPercent(ParseDouble(SettingsStore.GetString(BlurKey), 40));
        set => SettingsStore.SetString(BlurKey, ClampPercent(value).ToString("0"));
    }

    public static WallpaperEffectMode EffectMode
    {
        get
        {
            var raw = SettingsStore.GetString(EffectKey);
            if (int.TryParse(raw, out var n) && Enum.IsDefined(typeof(WallpaperEffectMode), n))
            {
                return (WallpaperEffectMode)n;
            }

            return WallpaperEffectMode.Glass;
        }
        set => SettingsStore.SetString(EffectKey, ((int)value).ToString());
    }

    private static string? _hasImageCachedPath;
    private static bool _hasImageCachedResult;

    public static bool HasImage
    {
        get
        {
            var p = ImagePath;
            if (string.IsNullOrWhiteSpace(p)) return false;
            lock (CacheGate)
            {
                if (string.Equals(_hasImageCachedPath, p, StringComparison.Ordinal))
                {
                    return _hasImageCachedResult;
                }

                var exists = File.Exists(p);
                _hasImageCachedPath = p;
                _hasImageCachedResult = exists;
                return exists;
            }
        }
    }

    public static void NotifyChanged() => Changed?.Invoke(null, EventArgs.Empty);

    private static void ResetGpuCache()
    {
        lock (CacheGate)
        {
            _hasImageCachedPath = null;
            _hasImageCachedResult = false;
            _fullImageSource = null;
            _previewImageSource = null;
            _fullEdge = 0;
            _fullBlurKey = -1;
            _previewEdge = 0;
            _previewBlurKey = -1;
            _cachedPath = null;
            _cachedWriteUtc = default;
        }
    }

    /// <summary>
    /// Copy a user-picked file into the app data folder and enable wallpaper.
    /// </summary>
    public static string InstallImage(string sourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("找不到所选图片", sourcePath);
        }

        Directory.CreateDirectory(WallpaperDirectory);
        var fullSource = Path.GetFullPath(sourcePath);
        var ext = Path.GetExtension(fullSource);
        if (string.IsNullOrWhiteSpace(ext) || ext.Length > 8)
        {
            ext = ".jpg";
        }

        var dest = Path.GetFullPath(Path.Combine(WallpaperDirectory, "current" + ext.ToLowerInvariant()));
        var tempPath = Path.Combine(WallpaperDirectory, $"current.{Guid.NewGuid():N}.tmp");
        try
        {
            // Copy to a temporary file and atomically replace destination BEFORE cleaning up any
            // previous current.* variants, so a failed copy (or re-picking current.*) never loses the wallpaper.
            File.Copy(fullSource, tempPath, overwrite: true);
            File.Move(tempPath, dest, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // ignore temp cleanup failure
            }
        }

        try
        {
            foreach (var old in Directory.EnumerateFiles(WallpaperDirectory, "current.*"))
            {
                if (string.Equals(Path.GetFullPath(old), dest, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    File.Delete(old);
                }
                catch
                {
                    // ignore locked
                }
            }
        }
        catch
        {
            // ignore
        }

        ResetGpuCache();
        ImagePath = dest;
        IsEnabled = true;
        NotifyChanged();
        return dest;
    }

    public static void ClearImage()
    {
        IsEnabled = false;
        var p = ImagePath;
        ImagePath = string.Empty;
        ResetGpuCache();
        try
        {
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
            {
                File.Delete(p);
            }
        }
        catch
        {
            // ignore
        }

        NotifyChanged();
    }

    /// <summary>GPU-backed preview for settings (long edge ≤ <paramref name="maxEdge"/>).</summary>
    public static Task<ImageSource?> CreatePreviewImageSourceAsync(int maxEdge = PreviewMaxEdge)
        => GetOrCreateImageSourceAsync(Math.Clamp(maxEdge, 64, 1024), isPreview: true, blurAmount: 0f);

    /// <summary>
    /// Paint wallpaper layers on the main window host.
    /// <paramref name="image"/> is the full-bleed picture;
    /// <paramref name="effectOverlay"/> is glass/frost acrylic;
    /// <paramref name="blurWash"/> is an extra soft wash driven by the blur slider.
    /// </summary>
    public static void ApplyToLayers(
        Image? image,
        Border? effectOverlay,
        Border? blurWash,
        Panel? contentRoot,
        Window? window)
    {
        var enabled = IsEnabled && HasImage;
        var generation = Interlocked.Increment(ref _applyGeneration);

        var blur = BlurPercent / 100.0;
        var mode = EffectMode;
        var gpuBlurAmount = ResolveGpuBlurAmount(mode, blur);

        if (image is not null)
        {
            if (enabled)
            {
                image.Opacity = OpacityPercent / 100.0;
                image.Visibility = Visibility.Visible;
                _ = ApplyImageSourceAsync(image, generation, gpuBlurAmount);
            }
            else
            {
                image.Source = null;
                image.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            enabled = false;
        }

        var isDark = contentRoot?.ActualTheme == ElementTheme.Dark
                     || (contentRoot?.ActualTheme == ElementTheme.Default
                         && Application.Current.RequestedTheme == ApplicationTheme.Dark);

        if (blurWash is not null)
        {
            // Real Gaussian blur is now baked once on the GPU into the wallpaper surface;
            // keep only a lightweight contrast wash when blur > 0 so text stays legible.
            if (enabled && blur > 0.01)
            {
                var alpha = (byte)Math.Clamp((int)(blur * (mode == WallpaperEffectMode.Frosted ? 90 : 52)), 0, 140);
                var c = isDark
                    ? Color.FromArgb(alpha, 16, 20, 28)
                    : Color.FromArgb(alpha, 255, 255, 255);
                blurWash.Background = new SolidColorBrush(c);
                blurWash.Visibility = Visibility.Visible;
            }
            else
            {
                blurWash.Background = null;
                blurWash.Visibility = Visibility.Collapsed;
            }
        }

        if (effectOverlay is not null)
        {
            if (enabled && mode is WallpaperEffectMode.Glass or WallpaperEffectMode.Frosted)
            {
                effectOverlay.Background = CreateEffectBrush(mode, blur, isDark);
                effectOverlay.Visibility = Visibility.Visible;
            }
            else
            {
                effectOverlay.Background = null;
                effectOverlay.Visibility = Visibility.Collapsed;
            }
        }

        // When wallpaper is active, drop Mica so the custom image is visible.
        if (window is not null)
        {
            try
            {
                if (enabled)
                {
                    if (window.SystemBackdrop is not null) window.SystemBackdrop = null;
                }
                else if (window.SystemBackdrop is not MicaBackdrop)
                {
                    window.SystemBackdrop = new MicaBackdrop();
                }
            }
            catch
            {
                // SystemBackdrop optional on some hosts
            }
        }

        if (contentRoot is not null)
        {
            contentRoot.Background = enabled
                ? new SolidColorBrush(Colors.Transparent)
                : null;
        }
    }

    private static float ResolveGpuBlurAmount(WallpaperEffectMode mode, double blur01)
    {
        var baseBlur = mode switch
        {
            WallpaperEffectMode.Frosted => 10.0,
            WallpaperEffectMode.Glass => 4.0,
            _ => 0.0,
        };
        var sliderBlur = Math.Clamp(blur01, 0, 1) * 18.0;
        return (float)Math.Clamp(baseBlur + sliderBlur, 0, 26);
    }

    private static async Task ApplyImageSourceAsync(Image target, int generation, float blurAmount)
    {
        try
        {
            var source = await GetOrCreateImageSourceAsync(FullMaxEdge, isPreview: false, blurAmount)
                .ConfigureAwait(true);
            if (generation != Volatile.Read(ref _applyGeneration) || source is null)
            {
                return;
            }

            target.Source = source;
            target.Opacity = OpacityPercent / 100.0;
            target.Visibility = Visibility.Visible;
        }
        catch
        {
            if (generation == Volatile.Read(ref _applyGeneration))
            {
                target.Source = null;
                target.Visibility = Visibility.Collapsed;
            }
        }
    }

    private static Task<ImageSource?> GetOrCreateImageSourceAsync(int maxEdge, bool isPreview, float blurAmount)
    {
        if (!HasImage)
        {
            return Task.FromResult<ImageSource?>(null);
        }

        var boundedEdge = Math.Clamp(maxEdge, 64, HardDecodeMaxEdge);
        var path = ImagePath!;
        DateTime writeUtc;
        try
        {
            writeUtc = File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            return Task.FromResult<ImageSource?>(null);
        }

        var blurKey = (int)Math.Round(Math.Clamp(blurAmount, 0f, 32f) * 2f);
        var loadKey = new LoadKey(path.ToUpperInvariant(), writeUtc, boundedEdge, isPreview, blurKey);

        lock (CacheGate)
        {
            if (string.Equals(_cachedPath, path, StringComparison.OrdinalIgnoreCase)
                && _cachedWriteUtc == writeUtc)
            {
                if (isPreview && _previewImageSource is not null && _previewEdge == boundedEdge && _previewBlurKey == blurKey)
                {
                    return Task.FromResult<ImageSource?>(_previewImageSource);
                }

                if (!isPreview && _fullImageSource is not null && _fullEdge == boundedEdge && _fullBlurKey == blurKey)
                {
                    return Task.FromResult<ImageSource?>(_fullImageSource);
                }
            }
            else
            {
                // Path/mtime changed — drop both sizes.
                _fullImageSource = null;
                _previewImageSource = null;
                _fullEdge = 0;
                _fullBlurKey = -1;
                _previewEdge = 0;
                _previewBlurKey = -1;
            }

            if (InflightLoads.TryGetValue(loadKey, out var inflight))
            {
                return inflight;
            }

            var task = DecodeAndCacheImageSourceAsync(loadKey, path, writeUtc, boundedEdge, isPreview, blurAmount, blurKey);
            InflightLoads[loadKey] = task;
            return task;
        }
    }

    private static async Task<ImageSource?> DecodeAndCacheImageSourceAsync(
        LoadKey loadKey,
        string path,
        DateTime writeUtc,
        int boundedEdge,
        bool isPreview,
        float blurAmount,
        int blurKey)
    {
        CanvasBitmap? bitmap = null;
        try
        {
            // Decode and pre-scale via WIC BitmapDecoder off the UI thread so an 8K wallpaper
            // decodes directly to <= boundedEdge (<= 3840px) instead of allocating a 126+ MB texture.
            var decoded = await Task.Run(async () =>
            {
                using var fileStream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 32 * 1024,
                    useAsync: true);
                using var winrtStream = fileStream.AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(winrtStream);
                var srcW = decoder.OrientedPixelWidth;
                var srcH = decoder.OrientedPixelHeight;
                if (srcW == 0 || srcH == 0)
                {
                    return ((byte[]?)null, 0, 0);
                }

                var decodeScale = Math.Min(1.0, boundedEdge / (double)Math.Max(srcW, srcH));
                var targetW = Math.Max(1u, (uint)Math.Round(srcW * decodeScale));
                var targetH = Math.Max(1u, (uint)Math.Round(srcH * decodeScale));
                var transform = new BitmapTransform
                {
                    ScaledWidth = targetW,
                    ScaledHeight = targetH,
                    InterpolationMode = BitmapInterpolationMode.Fant,
                };
                var pixelData = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage);
                return (pixelData.DetachPixelData(), (int)targetW, (int)targetH);
            }).ConfigureAwait(true);

            if (decoded.Item1 is not { Length: > 0 } pixels || decoded.Item2 <= 0 || decoded.Item3 <= 0)
            {
                return null;
            }

            var dispW = (float)decoded.Item2;
            var dispH = (float)decoded.Item3;
            var device = CanvasDevice.GetSharedDevice();
            bitmap = CanvasBitmap.CreateFromBytes(
                device,
                pixels,
                decoded.Item2,
                decoded.Item3,
                DirectXPixelFormat.B8G8R8A8UIntNormalized);

            var imageSource = new CanvasImageSource(device, dispW, dispH, 96);
            if (blurAmount > 0.25f)
            {
                // Bake Gaussian blur ONCE on the GPU into the cached surface instead of paying
                // a full-window live AcrylicBrush blur pass on every scroll/navigation frame.
                using var blurEffect = new GaussianBlurEffect
                {
                    Source = bitmap,
                    BlurAmount = blurAmount,
                    BorderMode = EffectBorderMode.Hard,
                    Optimization = EffectOptimization.Speed,
                };
                using var session = imageSource.CreateDrawingSession(Color.FromArgb(0, 0, 0, 0));
                session.DrawImage(blurEffect);
            }
            else
            {
                using var session = imageSource.CreateDrawingSession(Color.FromArgb(0, 0, 0, 0));
                session.DrawImage(bitmap, new Rect(0, 0, dispW, dispH));
            }

            lock (CacheGate)
            {
                _cachedPath = path;
                _cachedWriteUtc = writeUtc;
                if (isPreview)
                {
                    _previewImageSource = imageSource;
                    _previewEdge = boundedEdge;
                    _previewBlurKey = blurKey;
                }
                else
                {
                    _fullImageSource = imageSource;
                    _fullEdge = boundedEdge;
                    _fullBlurKey = blurKey;
                }
            }

            return imageSource;
        }
        finally
        {
            lock (CacheGate)
            {
                InflightLoads.Remove(loadKey);
            }

            // Surface already holds a GPU copy; free the intermediate texture.
            bitmap?.Dispose();
        }
    }

    public static Brush CreateEffectBrush(WallpaperEffectMode mode, double blur01, bool isDark)
    {
        blur01 = Math.Clamp(blur01, 0, 1);
        // Blur is baked once into the GPU wallpaper surface; a static tint veil avoids
        // re-running full-window In-App Acrylic blur shaders on every scrolling frame.
        if (mode == WallpaperEffectMode.Glass)
        {
            var alpha = (byte)Math.Clamp((int)(0x38 + blur01 * 0x2C), 0x28, 0x80);
            return new SolidColorBrush(isDark
                ? Color.FromArgb(alpha, 20, 26, 38)
                : Color.FromArgb(alpha, 236, 244, 255));
        }

        var frostAlpha = (byte)Math.Clamp((int)(0x74 + blur01 * 0x3C), 0x60, 0xC8);
        return new SolidColorBrush(isDark
            ? Color.FromArgb(frostAlpha, 24, 28, 36)
            : Color.FromArgb(frostAlpha, 245, 246, 249));
    }

    private static double ParseDouble(string? raw, double fallback)
        => double.TryParse(raw, out var v) ? v : fallback;

    private static double ClampPercent(double v) => Math.Clamp(v, 0, 100);
}
