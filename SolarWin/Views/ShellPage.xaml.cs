using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;
using SolarWin.ViewModels;
using Windows.UI.ViewManagement;
#if SOLARWIN_GLASS
using WinUI.Composition.Hlsl;
#endif

namespace SolarWin.Views;

/// <summary>Authenticated shell: left NavigationView + content Frame + toast InfoBar.</summary>
public sealed partial class ShellPage : Page
{
    private readonly IToastService _toast;
    private readonly IIncomingCallService _incomingCalls;
    private DispatcherTimer? _toastTimer;
    private DispatcherTimer? _badgeTimer;
    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibilitySettings = new();
    private XamlRoot? _glassXamlRoot;

#if SOLARWIN_GLASS
    private readonly LiquidGlassBrush _selectionGlass = new()
    {
        FallbackColor = Windows.UI.Color.FromArgb(255, 243, 243, 243),
        BlurRadius = 6,
        RefractionStrength = 42,
        DispersionStrength = 1.2,
        CornerRadius = 8,
        BezelWidth = 12,
        GlassThickness = 48,
        RefractiveIndex = 1.55,
        BorderThickness = 1.5,
        HighlightStrength = 1.65,
        HighlightSharpness = 3,
        SpecularWidth = 1.6,
        RefFresnelRange = 5,
        RefFresnelHardness = 65,
        RefFresnelFactor = 45,
        GlareRange = 7,
        GlareHardness = 60,
        GlareFactor = 65,
        GlareConvergence = 65,
        GlareOppositeFactor = 25,
        GlareAngle = -35,
        InnerShadowStrength = 0.22,
        Saturation = 1.2,
    };
#endif

    public MainViewModel ViewModel { get; }

    public ShellPage()
    {
        ViewModel = App.Services.GetRequiredService<MainViewModel>();
        _toast = App.Services.GetRequiredService<IToastService>();
        _incomingCalls = App.Services.GetRequiredService<IIncomingCallService>();
        InitializeComponent();
#if SOLARWIN_GLASS
        NavView.Resources["NavigationViewItemBackgroundSelected"] = _selectionGlass;
        NavView.Resources["NavigationViewItemBackgroundSelectedPointerOver"] = _selectionGlass;
        NavView.Resources["NavigationViewItemBackgroundSelectedPressed"] = _selectionGlass;
#endif

        ViewModel.LoggedOut += OnLoggedOut;
        _toast.MessageRaised += OnToastMessage;
        _incomingCalls.Changed += OnIncomingCallChanged;
        Unloaded += OnUnloaded;
    }

    private void NavView_OnLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.RefreshFromAuth();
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

