using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace SolarWin.Helpers;

/// <summary>
/// Unified DirectComposition GPU motion primitives.
/// Animates only compositor-thread properties (<c>Visual.Opacity</c>, <c>Visual.Scale</c>,
/// and <c>Translation</c> via <see cref="ElementCompositionPreview.SetIsTranslationEnabled"/>),
/// keeping XAML layout (Width/Height/Margin) untouched at 240Hz and respecting system
/// <see cref="UISettings.AnimationsEnabled"/> accessibility preferences.
/// </summary>
internal static class CompositionMotion
{
    private static readonly UISettings UiSettings = new();

    internal static bool IsEnabled
    {
        get
        {
            try
            {
                return UiSettings.AnimationsEnabled;
            }
            catch
            {
                return true;
            }
        }
    }

    internal static void FadeIn(UIElement? element, int durationMs = 160)
    {
        if (element is null || !IsEnabled || durationMs <= 0)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var easing = CreateDecelerateEasing(compositor);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, easing);
        fade.Duration = TimeSpan.FromMilliseconds(durationMs);

        visual.StartAnimation(nameof(visual.Opacity), fade);
    }

    internal static void SlideFadeIn(UIElement? element, float fromX, float fromY, int durationMs)
    {
        if (element is null || !IsEnabled || durationMs <= 0)
        {
            return;
        }

        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var easing = CreateDecelerateEasing(compositor);
        var duration = TimeSpan.FromMilliseconds(durationMs);

        var translate = compositor.CreateVector3KeyFrameAnimation();
        translate.InsertKeyFrame(0f, new Vector3(fromX, fromY, 0f));
        translate.InsertKeyFrame(1f, Vector3.Zero, easing);
        translate.Duration = duration;

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, easing);
        fade.Duration = duration;

        visual.StartAnimation("Translation", translate);
        visual.StartAnimation(nameof(visual.Opacity), fade);
    }

    internal static void ScaleFadeIn(UIElement? element, float fromScale, int durationMs)
    {
        if (element is null || !IsEnabled || durationMs <= 0)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var easing = CreateDecelerateEasing(compositor);
        var duration = TimeSpan.FromMilliseconds(durationMs);

        ApplyCenterPoint(element, visual);

        var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(0f, new Vector3(fromScale, fromScale, 1f));
        scale.InsertKeyFrame(1f, Vector3.One, easing);
        scale.Duration = duration;

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, easing);
        fade.Duration = duration;

        visual.StartAnimation(nameof(visual.Scale), scale);
        visual.StartAnimation(nameof(visual.Opacity), fade);
    }

    internal static void SpringPulse(UIElement? element, float peakScale = 1.2f, int durationMs = 160)
    {
        if (element is null || !IsEnabled || durationMs <= 0)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var easeOut = CreateDecelerateEasing(compositor);

        ApplyCenterPoint(element, visual);

        var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(0f, Vector3.One);
        scale.InsertKeyFrame(0.38f, new Vector3(peakScale, peakScale, 1f), easeOut);
        scale.InsertKeyFrame(0.74f, new Vector3(0.94f, 0.94f, 1f), easeOut);
        scale.InsertKeyFrame(1f, Vector3.One, easeOut);
        scale.Duration = TimeSpan.FromMilliseconds(durationMs);

        visual.StartAnimation(nameof(visual.Scale), scale);
    }

    private static void ApplyCenterPoint(UIElement element, Visual visual)
    {
        if (element is FrameworkElement fe)
        {
            var w = fe.ActualWidth > 0 ? (float)fe.ActualWidth : (float)fe.DesiredSize.Width;
            var h = fe.ActualHeight > 0 ? (float)fe.ActualHeight : (float)fe.DesiredSize.Height;
            if (w > 0 && h > 0)
            {
                visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            }
        }
    }

    private static CubicBezierEasingFunction CreateDecelerateEasing(Compositor compositor)
        => compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.16f, 1f),
            new Vector2(0.3f, 1f));
}
