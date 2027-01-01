using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;
using SolarWin.ViewModels;
using Windows.UI.ViewManagement;

namespace SolarWin.Views;

/// <summary>Authenticated shell: left NavigationView + content Frame + toast InfoBar.</summary>
public sealed partial class ShellPage : Page
{
    private readonly IToastService _toast;
    private readonly IIncomingCallService _incomingCalls;
    private readonly IGitHubUpdateService _updateService;
    private readonly IAuthService _auth;
    private readonly IIntroService _intro;
    private Guid? _pageAccountId;
    private bool _syncingNavSelection;
    private DispatcherTimer? _toastTimer;
    private DispatcherTimer? _badgeTimer;
    private CancellationTokenSource? _updateCheckCts;
    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibilitySettings = new();

    public MainViewModel ViewModel { get; }

    public ShellPage()
    {
        ViewModel = App.Services.GetRequiredService<MainViewModel>();
        _toast = App.Services.GetRequiredService<IToastService>();
        _incomingCalls = App.Services.GetRequiredService<IIncomingCallService>();
        _updateService = App.Services.GetRequiredService<IGitHubUpdateService>();
        _auth = App.Services.GetRequiredService<IAuthService>();
        _intro = App.Services.GetRequiredService<IIntroService>();
        _pageAccountId = _auth.CurrentAccount?.Id;
        InitializeComponent();
        ContentFrame.CacheSize = MaxCachedPages;

        _auth.AuthenticationStateChanged += OnAuthenticationChanged;
        ViewModel.LoggedOut += OnLoggedOut;
        _toast.MessageRaised += OnToastMessage;
        _incomingCalls.Changed += OnIncomingCallChanged;
        _intro.ShowRequested += OnIntroShowRequested;
        Unloaded += OnUnloaded;
    }