        if (App.Window is MainWindow mw)
        {
            mw.ApplyWallpaper();
            // Re-apply after wallpaper changes Mica / chrome
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                ApplyNavChrome();
            });
        }

        ActualThemeChanged += OnActualThemeChanged;
        _uiSettings.AdvancedEffectsEnabledChanged += OnAdvancedEffectsEnabledChanged;
        // AccessibilitySettings.HighContrastChanged requires a UWP CoreWindow.
        // UISettings color notifications also cover high contrast on desktop.
        _uiSettings.ColorValuesChanged += OnSystemColorsChanged;
        _glassXamlRoot = XamlRoot;
        if (_glassXamlRoot is not null)
        {
            _glassXamlRoot.Changed += OnGlassXamlRootChanged;
        }
        UpdateSelectionRasterizationScale();

        WallpaperHelper.Changed += OnWallpaperSettingsChanged;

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
    }

    /// <summary>
    /// Cap content-frame history. Pages use the default NavigationCacheMode (instances are
    /// recreated on each visit), so back entries are small records — but their parameters
    /// and any future cached page would otherwise accumulate without bound.
    /// </summary>
    private const int MaxBackStackDepth = 4;

    private void NavigateContent(Type pageType, object? parameter = null)
    {
        if (parameter is null && ContentFrame.CurrentSourcePageType == pageType)
        {
            return;
        }

        if (!ContentFrame.Navigate(pageType, parameter))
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

    private void SelectNavTag(string tag)
    {
        ViewModel.SelectedTag = tag;
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            if (item.Tag is string t && t == tag)
            {
                NavView.SelectedItem = item;
                break;
            }
        }
    }

    private void ContentFrame_OnNavigated(object sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        NavView.IsBackEnabled = ContentFrame.CanGoBack;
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
    /// Keep the pane ordinary and apply glass only through the selected-item resources.
    /// </summary>
    private void ApplyNavChrome()
    {
        if (!IsLoaded)
        {
            return;
        }

        var isDark = ActualTheme == ElementTheme.Dark;
        var highContrast = _accessibilitySettings.HighContrast;
#if SOLARWIN_GLASS
        var glass = _selectionGlass;
        glass.FallbackColor = highContrast
            ? _uiSettings.UIElementColor(UIElementType.Highlight)
            : isDark
                ? Windows.UI.Color.FromArgb(255, 64, 68, 76)
                : Windows.UI.Color.FromArgb(255, 220, 230, 242);
        // A mostly solid pane has little detail to refract. Accent transmission
        // and the optical rim keep the selected surface visible on that backdrop.
        var accent = _uiSettings.GetColorValue(UIColorType.Accent);
        var accentMix = isDark ? 0.75 : 0.45;
        var whiteMix = 1.0 - accentMix;
        glass.TintRed = whiteMix + accent.R / 255.0 * accentMix;
        glass.TintGreen = whiteMix + accent.G / 255.0 * accentMix;
        glass.TintBlue = whiteMix + accent.B / 255.0 * accentMix;
        glass.TintOpacity = isDark ? 0.45 : 0.40;
        // Positive EV previously clipped the light pane toward white, hiding selection.
        glass.Exposure = isDark ? 0.40 : -0.18;
        glass.IsEnabled = !highContrast && _uiSettings.AdvancedEffectsEnabled;
        UpdateSelectionRasterizationScale();

#endif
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

    private void UpdateSelectionRasterizationScale()
    {
#if SOLARWIN_GLASS
        var glass = _selectionGlass;
        var scale = XamlRoot?.RasterizationScale ?? 1.0;
        if (glass.RasterizationScale != scale)
        {
            glass.RasterizationScale = scale;
        }
#endif
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args) => ApplyNavChrome();

    private void OnAdvancedEffectsEnabledChanged(UISettings sender, object args)
        => DispatcherQueue.TryEnqueue(ApplyNavChrome);

    private void OnSystemColorsChanged(UISettings sender, object args)
        => DispatcherQueue.TryEnqueue(ApplyNavChrome);

    private void OnGlassXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
        => UpdateSelectionRasterizationScale();

    private void NavView_OnBackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args)
    {
        if (ContentFrame.CanGoBack)
        {
            ContentFrame.GoBack();
        }
    }

    private void NavView_OnSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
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
        var pageType = tag switch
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

        NavigateContent(pageType);

        if (tag == "notifications")
        {
            _ = ViewModel.RefreshNotificationBadgeAsync();
        }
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
            IncomingCallBanner.Visibility = Visibility.Visible;
            IncomingCallerText.Text = info.DisplayTitle;
            IncomingRoomText.Text = info.DisplaySubtitle;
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
        ViewModel.LoggedOut -= OnLoggedOut;
        _toast.MessageRaised -= OnToastMessage;
        _incomingCalls.Changed -= OnIncomingCallChanged;
        WallpaperHelper.Changed -= OnWallpaperSettingsChanged;
        ActualThemeChanged -= OnActualThemeChanged;
        _uiSettings.AdvancedEffectsEnabledChanged -= OnAdvancedEffectsEnabledChanged;
        _uiSettings.ColorValuesChanged -= OnSystemColorsChanged;
        if (_glassXamlRoot is not null)
        {
            _glassXamlRoot.Changed -= OnGlassXamlRootChanged;
            _glassXamlRoot = null;
        }
#if SOLARWIN_GLASS
        _selectionGlass.IsEnabled = false;
#endif
        if (App.Window is MainWindow mainWindow)
        {
            mainWindow.TrayStateChanged -= OnTrayStateChanged;
        }

        ContentFrame.Navigated -= ContentFrame_OnNavigated;
        _badgeTimer?.Stop();
        _toastTimer?.Stop();
        Unloaded -= OnUnloaded;
    }
}
