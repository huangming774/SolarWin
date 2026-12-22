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

    internal static void FadeIn(UIElement? element, int durationMs = 160, int delayMs = 0)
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
        ApplyDelay(fade, delayMs);

        visual.StartAnimation(nameof(visual.Opacity), fade);
    }

    /// <summary>Fades to fully transparent. Callers own the follow-up state change (collapse, content swap).</summary>
    internal static void FadeOut(UIElement? element, int durationMs = 150)
    {
        if (element is null || !IsEnabled || durationMs <= 0)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var easing = CreateDecelerateEasing(compositor);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, visual.Opacity);
        fade.InsertKeyFrame(1f, 0f, easing);
        fade.Duration = TimeSpan.FromMilliseconds(durationMs);

        visual.StartAnimation(nameof(visual.Opacity), fade);
    }

    /// <summary>Drops any running opacity animation and restores the element to fully opaque.</summary>
    internal static void ResetOpacity(UIElement? element)
    {
        if (element is null)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation(nameof(visual.Opacity));
        visual.Opacity = 1f;
    }

    internal static void SlideFadeIn(UIElement? element, float fromX, float fromY, int durationMs, int delayMs = 0)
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
        ApplyDelay(translate, delayMs);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, easing);
        fade.Duration = duration;
        ApplyDelay(fade, delayMs);

        visual.StartAnimation("Translation", translate);
        visual.StartAnimation(nameof(visual.Opacity), fade);
    }

    internal static void ScaleFadeIn(UIElement? element, float fromScale, int durationMs, int delayMs = 0)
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
        ApplyDelay(scale, delayMs);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, easing);
        fade.Duration = duration;
        ApplyDelay(fade, delayMs);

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

    /// <summary>Accelerating exit: fades out while sliding to the given offset.</summary>
    internal static void SlideFadeOut(UIElement? element, float toX, float toY, int durationMs)
    {
        if (element is null || !IsEnabled || durationMs <= 0)
        {
            return;
        }

        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.7f, 0f), new Vector2(0.84f, 0f));
        var duration = TimeSpan.FromMilliseconds(durationMs);

        var translate = compositor.CreateVector3KeyFrameAnimation();
        translate.InsertKeyFrame(0f, Vector3.Zero);
        translate.InsertKeyFrame(1f, new Vector3(toX, toY, 0f), easing);
        translate.Duration = duration;

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, visual.Opacity);
        fade.InsertKeyFrame(1f, 0f, easing);
        fade.Duration = duration;

        visual.StartAnimation("Translation", translate);
        visual.StartAnimation(nameof(visual.Opacity), fade);
    }

    /// <summary>Springy scale-in: overshoots slightly and settles at 1.</summary>
    internal static void SpringScaleIn(UIElement? element, float fromScale, float dampingRatio = 0.55f, int periodMs = 420)
    {
        if (element is null || !IsEnabled)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;

        ApplyCenterPoint(element, visual);

        var spring = compositor.CreateSpringVector3Animation();
        spring.InitialValue = new Vector3(fromScale, fromScale, 1f);
        spring.FinalValue = Vector3.One;
        spring.DampingRatio = dampingRatio;
        spring.Period = TimeSpan.FromMilliseconds(periodMs);

        visual.StartAnimation(nameof(visual.Scale), spring);
    }

    /// <summary>Expanding halo: scales from one size to another while fading from <paramref name="startOpacity"/> to 0.</summary>
    internal static void PulseRing(UIElement? element, float fromScale, float toScale, float startOpacity, int durationMs)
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
        scale.InsertKeyFrame(1f, new Vector3(toScale, toScale, 1f), easing);
        scale.Duration = duration;

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, startOpacity);
        fade.InsertKeyFrame(1f, 0f, easing);
        fade.Duration = duration;

        visual.StartAnimation(nameof(visual.Scale), scale);
        visual.StartAnimation(nameof(visual.Opacity), fade);
    }

    /// <summary>
    /// Moves an element between two offsets without touching opacity (sliding page indicator).
    /// Translation is only reachable through a named animation in WinUI 3, so even an instant
    /// move is expressed as a one-frame keyframe animation.
    /// </summary>
    internal static void SlideTo(UIElement? element, float fromX, float fromY, float toX, float toY, int durationMs)
    {
        if (element is null)
        {
            return;
        }

        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;

        var translate = compositor.CreateVector3KeyFrameAnimation();
        translate.InsertKeyFrame(0f, new Vector3(fromX, fromY, 0f));
        translate.InsertKeyFrame(1f, new Vector3(toX, toY, 0f), CreateDecelerateEasing(compositor));
        translate.Duration = TimeSpan.FromMilliseconds(Math.Max(1, durationMs));

        visual.StartAnimation("Translation", translate);
    }

    /// <summary>Places an element at an offset immediately, cancelling any running translation.</summary>
    internal static void SetTranslation(UIElement? element, float x, float y)
    {
        if (element is null)
        {
            return;
        }

        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Translation");
        SnapTranslation(visual, new Vector3(x, y, 0f));
    }

    /// <summary>Stops opacity / scale / translation animations and restores the resting transform.</summary>
    internal static void ResetTransform(UIElement? element)
    {
        if (element is null)
        {
            return;
        }

        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation(nameof(visual.Opacity));
        visual.StopAnimation(nameof(visual.Scale));
        visual.StopAnimation("Translation");
        visual.Opacity = 1f;
        visual.Scale = Vector3.One;
        SnapTranslation(visual, Vector3.Zero);
    }

    private static void SnapTranslation(Visual visual, Vector3 value)
    {
        var translate = visual.Compositor.CreateVector3KeyFrameAnimation();
        translate.InsertKeyFrame(0f, value);
        translate.Duration = TimeSpan.FromMilliseconds(1);

        visual.StartAnimation("Translation", translate);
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

    private static void ApplyDelay(KeyFrameAnimation animation, int delayMs)
    {
        if (delayMs > 0)
        {
            animation.DelayTime = TimeSpan.FromMilliseconds(delayMs);
        }
    }

    private static CubicBezierEasingFunction CreateDecelerateEasing(Compositor compositor)
        => compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.16f, 1f),
            new Vector2(0.3f, 1f));
}
