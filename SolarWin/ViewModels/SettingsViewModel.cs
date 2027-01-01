using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SolarWin.Data;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;
using Windows.Storage.Pickers;

namespace SolarWin.ViewModels;

public sealed class SavedAccountRowViewModel
{
    public SavedAccountRowViewModel(SavedAccountProfile profile, bool isCurrent)
    {
        Profile = profile;
        IsCurrent = isCurrent;
    }

    public SavedAccountProfile Profile { get; }

    public bool IsCurrent { get; }

    public string DisplayLabel => Profile.DisplayLabel;

    public string Initials => Profile.Initials;

    public string LastUsedText => Profile.LastUsedText;

    public Visibility CurrentBadgeVisibility => IsCurrent ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SwitchButtonVisibility => IsCurrent ? Visibility.Collapsed : Visibility.Visible;
}

public partial class SettingsViewModel : ObservableObject
{
    private readonly IAuthService _authService;
    private readonly AuthSessionGate _authSession;
    private readonly IToastService _toast;
    private readonly IAccountSessionService _sessions;
    private readonly IDeepLinkService _deepLinks;
    private readonly ISystemNotificationService _systemNotifications;
    private readonly IMcpBridgeService _mcp;
    private readonly IAccountDbContextFactory _accountDb;
    private readonly IChatWritePump _writePump;
    private readonly IChatDataCache _chatCache;
    private readonly DysonFileImageLoader _imageLoader;
    private readonly ISolarApiClient _api;
    private readonly IGitHubUpdateService _updateService;
    private bool _themeReady;
    private bool _wallpaperReady;
    private bool _mcpReady;
    private int _cacheStatsVersion;
    private long _notificationGeneration;
    private long? _loadingNotificationSessionVersion;
    private Guid? _loadingNotificationAccountId;
    private Guid? _lastLoadedAccountId;
    private bool _notificationsLoaded;
    private bool _cacheStatsLoaded;
    private CancellationTokenSource? _pageCts;

    public SettingsViewModel(
        IAuthService authService,
        AuthSessionGate authSession,
        IToastService toast,
        IAccountSessionService sessions,
        IDeepLinkService deepLinks,
        ISystemNotificationService systemNotifications,
        IMcpBridgeService mcp,
        IAccountDbContextFactory accountDb,
        IChatWritePump writePump,
        IChatDataCache chatCache,
        DysonFileImageLoader imageLoader,
        ISolarApiClient api,
        IGitHubUpdateService updateService)
    {
        _authService = authService;
        _authSession = authSession;
        _toast = toast;
        _sessions = sessions;
        _deepLinks = deepLinks;
        _systemNotifications = systemNotifications;
        _mcp = mcp;
        _accountDb = accountDb;
        _writePump = writePump;
        _chatCache = chatCache;
        _imageLoader = imageLoader;
        _api = api;
        _updateService = updateService;

        VersionText = _updateService.CurrentVersion;
        CheckUpdatesOnStartup = AppSettings.CheckUpdatesOnStartup;
        UpdateStatusText = FormatInitialUpdateStatus(_updateService.LastResult, VersionText);
        SelectedThemeIndex = ThemeHelper.GetSavedTheme() switch
        {
            ElementTheme.Light => 1,
            ElementTheme.Dark => 2,
            _ => 0,
        };
        ThemeLabel = ThemeHelper.ToDisplayName(ThemeHelper.GetSavedTheme());
        CloseToTray = AppSettings.CloseToTray;
        MinimizeToTray = AppSettings.MinimizeToTray;
        UseSystemNotifications = AppSettings.UseSystemNotifications;
        ChatMessageNotifications = AppSettings.ChatMessageNotifications;
        QuietHoursEnabled = AppSettings.ChatQuietHoursEnabled;
        QuietHoursStart = AppSettings.ChatQuietHoursStart;
        QuietHoursEnd = AppSettings.ChatQuietHoursEnd;
        NotificationKeywordsText = AppSettings.ChatNotificationKeywordsText;
        McpEnabled = AppSettings.McpEnabled;
        McpEndpoint = _mcp.Endpoint;
        McpAccessToken = AppSettings.McpAccessToken;
        RefreshMcpStatus();
        LoadWallpaperState();
        RefreshAccounts();
        _lastLoadedAccountId = _authService.CurrentAccount?.Id;
        _themeReady = true;
        _wallpaperReady = true;
        _mcpReady = true;
    }

    public RangeObservableCollection<SavedAccountRowViewModel> SavedAccounts { get; } = [];

    public RangeObservableCollection<NotificationPreferenceRowViewModel> NotificationPreferences { get; } = [];

    public RangeObservableCollection<PostWatchPreferenceRowViewModel> PostWatchPreferences { get; } = [];

    public RangeObservableCollection<NotificationPushSubscriptionRowViewModel> PushSubscriptions { get; } = [];

    public void OnPageEntered()
    {
        _pageCts?.Cancel();
        _pageCts?.Dispose();
        _pageCts = new CancellationTokenSource();

        RefreshMcpStatus();
        RefreshAccounts();
        var accountId = _authService.CurrentAccount?.Id ?? _sessions.ActiveAccountId;
        if (_lastLoadedAccountId != accountId)
        {
            ResetNotificationSettingsState(accountId);
            _cacheStatsLoaded = false;
        }
    }

    public void OnPageLeft()
    {
        _pageCts?.Cancel();
        _pageCts?.Dispose();
        _pageCts = null;
    }

