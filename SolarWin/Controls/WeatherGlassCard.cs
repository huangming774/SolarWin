using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace SolarWin.Controls;

/// <summary>
/// Applies a lightweight translucent glass surface to weather cards without
/// per-card live <c>AcrylicBrush</c> backdrop sampling, keeping 240Hz scroll
/// free of per-frame Gaussian blur passes.
/// </summary>
public static class WeatherGlassCard
{
    private static readonly ConditionalWeakTable<Border, CardMaterial> Materials = new();

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(WeatherGlassCard), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not Border card) return;

        if ((bool)args.NewValue)
        {
            Materials.GetValue(card, static border => new CardMaterial(border));
        }
        else if (Materials.TryGetValue(card, out var material))
        {
            material.Detach();
            Materials.Remove(card);
        }
    }

    private sealed class CardMaterial
    {
        private readonly Border _card;
        private readonly UISettings _uiSettings = new();
        private readonly AccessibilitySettings _accessibility = new();
        private readonly SolidColorBrush _surface = new();
        private bool _observingSystemColors;

        public CardMaterial(Border card)
        {
            _card = card;
            card.Loaded += OnLoaded;
            card.Unloaded += OnUnloaded;
            card.ActualThemeChanged += OnThemeChanged;

            if (card.IsLoaded) StartObserving();
        }

        public void Detach()
        {
            StopObserving();
            _card.Loaded -= OnLoaded;
            _card.Unloaded -= OnUnloaded;
            _card.ActualThemeChanged -= OnThemeChanged;
            if (ReferenceEquals(_card.Background, _surface)) _card.ClearValue(Border.BackgroundProperty);
        }

        private void OnLoaded(object sender, RoutedEventArgs args) => StartObserving();

        private void OnUnloaded(object sender, RoutedEventArgs args) => StopObserving();

        private void OnThemeChanged(FrameworkElement sender, object args) => ApplyPalette();

        private void OnSystemColorsChanged(UISettings sender, object args)
            => _card.DispatcherQueue.TryEnqueue(ApplyPalette);

        private void StartObserving()
        {
            if (_observingSystemColors) return;

            _observingSystemColors = true;
            _uiSettings.ColorValuesChanged += OnSystemColorsChanged;
            ApplyPalette();
        }

        private void StopObserving()
        {
            if (!_observingSystemColors) return;

            _observingSystemColors = false;
            _uiSettings.ColorValuesChanged -= OnSystemColorsChanged;
        }

        private void ApplyPalette()
        {
            if (!_observingSystemColors) return;

            var dark = _card.ActualTheme == ElementTheme.Dark;
            var highContrast = _accessibility.HighContrast;
            _surface.Color = highContrast
                ? _uiSettings.GetColorValue(UIColorType.Background)
                : dark
                    ? Color.FromArgb(198, 25, 44, 65)
                    : Color.FromArgb(208, 240, 248, 254);

            if (!ReferenceEquals(_card.Background, _surface))
            {
                _card.Background = _surface;
            }
        }
    }
}
