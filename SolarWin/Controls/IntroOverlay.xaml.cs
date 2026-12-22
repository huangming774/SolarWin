using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SolarWin.Helpers;
using SolarWin.Services;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace SolarWin.Controls;

/// <summary>
/// Full-screen intro carousel: the first-run welcome tour and per-release "what's new" decks.
/// Queued decks play in order, each is recorded as seen when it finishes, and skipping
/// dismisses everything still queued so nothing returns on the next launch.
/// Pages slide in the direction of travel; the icon springs in with an expanding halo
/// and the page indicator pill glides between dots.
/// </summary>
public sealed partial class IntroOverlay : UserControl
{
    private const int BackdropFadeMs = 260;
    private const int ExitMs = 170;
    private const int EnterMs = 340;
    private const int PillSlideMs = 300;
    private const float TravelX = 56f;
    private const float RiseY = 18f;

    private readonly IIntroService _intro = App.Services.GetRequiredService<IIntroService>();
    private IReadOnlyList<IntroDeck> _decks = [];
    private int _deckIndex;
    private int _slideIndex;
    private int _transitionVersion;
    private bool _isOpen;
    private float _pillX;
    private bool _pillPlaced;

    public IntroOverlay()
    {
        InitializeComponent();
        IsTabStop = true;
        ActualThemeChanged += (_, _) => ApplyGlowColors();
    }

    public bool IsOpen => _isOpen;

    /// <summary>Shows the given decks in order. Calling it while open replaces the queue.</summary>
    public void Show(IReadOnlyList<IntroDeck> decks)
    {
        if (decks is null || decks.Count == 0 || decks.Any(deck => deck.Slides.Count == 0))
        {
            return;
        }

        _decks = decks;
        _deckIndex = 0;
        _slideIndex = 0;
        _isOpen = true;
        _transitionVersion++;

        Visibility = Visibility.Visible;
        CompositionMotion.ResetOpacity(RootGrid);

        BuildDots(_decks[0].Slides.Count);
        ApplyCurrentSlide();
        ApplyGlowColors();
        UpdateLayout();
        PlacePill(animate: false);

        CompositionMotion.FadeIn(RootGrid, BackdropFadeMs);
        CompositionMotion.ScaleFadeIn(GlowLayer, 1.08f, 520);
        CompositionMotion.FadeIn(BottomBar, 320, delayMs: 220);
        PlayEnterAnimations(direction: 0);
        NextButton.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Tints both glows with the accent color the theme resolved for the icon, so the
    /// backdrop follows the system accent in light and dark mode.
    /// </summary>
    private void ApplyGlowColors()
    {
        if (IconHost?.Background is not SolidColorBrush accentBrush)
        {
            return;
        }

        var accent = accentBrush.Color;
        TintGlow(GlowPrimary, accent, peakAlpha: 0x5C);
        TintGlow(GlowSecondary, Lighten(accent, 0.35f), peakAlpha: 0x47);
    }

    private static void TintGlow(Shape? glow, Color color, byte peakAlpha)
    {
        if (glow?.Fill is not GradientBrush brush || brush.GradientStops.Count == 0)
        {
            return;
        }

        var stops = brush.GradientStops;
        stops[0].Color = Color.FromArgb(peakAlpha, color.R, color.G, color.B);
        for (var i = 1; i < stops.Count; i++)
        {
            stops[i].Color = Color.FromArgb(0, color.R, color.G, color.B);
        }
    }

    private static Color Lighten(Color color, float amount)
    {
        static byte Mix(byte channel, float t) => (byte)(channel + (255 - channel) * t);

        return Color.FromArgb(color.A, Mix(color.R, amount), Mix(color.G, amount), Mix(color.B, amount));
    }

    private void ApplyCurrentSlide()
    {
        var deck = _decks[_deckIndex];
        var slide = deck.Slides[_slideIndex];
        var isLastDeck = _deckIndex == _decks.Count - 1;
        var isLastSlide = _slideIndex == deck.Slides.Count - 1;

        DeckTitleText.Text = deck.Title;
        SlideTitleText.Text = slide.Title;
        SlideDescriptionText.Text = slide.Description;
        SlideIcon.Symbol = Enum.TryParse<Symbol>(slide.IconSymbol, ignoreCase: true, out var symbol)
            ? symbol
            : Symbol.Help;

        BackButton.Visibility = _slideIndex > 0 ? Visibility.Visible : Visibility.Collapsed;
        SkipButton.Visibility = isLastDeck && isLastSlide ? Visibility.Collapsed : Visibility.Visible;
        NextButton.Content = isLastSlide ? (isLastDeck ? "开始使用" : "继续") : "下一步";
    }

    private void BuildDots(int count)
    {
        DotsPanel.Children.Clear();
        for (var i = 0; i < count; i++)
        {
            DotsPanel.Children.Add(new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Background = InactiveDotSample.Background,
            });
        }

        _pillPlaced = false;
    }