    public void EnsureNotificationsLoaded()
    {
        var accountId = _authService.CurrentAccount?.Id ?? _sessions.ActiveAccountId;
        if (_lastLoadedAccountId != accountId)
        {
            ResetNotificationSettingsState(accountId);
        }

        if (_notificationsLoaded
            || (IsLoadingNotificationSettings
                && _loadingNotificationSessionVersion == _authSession.Version
                && _loadingNotificationAccountId == accountId))
        {
            return;
        }

        _ = LoadNotificationSettingsAsync();
    }

    public void EnsureCacheStatsLoaded()
    {
        if (_cacheStatsLoaded)
        {
            return;
        }

        _cacheStatsLoaded = true;
        _ = RefreshCacheStatsAsync();
    }

    private static readonly (string Topic, string Description)[] NotificationTopics =
    [
        ("posts.mentions.new", "帖子提及"),
        ("post.replies", "帖子回复"),
        ("posts.reactions.new", "帖子互动"),
        ("posts.awards.new", "帖子打赏"),
        ("posts.watch.reactions", "关注帖子的新互动"),
        ("posts.watch.replies", "关注帖子的回复"),
        ("posts.watch.chains", "关注帖子的串联"),
        ("posts.watch.forwards", "关注帖子的转发"),
        ("posts.watch.edits", "关注帖子的编辑"),
    ];

    [ObservableProperty]
    public partial string VersionText { get; set; } = "2.0.10";

    [ObservableProperty]
    public partial string ThemeLabel { get; set; } = "跟随系统";

    [ObservableProperty]
    public partial int SelectedThemeIndex { get; set; }

    [ObservableProperty]
    public partial bool CloseToTray { get; set; }

    [ObservableProperty]
    public partial bool MinimizeToTray { get; set; }

    [ObservableProperty]
    public partial bool UseSystemNotifications { get; set; }

    [ObservableProperty]
    public partial bool ChatMessageNotifications { get; set; }

    [ObservableProperty]
    public partial bool QuietHoursEnabled { get; set; }

    [ObservableProperty]
    public partial TimeSpan QuietHoursStart { get; set; }

    [ObservableProperty]
    public partial TimeSpan QuietHoursEnd { get; set; }

    [ObservableProperty]
    public partial string NotificationKeywordsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProtocolStatusText { get; set; } =
        AppSettings.ProtocolRegisteredOnce ? "已关联 solian:// 链接协议" : "尚未关联 solian:// 链接协议";