    private void NavView_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel.RefreshProfileCommand.CanExecute(null))
        {
            _ = ViewModel.RefreshProfileCommand.ExecuteAsync(null);
        }

        _ = ViewModel.RefreshNotificationBadgeAsync();

        // Keep chat WebSocket + background DM notifications alive while shell is open
        try
        {
            App.Services.GetRequiredService<IChatMessageNotifier>().Start();
            App.Services.GetRequiredService<ChatViewModel>().EnsureRealtimeStarted();
            _incomingCalls.Start();
            RefreshIncomingCallBanner();
        }
        catch
        {
            // non-fatal
        }

        try
        {
            // Content can stay clear for wallpaper; the pane gets its own contrast brush.
            ContentFrame.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            ApplyNavChrome();
        }
        catch
        {
            // ignore
        }

        if (App.Window is MainWindow mw && WallpaperHelper.IsEnabled)
        {
            mw.ApplyWallpaper();
            // Re-apply after wallpaper changes Mica / chrome
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                ApplyNavChrome();
            });
        }

        ActualThemeChanged += OnActualThemeChanged;
        // AccessibilitySettings.HighContrastChanged requires a UWP CoreWindow.
        // UISettings color notifications also cover high contrast on desktop.
        _uiSettings.ColorValuesChanged += OnSystemColorsChanged;

        WallpaperHelper.Changed += OnWallpaperSettingsChanged;

        _badgeTimer?.Stop();
        _badgeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _badgeTimer.Tick += async (_, _) => await ViewModel.RefreshNotificationBadgeAsync();
        _badgeTimer.Start();

        if (App.Window is MainWindow mainWindow)
        {
            mainWindow.TrayStateChanged += OnTrayStateChanged;
        }

        ContentFrame.Navigated += ContentFrame_OnNavigated;

        if (NavView.MenuItems.Count > 0 && NavView.SelectedItem is null)
        {
            NavView.SelectedItem = NavView.MenuItems[0];
        }

        StartStartupUpdateCheck();
        ShowPendingIntro();
    }

    /// <summary>First run / new version: play the intro decks that have not been seen yet.</summary>
    private void ShowPendingIntro()
    {
        try
        {
            var pending = _intro.GetPendingDecks();
            if (pending.Count > 0)
            {
                IntroOverlay.Show(pending);
            }
        }
        catch (Exception ex)
        {
            // The intro is optional polish; it must never keep the shell from opening.
            System.Diagnostics.Debug.WriteLine($"[Intro] {ex}");
        }
    }

    /// <summary>Settings asked for a replay of the current version's deck (or the welcome tour).</summary>
    private void OnIntroShowRequested(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                var deck = _intro.GetReplayDeck();
                if (deck is not null)
                {
                    IntroOverlay.Show((IntroDeck[])[deck]);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Intro] {ex}");
            }
        });
    }

    private void StartStartupUpdateCheck()
    {
        if (!AppSettings.CheckUpdatesOnStartup || _updateService.HasPromptedThisSession)
        {
            return;
        }

        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        var cts = new CancellationTokenSource();
        _updateCheckCts = cts;
        _ = CheckForUpdatesOnStartupAsync(cts.Token);
    }

    private async Task CheckForUpdatesOnStartupAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Defer slightly so the shell and initial page finish rendering first.
            await Task.Delay(TimeSpan.FromSeconds(2.5), cancellationToken).ConfigureAwait(false);
            var result = await _updateService.CheckForUpdatesAsync(cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || !result.IsSuccess || !result.HasUpdate)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(result.LatestVersion)
                && string.Equals(AppSettings.SkippedUpdateVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _updateService.MarkPromptedThisSession();
            DispatcherQueue.TryEnqueue(async () =>
            {
                if (!IsLoaded || XamlRoot is null || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                await UpdateDialogHelper.ShowUpdateAvailableDialogAsync(XamlRoot, result, allowSkip: true);
            });
        }
        catch (OperationCanceledException)
        {
            // Page unloaded or cancelled.
        }
        catch
        {
            // Startup update check is best-effort and never disrupts startup.
        }
    }

    // Only opted-in top-level pages are reusable. Detail pages keep their own lifetimes.
    private const int MaxCachedPages = 12;
    private const int MaxBackStackDepth = 4;

    private void OnAuthenticationChanged(object? sender, EventArgs e)
    {
        var account = _auth.IsAuthenticated ? _auth.CurrentAccount?.Id : null;
        if (account == _pageAccountId && account is not null) return;

        _pageAccountId = account;
        // Isolate account-scoped singleton ViewModels across in-place account switches as well as logouts.
        try { App.Services.GetRequiredService<OrderViewModel>().BindAccount(account); } catch { }
        try { App.Services.GetRequiredService<AiViewModel>().BindAccount(account); } catch { }
        try { App.Services.GetRequiredService<ChatViewModel>().ResetAccountUiState(); } catch { }
        // Account switching can happen inside Settings without recreating the shell.
        // Drop cached page instances as well as history parameters from the old account.
        ContentFrame.CacheSize = 0;
        if (account is not null)
        {
            ContentFrame.CacheSize = MaxCachedPages;
            // The current page is still on screen even when the frame's cache is empty.
            if (ContentFrame.Content is Page and not SettingsPage)
                ContentFrame.Navigate(typeof(HomePage), null, new SuppressNavigationTransitionInfo());
        }
        ContentFrame.BackStack.Clear();
        ContentFrame.ForwardStack.Clear();
        NavView.IsBackEnabled = false;
    }

    private void NavigateContent(Type pageType, object? parameter = null)
    {
        if (parameter is null && ContentFrame.CurrentSourcePageType == pageType)
        {
            return;
        }

        var navigated = ContentFrame.Navigate(pageType, parameter, new SuppressNavigationTransitionInfo());
        if (!navigated)
        {
            return;
        }

        while (ContentFrame.BackStack.Count > MaxBackStackDepth)
        {
            ContentFrame.BackStack.RemoveAt(0);
        }
    }

    /// <summary>Deep link: open user profile page inside shell content frame.</summary>
    public void NavigateToUserProfile(string name)
    {
        SelectNavTag("home");
        NavigateContent(typeof(UserProfilePage), new UserProfileNavArgs(name));
    }

    /// <summary>Deep link: open chat room detail.</summary>
    public void NavigateToChatRoom(Guid roomId)
    {
        SelectNavTag("chat");
        NavigateContent(typeof(ChatDetailPage), roomId);
    }

    /// <summary>Deep link: open the AI page (e.g. a quick action queued from chat detail).</summary>
    public void NavigateToAi()
    {
        SelectNavTag("ai");
        NavigateContent(typeof(AiPage));
    }

    /// <summary>Deep link: open settings page inside shell content frame.</summary>
    public void NavigateToSettings()
    {
        SelectNavTag("settings");
        NavigateContent(typeof(SettingsPage));
    }

    /// <summary>Deep link: fetch post by ID and open PostDetailPage.</summary>
    public async Task NavigateToPostByIdAsync(Guid postId)
    {
        try
        {
            var api = App.Services.GetRequiredService<ISolarApiClient>();
            var post = await api.GetPostAsync(postId).ConfigureAwait(true);
            SelectNavTag("posts");
            NavigateContent(typeof(PostDetailPage), new PostItemViewModel(post));
        }
        catch (Exception ex)
        {
            _toast.Warning($"无法打开帖子：{ex.Message}");
        }
    }

    private void SelectNavTag(string tag)
    {
        ViewModel.SelectedTag = tag;
        _syncingNavSelection = true;
        try
        {
            NavView.SelectedItem = tag == "settings" ? NavView.SettingsItem
                : NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(item => item.Tag as string == tag);
        }
        finally
        {
            _syncingNavSelection = false;
        }
    }

    private void ContentFrame_OnNavigated(object sender, NavigationEventArgs e)
    {
        NavView.IsBackEnabled = ContentFrame.CanGoBack;

        // Unified GPU Composition transitions: chat room slides in horizontally (180ms),
        // top-level pages fade + lift subtly (160ms).
        if (e.Content is UIElement pageElement)
        {
            if (e.SourcePageType == typeof(ChatDetailPage))
            {
                CompositionMotion.SlideFadeIn(pageElement, fromX: 28f, fromY: 0f, durationMs: 180);
            }
            else
            {
                CompositionMotion.SlideFadeIn(pageElement, fromX: 0f, fromY: 10f, durationMs: 160);
            }
        }

        // Back and dashboard shortcuts also change the selected tab. Do not navigate twice.
        if (e.SourcePageType == typeof(SettingsPage))
        {
            SelectNavTag("settings");
            return;
        }

        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            if (item.Tag is string tag && PageForTag(tag) == e.SourcePageType)
            {
                if (!ReferenceEquals(NavView.SelectedItem, item)) SelectNavTag(tag);
                break;
            }
        }
    }

    private void OnWallpaperSettingsChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyNavChrome();
        });
    }

    /// <summary>No badge polling while hidden in the tray; refresh once on restore.</summary>
    private void OnTrayStateChanged(object? sender, bool isInTray)
    {
        if (isInTray)
        {
            _badgeTimer?.Stop();
        }
        else
        {
            _badgeTimer?.Start();
            _ = ViewModel.RefreshNotificationBadgeAsync();
        }
    }

    /// <summary>
    /// Keep the left pane legible across Light, Dark, High Contrast, and custom wallpaper modes.
    /// </summary>
    private void ApplyNavChrome()
    {
        if (!IsLoaded)
        {
            return;
        }

        var isDark = ActualTheme == ElementTheme.Dark;
        var highContrast = _accessibilitySettings.HighContrast;
        var hasWallpaper = WallpaperHelper.IsEnabled && WallpaperHelper.HasImage;
        var paneColor = highContrast
            ? _uiSettings.GetColorValue(UIColorType.Background)
            : isDark
                ? Windows.UI.Color.FromArgb(hasWallpaper ? (byte)0xE6 : (byte)255, 32, 32, 36)
                : Windows.UI.Color.FromArgb(hasWallpaper ? (byte)0xE6 : (byte)255, 243, 243, 243);
        ((SolidColorBrush)NavView.Resources["NavigationViewExpandedPaneBackground"]).Color = paneColor;
        ((SolidColorBrush)NavView.Resources["NavigationViewDefaultPaneBackground"]).Color = paneColor;
        NavView.Background = hasWallpaper
            ? new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            : Application.Current.Resources["LayerFillColorDefaultBrush"] as Brush
                ?? new SolidColorBrush(paneColor);
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args) => ApplyNavChrome();

    private void OnSystemColorsChanged(UISettings sender, object args)
        => DispatcherQueue.TryEnqueue(ApplyNavChrome);

    private void NavView_OnBackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args)
    {
        if (ContentFrame.CanGoBack)
        {
            ContentFrame.GoBack();
        }
    }

    private void NavView_OnSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingNavSelection) return;
        if (args.IsSettingsSelected)
        {
            ViewModel.SelectedTag = "settings";
            NavigateContent(typeof(SettingsPage));
            return;
        }

        if (args.SelectedItem is not NavigationViewItem { Tag: string tag })
        {
            return;
        }

        ViewModel.SelectedTag = tag;
        NavigateContent(PageForTag(tag));
    }

    private static Type PageForTag(string tag)
    {
        return tag switch
        {
            "home" => typeof(HomePage),
            "chat" => typeof(ChatPage),
            "data-center" => typeof(ChatDataCenterPage),
            "posts" => typeof(PostsPage),
            "explore" => typeof(SphereExplorePage),
            "thinking" => typeof(ThinkingPage),
            "weather" => typeof(WeatherPage),
            "ai" => typeof(AiPage),
            "files" => typeof(FilesPage),
            "notifications" => typeof(NotificationsPage),
            "stellar-program" => typeof(StellarProgramPage),
            "wallet" => typeof(WalletPage),
            "order" => typeof(OrderPage),
            "profile" => typeof(ProfilePage),
            _ => typeof(HomePage),
        };
    }

    private void OnToastMessage(object? sender, ToastMessage message)
    {
        ToastBar.Title = message.Kind switch
        {
            ToastKind.Success => "成功",
            ToastKind.Error => "错误",
            ToastKind.Warning => "提示",
            _ => "消息",
        };
        ToastBar.Message = message.Text;
        ToastBar.Severity = message.Kind switch
        {
            ToastKind.Success => InfoBarSeverity.Success,
            ToastKind.Error => InfoBarSeverity.Error,
            ToastKind.Warning => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Informational,
        };
        ToastBar.IsOpen = true;
        CompositionMotion.SlideFadeIn(ToastBar, fromX: 0f, fromY: -14f, durationMs: 180);

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _toastTimer.Tick += (_, _) =>
        {
            ToastBar.IsOpen = false;
            _toastTimer?.Stop();
        };
        _toastTimer.Start();
    }

    private void OnLoggedOut(object? sender, EventArgs e)
    {
        // 清空跨账号会话状态：OrderViewModel 等 Singleton ViewModel 会保留旧账号的购物车/未支付订单入口，
        // 在切账号前显式 Reset()，避免下一账号继承（详见对抗性审查 F2）。
        try { App.Services.GetRequiredService<OrderViewModel>().Reset(); } catch { }

        // Always leave the shell via the root frame (not ContentFrame).
        if (App.Window is MainWindow mainWindow)
        {
            mainWindow.NavigateToLogin();
            return;
        }

        Frame?.Navigate(typeof(LoginPage));
    }

    private void OnIncomingCallChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshIncomingCallBanner);
    }

    private void RefreshIncomingCallBanner()
    {
        if (_incomingCalls.HasIncoming && _incomingCalls.Current is { } info)
        {
            var wasCollapsed = IncomingCallBanner.Visibility != Visibility.Visible;
            IncomingCallBanner.Visibility = Visibility.Visible;
            IncomingCallerText.Text = info.DisplayTitle;
            IncomingRoomText.Text = info.DisplaySubtitle;
            if (wasCollapsed)
            {
                CompositionMotion.SlideFadeIn(IncomingCallBanner, fromX: 0f, fromY: -16f, durationMs: 180);
            }
        }
        else
        {
            IncomingCallBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void DeclineCall_OnClick(object sender, RoutedEventArgs e)
    {
        _incomingCalls.Decline();
        RefreshIncomingCallBanner();
    }

    private async void AcceptCall_OnClick(object sender, RoutedEventArgs e)
    {
        var info = _incomingCalls.Accept();
        RefreshIncomingCallBanner();
        if (info is null || info.RoomId == Guid.Empty)
        {
            return;
        }

        try
        {
            SelectNavTag("chat");
            NavigateContent(typeof(ChatDetailPage), info.RoomId);

            // Join after navigation; reuse the page's own VM — resolving another transient
            // ChatDetailViewModel here would leak it on the singleton media/WS services.
            if (ContentFrame.Content is ChatDetailPage detailPage)
            {
                await detailPage.ViewModel.AcceptIncomingAndJoinAsync(info.RoomId, info.RoomTitle);
            }
            else
            {
                _toast.Error("无法打开来电会话，请重新进入房间接听。");
            }
        }
        catch (Exception ex)
        {
            _toast.Error("接听失败：" + ex.Message);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _auth.AuthenticationStateChanged -= OnAuthenticationChanged;
        ViewModel.LoggedOut -= OnLoggedOut;
        _toast.MessageRaised -= OnToastMessage;
        _incomingCalls.Changed -= OnIncomingCallChanged;
        _intro.ShowRequested -= OnIntroShowRequested;
        WallpaperHelper.Changed -= OnWallpaperSettingsChanged;
        ActualThemeChanged -= OnActualThemeChanged;
        _uiSettings.ColorValuesChanged -= OnSystemColorsChanged;
        if (App.Window is MainWindow mainWindow)
        {
            mainWindow.TrayStateChanged -= OnTrayStateChanged;
        }

        ContentFrame.Navigated -= ContentFrame_OnNavigated;
        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _updateCheckCts = null;
        _badgeTimer?.Stop();
        _toastTimer?.Stop();
        Unloaded -= OnUnloaded;
    }
}
