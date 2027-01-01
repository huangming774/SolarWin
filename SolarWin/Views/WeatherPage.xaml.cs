using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Navigation;
using SolarWin.Models;
using SolarWin.ViewModels;

namespace SolarWin.Views;

public sealed partial class WeatherPage : Page
{
    private int _layoutBucket = -1;

    public WeatherViewModel ViewModel { get; }

    public WeatherPage()
    {
        NavigationCacheMode = NavigationCacheMode.Enabled;
        ViewModel = App.Services.GetRequiredService<WeatherViewModel>();
        InitializeComponent();
        HourlyScroll.RegisterPropertyChangedCallback(ScrollViewer.HorizontalOffsetProperty, OnHourlyScrollMetricsChanged);
        HourlyScroll.RegisterPropertyChangedCallback(ScrollViewer.ScrollableWidthProperty, OnHourlyScrollMetricsChanged);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnPageSizeChanged;
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs args)
        => UpdateLayout(args.NewSize.Width);

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        UpdateLayout(ActualWidth);
        ViewModel.DailyForecast.CollectionChanged -= OnDailyForecastChanged;
        ViewModel.DailyForecast.CollectionChanged += OnDailyForecastChanged;
        UpdateForecastPresentation();
        try
        {
            await ViewModel.RefreshIfStaleAsync();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        ViewModel.DailyForecast.CollectionChanged -= OnDailyForecastChanged;
        // The home card shares this forecast. Let it complete while the tab is hidden.
        ViewModel.CancelCitySuggestions();
    }

    private void UpdateLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var bucket = width < 380 ? 0 : width < 620 ? 1 : width < 880 ? 2 : 3;
        if (_layoutBucket == bucket)
        {
            return;
        }

        _layoutBucket = bucket;
        var compact = bucket < 2;
        var stackToolbar = bucket == 0;
        WeatherLayout.Padding = compact ? new Thickness(16, 14, 16, 0) : new Thickness(24, 18, 24, 0);
        WeatherToolbar.RowSpacing = stackToolbar ? 10 : 0;
        Grid.SetColumn(SearchPanel, stackToolbar ? 0 : 1);
        Grid.SetRow(SearchPanel, stackToolbar ? 1 : 0);
        Grid.SetColumnSpan(SearchPanel, stackToolbar ? 2 : 1);
        SearchPanel.Width = compact ? double.NaN : 350;
        SearchPanel.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        HeroSurface.Padding = compact ? new Thickness(16, 15, 16, 13) : new Thickness(24, 19, 24, 16);
        CurrentTemperature.FontSize = compact ? 62 : 76;
        WeatherIllustration.Width = compact ? 126 : 172;
        WeatherIllustration.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 12, 0);

        var showSideBySide = bucket == 3;
        ForecastLayout.ColumnSpacing = showSideBySide ? 13 : 0;
        ForecastLayout.RowSpacing = showSideBySide ? 0 : 13;
        DetailsColumn.Width = showSideBySide ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(DetailsPanel, showSideBySide ? 1 : 0);
        Grid.SetRow(DetailsPanel, showSideBySide ? 0 : 1);
    }

    private Visibility EmptyForecast(int count) => count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private Visibility ExtendedForecastVisibility(int count)
        => count > WeatherViewModel.WeeklyForecastDays ? Visibility.Visible : Visibility.Collapsed;

    private void OnDailyForecastChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
        => UpdateForecastPresentation();

    private void ForecastLengthToggle_OnClick(object sender, RoutedEventArgs args) => UpdateForecastPresentation();

    private void UpdateForecastPresentation()
    {
        var hasExtended = ViewModel.DailyForecast.Count > WeatherViewModel.WeeklyForecastDays;
        if (!hasExtended) ForecastLengthToggle.IsChecked = false;
        var showExtended = ForecastLengthToggle.IsChecked == true;
        DailyForecastList.ItemsSource = showExtended ? ViewModel.DailyForecast : ViewModel.WeeklyForecast;
        ForecastHeading.Text = showExtended ? "未来 10 天" : "未来一周";
        ForecastLengthToggle.Content = showExtended ? "7 天" : "10 天";
        AutomationProperties.SetName(ForecastLengthToggle, showExtended ? "显示一周预报" : "显示未来 10 天预报");
    }

    private void OnHourlyScrollMetricsChanged(DependencyObject sender, DependencyProperty property)
    {
        HourlyBackButton.IsEnabled = HourlyScroll.HorizontalOffset > 0.5;
        HourlyForwardButton.IsEnabled = HourlyScroll.HorizontalOffset < HourlyScroll.ScrollableWidth - 0.5;
    }

    private void HourlyBack_OnClick(object sender, RoutedEventArgs args) => ScrollHourlyByPage(-1);

    private void HourlyForward_OnClick(object sender, RoutedEventArgs args) => ScrollHourlyByPage(1);

    private void ScrollHourlyByPage(int direction)
    {
        var offset = HourlyScroll.HorizontalOffset + direction * HourlyScroll.ViewportWidth * 0.8;
        HourlyScroll.ChangeView(Math.Clamp(offset, 0, HourlyScroll.ScrollableWidth), null, null);
    }

    private void CitySearchBox_OnTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            ViewModel.SuggestCitiesCommand.Execute(sender.Text);
    }

    private void CitySearchBox_OnSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is GeoResult city) sender.Text = city.DisplayName;
    }

    private async void CitySearchBox_OnQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is GeoResult city)
            await ViewModel.SelectCityCommand.ExecuteAsync(city);
        else
            await ViewModel.SearchAndSelectAsync(args.QueryText);
    }
}

public sealed class WeatherRangeGridLengthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => new GridLength((double)value, GridUnitType.Star);

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