    // —— Wallpaper ——

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WallpaperStatusText))]
    [NotifyPropertyChangedFor(nameof(WallpaperControlsVisibility))]
    public partial bool WallpaperEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WallpaperStatusText))]
    [NotifyPropertyChangedFor(nameof(HasWallpaperImage))]
    [NotifyPropertyChangedFor(nameof(CanClearWallpaper))]
    [NotifyPropertyChangedFor(nameof(WallpaperPreviewVisibility))]
    [NotifyPropertyChangedFor(nameof(WallpaperPlaceholderVisibility))]
    [NotifyPropertyChangedFor(nameof(WallpaperControlsVisibility))]
    public partial string WallpaperFileNameText { get; set; } = "尚未选择背景图片";

    [ObservableProperty]
    public partial ImageSource? WallpaperPreview { get; set; }

    /// <summary>0–100.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WallpaperStatusText))]
    public partial double WallpaperOpacity { get; set; } = 100;

    /// <summary>0–100.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WallpaperStatusText))]
    public partial double WallpaperBlur { get; set; } = 40;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WallpaperStatusText))]
    public partial int WallpaperEffectIndex { get; set; } = 1;

    public bool HasWallpaperImage => WallpaperHelper.HasImage;

    public bool CanClearWallpaper => HasWallpaperImage;

    public Visibility WallpaperPreviewVisibility => HasWallpaperImage ? Visibility.Visible : Visibility.Collapsed;

    public Visibility WallpaperPlaceholderVisibility => HasWallpaperImage ? Visibility.Collapsed : Visibility.Visible;

    public Visibility WallpaperControlsVisibility =>
        WallpaperEnabled && HasWallpaperImage ? Visibility.Visible : Visibility.Collapsed;

    public string WallpaperStatusText =>
        !WallpaperEnabled
            ? (HasWallpaperImage ? "已关闭自定义壁纸" : "使用默认应用背景")
            : HasWallpaperImage
                ? $"透明度 {WallpaperOpacity:0}% · 模糊 {WallpaperBlur:0}% · {EffectLabel}"
                : "请先选择一张图片";

    private string EffectLabel => WallpaperEffectIndex switch
    {
        1 => "玻璃",
        2 => "磨砂",
        _ => "纯图",
    };

    // —— Notification settings ——

    [ObservableProperty]
    public partial bool IsLoadingNotificationSettings { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotificationSettingsStatusVisibility))]
    public partial string NotificationSettingsStatus { get; set; } = string.Empty;

    public Visibility NotificationSettingsStatusVisibility =>
        string.IsNullOrWhiteSpace(NotificationSettingsStatus) ? Visibility.Collapsed : Visibility.Visible;

    public Visibility NotificationPreferencesVisibility =>
        NotificationPreferences.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility NotificationPreferencesEmptyVisibility =>
        NotificationPreferences.Count == 0 && !IsLoadingNotificationSettings ? Visibility.Visible : Visibility.Collapsed;

    public Visibility PostWatchPreferencesVisibility =>
        PostWatchPreferences.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility PostWatchPreferencesEmptyVisibility =>
        PostWatchPreferences.Count == 0 && !IsLoadingNotificationSettings ? Visibility.Visible : Visibility.Collapsed;

    public Visibility PushSubscriptionsVisibility =>
        PushSubscriptions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility PushSubscriptionsEmptyVisibility =>
        PushSubscriptions.Count == 0 && !IsLoadingNotificationSettings ? Visibility.Visible : Visibility.Collapsed;

    // —— Accounts ——

    [ObservableProperty]
    public partial string CurrentAccountSummary { get; set; } = "未登录";

    public Visibility SavedAccountsVisibility =>
        SavedAccounts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SavedAccountsEmptyVisibility =>
        SavedAccounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    // —— Storage & Cache ——

    [ObservableProperty]
    public partial string CacheSizeText { get; set; } = "计算中…";

    [ObservableProperty]
    public partial string MediaCacheSizeText { get; set; } = "计算中…";

    [ObservableProperty]
    public partial string LocalChatDataSizeText { get; set; } = "计算中…";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanClearCache))]
    public partial bool IsBusyCache { get; set; }

    public bool CanClearCache => !IsBusyCache;

    [ObservableProperty]
    public partial bool IsBusyClearChat { get; set; }

    private bool CanClearLocalChatData() => !IsBusyClearChat;

    // —— MCP ——

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(McpDetailsVisibility))]
    public partial bool McpEnabled { get; set; }

    public Visibility McpDetailsVisibility => McpEnabled ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    public partial string McpEndpoint { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string McpAccessToken { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string McpStatusText { get; set; } = "未启用";

    // —— Updates ——

    [ObservableProperty]
    public partial bool CheckUpdatesOnStartup { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdates))]
    public partial bool IsCheckingUpdates { get; set; }

    public bool CanCheckUpdates => !IsCheckingUpdates;

    [ObservableProperty]
    public partial string UpdateStatusText { get; set; } = "点击检查 GitHub 最新版本";

    private Uri? _repositoryUri;

    public Uri RepositoryUri => _repositoryUri ??= new(_updateService.RepositoryUrl);

    public event EventHandler? LoggedOut;

    public event EventHandler<GitHubUpdateCheckResult>? UpdateAvailableFound;

    partial void OnCheckUpdatesOnStartupChanged(bool value) => AppSettings.CheckUpdatesOnStartup = value;

    partial void OnSelectedThemeIndexChanged(int value)
    {
        if (!_themeReady)
        {
            return;
        }

        ApplyTheme();
    }

    partial void OnCloseToTrayChanged(bool value) => AppSettings.CloseToTray = value;

    partial void OnMinimizeToTrayChanged(bool value) => AppSettings.MinimizeToTray = value;

    partial void OnUseSystemNotificationsChanged(bool value) => AppSettings.UseSystemNotifications = value;

    partial void OnChatMessageNotificationsChanged(bool value) => AppSettings.ChatMessageNotifications = value;

    partial void OnQuietHoursEnabledChanged(bool value) => AppSettings.ChatQuietHoursEnabled = value;

    partial void OnQuietHoursStartChanged(TimeSpan value) => AppSettings.ChatQuietHoursStart = value;

    partial void OnQuietHoursEndChanged(TimeSpan value) => AppSettings.ChatQuietHoursEnd = value;

    partial void OnNotificationKeywordsTextChanged(string value) => AppSettings.ChatNotificationKeywordsText = value;

    partial void OnIsLoadingNotificationSettingsChanged(bool value) => NotifyNotificationCollectionVisibility();

    partial void OnMcpEnabledChanged(bool value)
    {
        AppSettings.McpEnabled = value;
        if (_mcpReady)
        {
            _ = ApplyMcpStateAsync(value);
        }
    }

    private async Task ApplyMcpStateAsync(bool enabled)
    {
        try
        {
            if (enabled)
            {
                await _mcp.StartAsync().ConfigureAwait(true);
            }
            else
            {
                await _mcp.StopAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            _toast.Error("MCP 服务切换失败：" + ex.Message);
        }
        finally
        {
            RefreshMcpStatus();
        }
    }

    private void RefreshMcpStatus()
    {
        McpEndpoint = _mcp.Endpoint;
        McpStatusText = _mcp.IsRunning
            ? "运行中 · 仅允许本机令牌访问"
            : string.IsNullOrWhiteSpace(_mcp.LastError)
                ? "已关闭"
                : "启动失败：" + _mcp.LastError;
    }

    partial void OnWallpaperEnabledChanged(bool value)
    {
        if (!_wallpaperReady)
        {
            return;
        }

        if (value && !WallpaperHelper.HasImage)
        {
            WallpaperEnabled = false;
            _toast.Warning("请先选择一张背景图片");
            return;
        }

        WallpaperHelper.IsEnabled = value && WallpaperHelper.HasImage;
        PersistWallpaperAndApply();
    }

    partial void OnWallpaperOpacityChanged(double value)
    {
        if (!_wallpaperReady)
        {
            return;
        }

        ScheduleWallpaperSliders();
    }

    partial void OnWallpaperBlurChanged(double value)
    {
        if (!_wallpaperReady)
        {
            return;
        }

        ScheduleWallpaperSliders();
    }

    partial void OnWallpaperEffectIndexChanged(int value)
    {
        if (!_wallpaperReady)
        {
            return;
        }

        WallpaperHelper.EffectMode = value switch
        {
            1 => WallpaperEffectMode.Glass,
            2 => WallpaperEffectMode.Frosted,
            _ => WallpaperEffectMode.None,
        };
        PersistWallpaperAndApply();
    }

    private void LoadWallpaperState()
    {
        WallpaperEnabled = WallpaperHelper.IsEnabled && WallpaperHelper.HasImage;
        WallpaperOpacity = WallpaperHelper.OpacityPercent;
        WallpaperBlur = WallpaperHelper.BlurPercent;
        WallpaperEffectIndex = WallpaperHelper.EffectMode switch
        {
            WallpaperEffectMode.Frosted => 2,
            WallpaperEffectMode.None => 0,
            _ => 1,
        };
        RefreshWallpaperPreview();
    }

    private void RefreshWallpaperPreview()
    {
        if (WallpaperHelper.HasImage)
        {
            WallpaperFileNameText = Path.GetFileName(WallpaperHelper.ImagePath!) ?? "已选择背景图片";
            _ = RefreshWallpaperPreviewAsync();
        }
        else
        {
            WallpaperFileNameText = "尚未选择背景图片";
            WallpaperPreview = null;
        }

        NotifyWallpaperState();
    }

    private async Task RefreshWallpaperPreviewAsync()
    {
        try
        {
            WallpaperPreview = await WallpaperHelper.CreatePreviewImageSourceAsync(480)
                .ConfigureAwait(true);
        }
        catch
        {
            WallpaperPreview = null;
        }

        NotifyWallpaperState();
    }

    private void NotifyWallpaperState()
    {
        OnPropertyChanged(nameof(HasWallpaperImage));
        OnPropertyChanged(nameof(CanClearWallpaper));
        OnPropertyChanged(nameof(WallpaperPreviewVisibility));
        OnPropertyChanged(nameof(WallpaperPlaceholderVisibility));
        OnPropertyChanged(nameof(WallpaperControlsVisibility));
        OnPropertyChanged(nameof(WallpaperStatusText));
    }

    private void PersistWallpaperAndApply()
    {
        NotifyWallpaperState();
        WallpaperHelper.NotifyChanged();
        if (App.Window is MainWindow mw)
        {
            mw.ApplyWallpaper();
        }
    }

    private CancellationTokenSource? _wallpaperSliderCts;

    private async void ScheduleWallpaperSliders()
    {
        _wallpaperSliderCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _wallpaperSliderCts = cts;
        try
        {
            await Task.Delay(180, cts.Token);
            await UiDispatcher.RunAsync(() =>
            {
                if (!ReferenceEquals(_wallpaperSliderCts, cts) || cts.IsCancellationRequested) return;
                WallpaperHelper.OpacityPercent = WallpaperOpacity;
                WallpaperHelper.BlurPercent = WallpaperBlur;
                PersistWallpaperAndApply();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Wallpaper settings: {ex.GetType().Name}"); }
        finally { if (ReferenceEquals(_wallpaperSliderCts, cts)) _wallpaperSliderCts = null; }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task PickWallpaperAsync()
    {
        try
        {
            if (App.Window is null)
            {
                return;
            }

            var picker = new FileOpenPicker();
            picker.ViewMode = PickerViewMode.Thumbnail;
            picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".webp");
            picker.FileTypeFilter.Add(".bmp");

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.Window);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            WallpaperHelper.InstallImage(file.Path);
            WallpaperEnabled = true;
            RefreshWallpaperPreview();
            PersistWallpaperAndApply();
            _toast.Success("背景壁纸已更新");
        }
        catch (OperationCanceledException)
        {
            // Picker or operation cancelled.
        }
        catch (Exception ex)
        {
            _toast.Error("选择壁纸失败：" + ex.Message);
        }
    }

    [RelayCommand]
    private void ClearWallpaper()
    {
        WallpaperHelper.ClearImage();
        WallpaperEnabled = false;
        RefreshWallpaperPreview();
        PersistWallpaperAndApply();
        _toast.Show("已恢复默认背景");
    }

    private void ApplyTheme()
    {
        var theme = SelectedThemeIndex switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };

        ThemeHelper.SaveTheme(theme);
        ThemeHelper.ApplyToWindow(App.Window, theme);
        ThemeLabel = ThemeHelper.ToDisplayName(theme);
        _toast.Success($"主题已切换为{ThemeLabel}");
    }

    private void ResetNotificationSettingsState(Guid? currentAccountId)
    {
        Interlocked.Increment(ref _notificationGeneration);
        _lastLoadedAccountId = currentAccountId;
        _loadingNotificationSessionVersion = null;
        _loadingNotificationAccountId = null;
        _notificationsLoaded = false;
        IsLoadingNotificationSettings = false;
        NotificationPreferences.ReplaceAll([]);
        PostWatchPreferences.ReplaceAll([]);
        PushSubscriptions.ReplaceAll([]);
        NotificationSettingsStatus = string.Empty;
        NotifyNotificationCollectionVisibility();
    }

    private bool IsStaleNotificationContext(long sessionVersion, Guid accountId)
    {
        var currentAccountId = _authService.CurrentAccount?.Id ?? _sessions.ActiveAccountId;
        return _authSession.Version != sessionVersion
               || _authSession.IsTransitioning
               || !_authService.IsAuthenticated
               || currentAccountId != accountId;
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadNotificationSettingsAsync()
    {
        var sessionVersion = _authSession.Version;
        var accountId = _authService.CurrentAccount?.Id ?? _sessions.ActiveAccountId;
        if (!_authService.IsAuthenticated || accountId is not { } activeAccountId || activeAccountId == Guid.Empty)
        {
            ResetNotificationSettingsState(null);
            return;
        }

        if (_lastLoadedAccountId != activeAccountId)
        {
            ResetNotificationSettingsState(activeAccountId);
        }

        if (IsLoadingNotificationSettings
            && _loadingNotificationSessionVersion == sessionVersion
            && _loadingNotificationAccountId == activeAccountId)
        {
            return;
        }

        var gen = Interlocked.Increment(ref _notificationGeneration);
        _loadingNotificationSessionVersion = sessionVersion;
        _loadingNotificationAccountId = activeAccountId;
        IsLoadingNotificationSettings = true;

        using var linkedCts = _authSession.LinkCancellation(sessionVersion, _pageCts?.Token ?? CancellationToken.None);
        var ct = linkedCts.Token;
        try
        {
            var preferenceTask = _api.GetNotificationPreferencesAsync(ct);
            var watchTask = _api.GetPostWatchPreferencesAsync(ct);
            var pushTask = _api.GetNotificationPushSubscriptionsAsync(ct);
            await Task.WhenAll(preferenceTask, watchTask, pushTask).ConfigureAwait(true);

            if (gen != Interlocked.Read(ref _notificationGeneration)
                || IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                return;
            }

            var custom = (await preferenceTask.ConfigureAwait(true))
                .ToDictionary(x => x.Topic, StringComparer.OrdinalIgnoreCase);
            var prefRows = new List<NotificationPreferenceRowViewModel>(NotificationTopics.Length);
            foreach (var (topic, description) in NotificationTopics)
            {
                prefRows.Add(new NotificationPreferenceRowViewModel(
                    topic,
                    description,
                    custom.TryGetValue(topic, out var value)
                        ? value.Preference
                        : NotificationPreferenceLevel.Normal));
            }

            NotificationPreferences.ReplaceAll(prefRows);

            var watchList = await watchTask.ConfigureAwait(true);
            var watchRows = new List<PostWatchPreferenceRowViewModel>(watchList.Count);
            foreach (var item in watchList)
            {
                watchRows.Add(new PostWatchPreferenceRowViewModel(item));
            }

            PostWatchPreferences.ReplaceAll(watchRows);

            var pushList = await pushTask.ConfigureAwait(true);
            var pushRows = new List<NotificationPushSubscriptionRowViewModel>(pushList.Count);
            foreach (var item in pushList)
            {
                pushRows.Add(new NotificationPushSubscriptionRowViewModel(item));
            }

            PushSubscriptions.ReplaceAll(pushRows);

            _lastLoadedAccountId = activeAccountId;
            _notificationsLoaded = true;
            NotificationSettingsStatus = string.Empty;
        }
        catch (OperationCanceledException)
        {
            // Left settings page or switched account before cloud settings returned.
        }
        catch (Exception ex)
        {
            if (gen == Interlocked.Read(ref _notificationGeneration)
                && !IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                NotificationSettingsStatus = "无法同步云端通知设置：" + ex.Message;
            }
        }
        finally
        {
            if (gen == Interlocked.Read(ref _notificationGeneration))
            {
                _loadingNotificationSessionVersion = null;
                _loadingNotificationAccountId = null;
                IsLoadingNotificationSettings = false;
                NotifyNotificationCollectionVisibility();
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SaveNotificationPreferenceAsync(NotificationPreferenceRowViewModel? row)
    {
        if (row is null || IsLoadingNotificationSettings)
        {
            return;
        }

        var sessionVersion = _authSession.Version;
        var accountId = _authService.CurrentAccount?.Id ?? _sessions.ActiveAccountId;
        if (!_authService.IsAuthenticated
            || accountId is not { } activeAccountId
            || activeAccountId == Guid.Empty
            || _lastLoadedAccountId != activeAccountId)
        {
            return;
        }

        var nextLevel = Math.Clamp(row.LevelIndex, 0, 2);
        if (nextLevel == row.LastSavedLevelIndex)
        {
            return;
        }

        using var linkedCts = _authSession.LinkCancellation(sessionVersion, _pageCts?.Token ?? CancellationToken.None);
        try
        {
            await _api.SetNotificationPreferenceAsync(
                row.Topic,
                (NotificationPreferenceLevel)nextLevel,
                linkedCts.Token).ConfigureAwait(true);

            if (IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                return;
            }

            row.LastSavedLevelIndex = nextLevel;
            NotificationSettingsStatus = $"已保存“{row.Description}”提醒方式";
        }
        catch (OperationCanceledException)
        {
            if (!IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                row.LevelIndex = row.LastSavedLevelIndex;
            }
        }
        catch (SolarApiException ex)
        {
            if (!IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                row.LevelIndex = row.LastSavedLevelIndex;
                _toast.Error($"保存失败：{ex.ApiMessage ?? ex.Message}");
            }
        }
        catch (Exception ex)
        {
            if (!IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                row.LevelIndex = row.LastSavedLevelIndex;
                _toast.Error($"保存失败：{ex.Message}");
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SavePostWatchPreferencesAsync()
    {
        var sessionVersion = _authSession.Version;
        var accountId = _authService.CurrentAccount?.Id ?? _sessions.ActiveAccountId;
        if (!_authService.IsAuthenticated
            || accountId is not { } activeAccountId
            || activeAccountId == Guid.Empty
            || _lastLoadedAccountId != activeAccountId)
        {
            return;
        }

        using var linkedCts = _authSession.LinkCancellation(sessionVersion, _pageCts?.Token ?? CancellationToken.None);
        try
        {
            var request = new PostWatchPreferencesRequest();
            foreach (var row in PostWatchPreferences)
            {
                var filters = new PostWatchFiltersRequest
                {
                    Reactions = row.NotifyReactions,
                    Replies = row.NotifyReplies,
                    Chains = row.NotifyChains,
                    Forwards = row.NotifyForwards,
                    Edits = row.NotifyEdits,
                };
                switch (row.Source)
                {
                    case "bookmark": request.Bookmark = filters; break;
                    case "reaction": request.Reaction = filters; break;
                    case "reply": request.Reply = filters; break;
                }
            }

            await _api.UpdatePostWatchPreferencesAsync(request, linkedCts.Token).ConfigureAwait(true);
            if (IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                return;
            }

            _toast.Success("帖子互动提醒设置已保存");
            NotificationSettingsStatus = string.Empty;
        }
        catch (OperationCanceledException)
        {
            // Account switched or page left.
        }
        catch (SolarApiException ex)
        {
            if (!IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                _toast.Error($"保存失败：{ex.ApiMessage ?? ex.Message}");
            }
        }
        catch (Exception ex)
        {
            if (!IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                _toast.Error($"保存失败：{ex.Message}");
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task RegisterSopPushAsync()
    {
        var sessionVersion = _authSession.Version;
        var accountId = _authService.CurrentAccount?.Id ?? _sessions.ActiveAccountId;
        if (!_authService.IsAuthenticated || accountId is not { } activeAccountId || activeAccountId == Guid.Empty)
        {
            return;
        }

        using var linkedCts = _authSession.LinkCancellation(sessionVersion, _pageCts?.Token ?? CancellationToken.None);
        try
        {
            await _api.RegisterSopNotificationSubscriptionAsync(linkedCts.Token).ConfigureAwait(true);
            if (IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                return;
            }

            await LoadNotificationSettingsAsync().ConfigureAwait(true);
            if (IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                return;
            }

            _toast.Success("桌面实时推送已启用");
        }
        catch (OperationCanceledException)
        {
            // Account switched or page left.
        }
        catch (SolarApiException ex)
        {
            if (!IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                _toast.Error($"启用推送失败：{ex.ApiMessage ?? ex.Message}");
            }
        }
        catch (Exception ex)
        {
            if (!IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                _toast.Error($"启用推送失败：{ex.Message}");
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task DeletePushSubscriptionAsync(NotificationPushSubscriptionRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        var sessionVersion = _authSession.Version;
        var accountId = _authService.CurrentAccount?.Id ?? _sessions.ActiveAccountId;
        if (!_authService.IsAuthenticated
            || accountId is not { } activeAccountId
            || activeAccountId == Guid.Empty
            || _lastLoadedAccountId != activeAccountId)
        {
            return;
        }

        using var linkedCts = _authSession.LinkCancellation(sessionVersion, _pageCts?.Token ?? CancellationToken.None);
        try
        {
            await _api.DeleteNotificationPushSubscriptionAsync(row.Id, linkedCts.Token).ConfigureAwait(true);
            if (IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                return;
            }

            PushSubscriptions.Remove(row);
            NotifyNotificationCollectionVisibility();
            _toast.Success("已移除推送设备");
        }
        catch (OperationCanceledException)
        {
            // Account switched or page left.
        }
        catch (SolarApiException ex)
        {
            if (!IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                _toast.Error($"移除失败：{ex.ApiMessage ?? ex.Message}");
            }
        }
        catch (Exception ex)
        {
            if (!IsStaleNotificationContext(sessionVersion, activeAccountId))
            {
                _toast.Error($"移除失败：{ex.Message}");
            }
        }
    }

    [RelayCommand]
    private void RefreshAccounts()
    {
        var activeId = _authService.CurrentAccount?.Id ?? _sessions.ActiveAccountId;
        var current = _authService.CurrentAccount;
        CurrentAccountSummary = current is not null && _authService.IsAuthenticated
            ? (!string.IsNullOrWhiteSpace(current.Nick) && !string.IsNullOrWhiteSpace(current.Name)
                ? $"{current.Nick} (@{current.Name})"
                : FirstNonEmpty(current.Nick, current.Name) ?? "已登录")
            : "当前未登录";

        var profiles = _sessions.GetProfiles();
        var rows = new List<SavedAccountRowViewModel>(profiles.Count);
        foreach (var p in profiles)
        {
            rows.Add(new SavedAccountRowViewModel(p, activeId is { } id && p.AccountId == id));
        }

        SavedAccounts.ReplaceAll(rows);

        OnPropertyChanged(nameof(SavedAccountsVisibility));
        OnPropertyChanged(nameof(SavedAccountsEmptyVisibility));
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SwitchAccountAsync(SavedAccountProfile? profile)
    {
        if (profile is null)
        {
            return;
        }

        try
        {
            ResetNotificationSettingsState(null);
            _cacheStatsLoaded = false;

            await _authService.SwitchAccountAsync(profile.AccountId).ConfigureAwait(true);
            if (_authService.IsAuthenticated)
            {
                ResetNotificationSettingsState(_authService.CurrentAccount?.Id ?? _sessions.ActiveAccountId);
                _toast.Success($"已切换到 {profile.DisplayLabel}");
                _systemNotifications.Show("账号已切换", profile.DisplayLabel);
                RefreshAccounts();
                await RefreshCacheStatsAsync();
                _ = LoadNotificationSettingsAsync();
            }
            else
            {
                _toast.Error("该账号登录凭证已失效，请重新登录");
                LoggedOut?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by another session transition.
        }
        catch (Exception ex)
        {
            _toast.Error("切换账户失败：" + ex.Message);
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task RemoveAccountAsync(SavedAccountProfile? profile)
    {
        if (profile is null)
        {
            return;
        }

        try
        {
            await _sessions.RemoveAsync(profile.AccountId).ConfigureAwait(true);
            var currentId = _authService.CurrentAccount?.Id ?? _sessions.ActiveAccountId;
            if (_lastLoadedAccountId != currentId)
            {
                ResetNotificationSettingsState(currentId);
            }

            RefreshAccounts();
            _toast.Show($"已移除本地账户 {profile.DisplayLabel}");
            if (_sessions.ActiveAccountId is null && !_authService.IsAuthenticated)
            {
                try { App.Services.GetService<IChatMessageNotifier>()?.Stop(); } catch { }
                if (App.Window is MainWindow mainWindow)
                {
                    mainWindow.NavigateToLogin();
                }

                LoggedOut?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled during session transition.
        }
        catch (Exception ex)
        {
            _toast.Error(ex.Message);
        }
    }

    [RelayCommand]
    private void RegisterProtocol()
    {
        _deepLinks.EnsureProtocolRegistered();
        AppSettings.ProtocolRegisteredOnce = true;
        ProtocolStatusText = "已关联 solian:// 链接协议";
        _toast.Success("已注册 solian:// 链接协议");
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ClearOfflineCacheAsync()
    {
        if (IsBusyCache)
        {
            return;
        }

        try
        {
            IsBusyCache = true;
            var failed = await Task.Run(OfflineCache.ClearAll);
            if (failed == 0)
            {
                _toast.Success("已清理离线数据缓存");
            }
            else
            {
                _toast.Warning($"已清理大部分缓存，有 {failed} 个文件正被占用");
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled.
        }
        catch (Exception ex)
        {
            _toast.Error($"清理缓存失败：{ex.Message}");
        }
        finally
        {
            IsBusyCache = false;
            await RefreshCacheStatsAsync();
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ClearMediaCacheAsync()
    {
        if (IsBusyCache)
        {
            return;
        }

        try
        {
            IsBusyCache = true;
            _imageLoader.Clear();
            var failed = await Task.Run(() =>
            {
                var failedCount = 0;
                var root = AppPaths.CacheDirectory;
                foreach (var folder in new[] { "image-thumbnails", "video-thumbnails", "videos" })
                {
                    var dir = Path.Combine(root, folder);
                    if (!Directory.Exists(dir))
                    {
                        continue;
                    }

                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        try { File.Delete(file); }
                        catch (IOException) { failedCount++; }
                        catch (UnauthorizedAccessException) { failedCount++; }
                    }
                }

                return failedCount;
            });

            if (failed == 0)
            {
                _toast.Success("已清理媒体与缩略图缓存");
            }
            else
            {
                _toast.Warning($"已清理大部分媒体缓存，有 {failed} 个文件正被占用");
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled.
        }
        catch (Exception ex)
        {
            _toast.Error($"清理媒体缓存失败：{ex.Message}");
        }
        finally
        {
            IsBusyCache = false;
            await RefreshCacheStatsAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanClearLocalChatData), FlowExceptionsToTaskScheduler = true)]
    private async Task ClearLocalChatDataAsync()
    {
        var accountId = _authService.CurrentAccount?.Id
                        ?? _sessions.ActiveAccountId
                        ?? _accountDb.BoundAccountId;
        if (accountId is not { } id || id == Guid.Empty)
        {
            _toast.Warning("当前未登录，无法清除本地聊天记录");
            return;
        }

        try
        {
            IsBusyClearChat = true;
            ClearLocalChatDataCommand.NotifyCanExecuteChanged();
            await _authSession.Mutex.WaitAsync().ConfigureAwait(true);
            try
            {
                if (_authService.CurrentAccount?.Id != id || _accountDb.BoundAccountId != id)
                {
                    throw new InvalidOperationException("当前登录账号已变更，请重试。");
                }

                await _writePump.CompleteAndDrainAsync().ConfigureAwait(true);
                try
                {
                    _accountDb.ResetBoundDatabase();
                    _chatCache.ClearMessageWindows();
                    _imageLoader.Clear();
                    await _accountDb.WaitUntilReadyAsync().ConfigureAwait(true);
                }
                finally
                {
                    if (_accountDb.BoundAccountId == id)
                    {
                        _chatCache.BindAccount(id);
                        _writePump.EnsureRunning();
                    }
                }
            }
            finally
            {
                _authSession.Mutex.Release();
            }

            await RefreshCacheStatsAsync();
            _toast.Success("已清除本地聊天记录缓存");
        }
        catch (OperationCanceledException)
        {
            // Cancelled during session transition.
        }
        catch (Exception ex)
        {
            _toast.Error("清除本地聊天记录失败：" + ex.Message);
        }
        finally
        {
            IsBusyClearChat = false;
            ClearLocalChatDataCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task RefreshCacheStatsAsync()
    {
        var version = ++_cacheStatsVersion;
        var ct = _pageCts?.Token ?? CancellationToken.None;
        var dbPath = _accountDb.BoundDatabasePath;
        (string json, string media, string dbSize) stats;
        try
        {
            stats = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var root = AppPaths.CacheDirectory;
                var json = Measure(() => OfflineCache.DirectorySize(root, "*.json"));
                ct.ThrowIfCancellationRequested();
                var media = Measure(() => new[] { "image-thumbnails", "video-thumbnails", "videos" }
                    .Sum(folder => OfflineCache.DirectorySize(Path.Combine(root, folder), "*", recursive: true)));
                ct.ThrowIfCancellationRequested();
                var dbSize = string.IsNullOrWhiteSpace(dbPath)
                    ? "未登录"
                    : Measure(() => new[] { dbPath, dbPath + "-wal", dbPath + "-shm" }.Sum(DatabaseFileSize));
                return (json, media, dbSize);
            }, ct);
        }
        catch (OperationCanceledException)
        {
            _cacheStatsLoaded = false;
            return;
        }
        catch (Exception)
        {
            _cacheStatsLoaded = false;
            return;
        }

        if (version != _cacheStatsVersion || ct.IsCancellationRequested) return;
        _cacheStatsLoaded = true;
        CacheSizeText = stats.json;
        MediaCacheSizeText = stats.media;
        LocalChatDataSizeText = dbPath == _accountDb.BoundDatabasePath ? stats.dbSize : "请刷新";
    }

    private static long DatabaseFileSize(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (FileNotFoundException) { return 0; }
        catch (DirectoryNotFoundException) { return 0; }
    }

    private static string Measure(Func<long> measure)
    {
        try
        {
            var bytes = measure();
            return bytes switch
            {
                < 1024 => $"{bytes} B",
                < 1024 * 1024 => $"{bytes / 1024d:0.#} KB",
                < 1024 * 1024 * 1024 => $"{bytes / (1024d * 1024):0.##} MB",
                _ => $"{bytes / (1024d * 1024 * 1024):0.##} GB",
            };
        }
        catch (IOException) { return "无法读取"; }
        catch (UnauthorizedAccessException) { return "无法读取"; }
    }

    private void NotifyNotificationCollectionVisibility()
    {
        OnPropertyChanged(nameof(NotificationPreferencesVisibility));
        OnPropertyChanged(nameof(NotificationPreferencesEmptyVisibility));
        OnPropertyChanged(nameof(PostWatchPreferencesVisibility));
        OnPropertyChanged(nameof(PostWatchPreferencesEmptyVisibility));
        OnPropertyChanged(nameof(PushSubscriptionsVisibility));
        OnPropertyChanged(nameof(PushSubscriptionsEmptyVisibility));
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LogoutAsync()
    {
        try
        {
            await _authService.LogoutAsync().ConfigureAwait(false);
        }
        catch
        {
            // Local sign-out still proceeds even if the network logout fails.
        }

        try
        {
            App.Services.GetService<IChatMessageNotifier>()?.Stop();
        }
        catch
        {
            // ignore
        }

        void FinishOnUi()
        {
            try
            {
                _toast.Success("已退出登录");
            }
            catch
            {
                // ignore
            }

            if (App.Window is MainWindow mainWindow)
            {
                mainWindow.NavigateToLogin();
            }

            LoggedOut?.Invoke(this, EventArgs.Empty);
        }

        var dq = App.DispatcherQueue;
        if (dq is null || dq.HasThreadAccess)
        {
            FinishOnUi();
        }
        else if (!dq.TryEnqueue(FinishOnUi))
        {
            FinishOnUi();
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task CheckForUpdatesAsync()
    {
        if (IsCheckingUpdates)
        {
            return;
        }

        try
        {
            IsCheckingUpdates = true;
            UpdateStatusText = "正在检查 GitHub 最新版本…";
            var result = await _updateService.CheckForUpdatesAsync().ConfigureAwait(true);

            if (!result.IsSuccess)
            {
                UpdateStatusText = result.ErrorMessage ?? "检查更新失败";
                _toast.Error(UpdateStatusText);
                return;
            }

            if (result.HasUpdate)
            {
                AppSettings.SkippedUpdateVersion = string.Empty;
                UpdateStatusText = $"发现新版本 {result.LatestVersion}";
                UpdateAvailableFound?.Invoke(this, result);
            }
            else
            {
                UpdateStatusText = $"当前已是最新版本（v{VersionText}）";
                _toast.Success(UpdateStatusText);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled.
        }
        catch (Exception ex)
        {
            UpdateStatusText = "检查更新失败：" + ex.Message;
            _toast.Error(UpdateStatusText);
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    private static string? FirstNonEmpty(params ReadOnlySpan<string?> values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static string FormatInitialUpdateStatus(GitHubUpdateCheckResult? last, string currentVersion)
    {
        if (last is null)
        {
            return "点击检查 GitHub 最新版本";
        }

        if (!last.IsSuccess)
        {
            return last.ErrorMessage ?? "上次检查更新失败";
        }

        return last.HasUpdate
            ? $"发现新版本 {last.LatestVersion}"
            : $"当前已是最新版本（v{currentVersion}）";
    }
}