    /// <summary>Centers the pill on the active dot, gliding there when it is already on screen.</summary>
    private void PlacePill(bool animate)
    {
        if (_slideIndex >= DotsPanel.Children.Count
            || DotsPanel.Children[_slideIndex] is not FrameworkElement dot)
        {
            return;
        }

        var origin = dot.TransformToVisual(DotsHost).TransformPoint(new Point(0, 0));
        var x = (float)(origin.X + (dot.ActualWidth - Pill.ActualWidth) / 2);

        if (animate && _pillPlaced && CompositionMotion.IsEnabled)
        {
            CompositionMotion.SlideTo(Pill, _pillX, 0f, x, 0f, PillSlideMs);
        }
        else
        {
            CompositionMotion.SetTranslation(Pill, x, 0f);
        }

        _pillX = x;
        _pillPlaced = true;
    }

    /// <summary>direction: +1 next page (enters from the right), -1 previous (from the left), 0 first show (from below).</summary>
    private void PlayEnterAnimations(int direction)
    {
        var fromX = direction * TravelX;
        var iconRise = direction == 0 ? 24f : 0f;

        CompositionMotion.ResetTransform(IconRingHost);
        CompositionMotion.ResetTransform(SlideTitleText);
        CompositionMotion.ResetTransform(SlideDescriptionText);

        CompositionMotion.SlideFadeIn(IconRingHost, fromX, iconRise, EnterMs);
        CompositionMotion.SpringScaleIn(IconHost, 0.6f);
        CompositionMotion.PulseRing(IconRingPulse, 0.72f, 1.32f, 0.6f, 720);

        CompositionMotion.SlideFadeIn(SlideTitleText, fromX, RiseY, EnterMs, delayMs: 90);
        CompositionMotion.SlideFadeIn(SlideDescriptionText, fromX, RiseY, EnterMs, delayMs: 170);
    }

    private void PlayExitAnimations(int direction)
    {
        var toX = -direction * TravelX;

        CompositionMotion.SlideFadeOut(IconRingHost, toX, 0f, ExitMs);
        CompositionMotion.SlideFadeOut(SlideTitleText, toX, 0f, ExitMs);
        CompositionMotion.SlideFadeOut(SlideDescriptionText, toX, 0f, ExitMs);
    }

    private async void OnNextClick(object sender, RoutedEventArgs e) => await AdvanceAsync();

    private async void OnBackClick(object sender, RoutedEventArgs e)
    {
        if (_isOpen && _slideIndex > 0)
        {
            await GoToAsync(_deckIndex, _slideIndex - 1, direction: -1);
        }
    }

    private async void OnSkipClick(object sender, RoutedEventArgs e) => await SkipAsync();

    private async Task AdvanceAsync()
    {
        if (!_isOpen)
        {
            return;
        }

        var deck = _decks[_deckIndex];
        if (_slideIndex < deck.Slides.Count - 1)
        {
            await GoToAsync(_deckIndex, _slideIndex + 1, direction: 1);
            return;
        }

        _intro.MarkSeen(deck);
        if (_deckIndex < _decks.Count - 1)
        {
            await GoToAsync(_deckIndex + 1, 0, direction: 1);
            return;
        }

        await CloseAsync();
    }

    private async Task SkipAsync()
    {
        if (!_isOpen)
        {
            return;
        }

        for (var i = _deckIndex; i < _decks.Count; i++)
        {
            _intro.MarkSeen(_decks[i]);
        }

        await CloseAsync();
    }

    private async Task GoToAsync(int deckIndex, int slideIndex, int direction)
    {
        var version = ++_transitionVersion;
        if (CompositionMotion.IsEnabled)
        {
            PlayExitAnimations(direction);
            await Task.Delay(ExitMs + 20);
            if (version != _transitionVersion || !_isOpen)
            {
                return;
            }
        }

        var deckChanged = deckIndex != _deckIndex;
        _deckIndex = deckIndex;
        _slideIndex = slideIndex;

        if (deckChanged)
        {
            BuildDots(_decks[deckIndex].Slides.Count);
        }

        ApplyCurrentSlide();
        UpdateLayout();
        PlacePill(animate: !deckChanged);
        PlayEnterAnimations(direction);
    }

    private async Task CloseAsync()
    {
        if (!_isOpen)
        {
            return;
        }

        _isOpen = false;
        var version = ++_transitionVersion;

        if (CompositionMotion.IsEnabled)
        {
            CompositionMotion.FadeOut(RootGrid, BackdropFadeMs);
            await Task.Delay(BackdropFadeMs + 20);
            if (version != _transitionVersion)
            {
                return;
            }
        }

        _decks = [];
        Visibility = Visibility.Collapsed;
        CompositionMotion.ResetOpacity(RootGrid);
    }

    private void OnOverlayKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_isOpen)
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Left when _slideIndex > 0:
                e.Handled = true;
                _ = GoToAsync(_deckIndex, _slideIndex - 1, direction: -1);
                break;
            case VirtualKey.Right:
                e.Handled = true;
                _ = AdvanceAsync();
                break;
            case VirtualKey.Escape:
                e.Handled = true;
                _ = SkipAsync();
                break;
        }
    }
}
