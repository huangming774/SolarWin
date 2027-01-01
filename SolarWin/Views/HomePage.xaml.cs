using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using SolarWin.Models;
using SolarWin.ViewModels;

namespace SolarWin.Views;

public sealed partial class HomePage : Page
{
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _layoutBucket = -1;
    public HomeViewModel ViewModel { get; }

    public HomePage()
    {
        NavigationCacheMode = NavigationCacheMode.Enabled;
        ViewModel = App.Services.GetRequiredService<HomeViewModel>();
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>
    /// DataTemplate actions: avoid classic {Binding ElementName=…} reflection.
    /// Tag = item, AutomationProperties.Name = command property name on ViewModel.
    /// </summary>
    private void SocialAction_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe
            || fe.Tag is not SocialListItemViewModel item)
        {
            return;
        }

        var cmdName = Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(fe);
        if (string.IsNullOrWhiteSpace(cmdName))
        {
            return;
        }

        var prop = typeof(HomeViewModel).GetProperty(cmdName);
        if (prop?.GetValue(ViewModel) is IRelayCommand cmd && cmd.CanExecute(item))
        {
            cmd.Execute(item);
        }
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        try
        {
            await ViewModel.InitializeAsync();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async void Sections_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is Pivot pivot)
        {
            try
            {
                await ViewModel.LoadSectionAsync(pivot.SelectedIndex);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private void SearchResult_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: UserSearchResultItem item }
            && ViewModel.ViewPersonCommand.CanExecute(item))
        {
            ViewModel.ViewPersonCommand.Execute(item);
        }
    }

    private void Ticket_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SocialListItemViewModel ticket } && ViewModel.OpenTicketCommand.CanExecute(ticket))
            ViewModel.OpenTicketCommand.Execute(ticket);
    }

    // x:Bind helpers for section cards (count chips / empty states).
    // Hide "no data" hints while a section is still loading (avoids a 0 / empty flash on first visit).
    public Visibility EmptyVisibility(int count, bool isBusy) => count == 0 && !isBusy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AnyVisibility(int count) => count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BoolVisibility(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    public string CountText(int count) => count.ToString(System.Globalization.CultureInfo.CurrentCulture);

    private void OnNavigateToUserProfile(object? sender, UserProfileNavArgs args)
    {
        Frame?.Navigate(typeof(UserProfilePage), args);
    }

    private void OnNavigateToRealmDetail(object? sender, RealmDetailNavArgs args)
    {
        Frame?.Navigate(typeof(RealmDetailPage), args);
    }

    private void OnNavigateToChatDetail(object? sender, ChatRoomListItem item)
    {
        Frame?.Navigate(typeof(ChatDetailPage), item, new SuppressNavigationTransitionInfo());
    }

    private void OnUnloaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        _clockTimer.Stop();
        _clockTimer.Tick -= Clock_OnTick;
        ViewModel.NavigateToUserProfile -= OnNavigateToUserProfile;
        ViewModel.NavigateToRealmDetail -= OnNavigateToRealmDetail;
        ViewModel.NavigateToChatDetail -= OnNavigateToChatDetail;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.NavigateToUserProfile -= OnNavigateToUserProfile;
        ViewModel.NavigateToRealmDetail -= OnNavigateToRealmDetail;
        ViewModel.NavigateToChatDetail -= OnNavigateToChatDetail;
        ViewModel.NavigateToUserProfile += OnNavigateToUserProfile;
        ViewModel.NavigateToRealmDetail += OnNavigateToRealmDetail;
        ViewModel.NavigateToChatDetail += OnNavigateToChatDetail;
        ViewModel.UpdateClock();
        _clockTimer.Tick -= Clock_OnTick;
        _clockTimer.Tick += Clock_OnTick;
        _clockTimer.Start();
        ArrangeDashboard(DashboardGrid.ActualWidth);
    }

    private void Clock_OnTick(object? sender, object e) => ViewModel.UpdateClock();

    private void Dashboard_OnSizeChanged(object sender, SizeChangedEventArgs e) => ArrangeDashboard(e.NewSize.Width);

    private void ArrangeDashboard(double width)
    {
        if (width <= 0 || SocialColumn is null || TodayColumn is null || DiscoverColumn is null) return;
        var columns = width >= 1080 ? 3 : width >= 700 ? 2 : 1;
        if (_layoutBucket == columns) return;
        _layoutBucket = columns;
        DashboardColumn2.Width = columns >= 2 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        DashboardColumn3.Width = columns == 3 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        // Avoid reserving gutters for collapsed columns at compact widths.
        DashboardGrid.ColumnSpacing = columns == 1 ? 0 : 20;
        Grid.SetColumn(TodayColumn, columns == 1 ? 0 : 1);
        Grid.SetRow(TodayColumn, columns == 1 ? 1 : 0);
        Grid.SetColumn(DiscoverColumn, columns == 3 ? 2 : 0);
        Grid.SetRow(DiscoverColumn, columns == 3 ? 0 : columns == 2 ? 1 : 2);
        Grid.SetColumnSpan(DiscoverColumn, columns == 2 ? 2 : 1);
    }

    private void OpenFriends_OnClick(object sender, RoutedEventArgs e) => ViewModel.SelectedSectionIndex = 2;
    private void OpenCalendar_OnClick(object sender, RoutedEventArgs e) => ViewModel.SelectedSectionIndex = 5;

    private void GrowthToggle_OnClick(object sender, RoutedEventArgs e)
    {
        var expand = GrowthDetailsPanel.Visibility != Visibility.Visible;
        GrowthDetailsPanel.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        GrowthToggleIcon.Glyph = expand ? "\uE70E" : "\uE70D";
        var label = expand ? "收起详情" : "展开详情";
        ToolTipService.SetToolTip(GrowthToggleButton, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(GrowthToggleButton, expand ? "收起成长详情" : "展开成长详情");
    }
    private void OpenWeather_OnClick(object sender, RoutedEventArgs e) => Frame?.Navigate(typeof(WeatherPage));
    private void OpenNotifications_OnClick(object sender, RoutedEventArgs e) => Frame?.Navigate(typeof(NotificationsPage));
    private void OpenFeatured_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.FeaturedPost is { } post) Frame?.Navigate(typeof(PostDetailPage), post);
    }
    private void RecentChat_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ChatRoomListItem room }) Frame?.Navigate(typeof(ChatDetailPage), room, new SuppressNavigationTransitionInfo());
    }
    private void OnlineFriend_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: HomeFriendItem { Account: { Name: { Length: > 0 } name } account } })
            Frame?.Navigate(typeof(UserProfilePage), new UserProfileNavArgs(name, account.Id, account.Nick));
    }
}
