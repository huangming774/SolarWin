using System.Collections.ObjectModel;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SolarWin.Data;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;
using Windows.ApplicationModel;
using Windows.Storage.Pickers;

namespace SolarWin.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly IAuthService _authService;
    private readonly AuthSessionGate _authSession;
    private readonly IToastService _toast;
    private readonly IAccountSessionService _sessions;
    private readonly IDeepLinkService _deepLinks;
    private readonly ISystemNotificationService _systemNotifications;
    private readonly ITrayService _tray;
    private readonly IMcpBridgeService _mcp;
    private readonly IAccountDbContextFactory _accountDb;
    private readonly IChatWritePump _writePump;
    private readonly IChatDataCache _chatCache;
    private readonly DysonFileImageLoader _imageLoader;
    private readonly ISolarApiClient _api;
    private bool _wallpaperReady;
    private bool _mcpReady;

    public SettingsViewModel(
        IAuthService authService,
        AuthSessionGate authSession,
        IToastService toast,
        IAccountSessionService sessions,
        IDeepLinkService deepLinks,
        ISystemNotificationService systemNotifications,
        ITrayService tray,
        IMcpBridgeService mcp,
        IAccountDbContextFactory accountDb,
        IChatWritePump writePump,
        IChatDataCache chatCache,
        DysonFileImageLoader imageLoader,
        ISolarApiClient api)
    {
        _authService = authService;
        _authSession = authSession;
        _toast = toast;
        _sessions = sessions;
        _deepLinks = deepLinks;
        _systemNotifications = systemNotifications;
        _tray = tray;
        _mcp = mcp;
        _accountDb = accountDb;
        _writePump = writePump;
        _chatCache = chatCache;
        _imageLoader = imageLoader;
        _api = api;
        VersionText = ResolveVersion();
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
        FileThumbnailMaxConcurrency = AppSettings.FileThumbnailMaxConcurrency;
        McpEnabled = AppSettings.McpEnabled;
        McpEndpoint = _mcp.Endpoint;
        McpAccessToken = AppSettings.McpAccessToken;
        RefreshMcpStatus();
        LoadWallpaperState();
        RefreshAccounts();
        RefreshCacheStats();
        RefreshWritePumpStats();
        RefreshTrayStatus();
        _wallpaperReady = true;
        _mcpReady = true;
        _ = LoadNotificationSettingsAsync();
    }

    public ObservableCollection<SavedAccountProfile> SavedAccounts { get; } = [];

    public ObservableCollection<NotificationPreferenceRowViewModel> NotificationPreferences { get; } = [];

    public ObservableCollection<PostWatchPreferenceRowViewModel> PostWatchPreferences { get; } = [];

    public ObservableCollection<NotificationPushSubscriptionRowViewModel> PushSubscriptions { get; } = [];

    [ObservableProperty]
    public partial bool IsLoadingNotificationSettings { get; set; }

    [ObservableProperty]
    public partial string NotificationSettingsStatus { get; set; } = string.Empty;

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
    public partial string VersionText { get; set; } = "2.0.3";

    [ObservableProperty]
    public partial string ThemeLabel { get; set; } = "跟随系统";

    [ObservableProperty]
    public partial int SelectedThemeIndex { get; set; }

    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    [ObservableProperty]
    public partial bool CloseToTray { get; set; }

    [ObservableProperty]
    public partial bool MinimizeToTray { get; set; }

    [ObservableProperty]
    public partial bool UseSystemNotifications { get; set; }

    [ObservableProperty]
    public partial bool ChatMessageNotifications { get; set; }

    [ObservableProperty]
    public partial double FileThumbnailMaxConcurrency { get; set; } = 4;

    [ObservableProperty]
    public partial bool McpEnabled { get; set; }

    [ObservableProperty]
    public partial string McpEndpoint { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string McpAccessToken { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string McpStatusText { get; set; } = "MCP 服务未启用";

    [ObservableProperty]
    public partial string CacheSizeText { get; set; } = "—";

    [ObservableProperty]
    public partial string LocalChatDbPathText { get; set; } = "—";

    [ObservableProperty]
    public partial string WritePumpStatsText { get; set; } = "—";

    [ObservableProperty]
    public partial string ProtocolStatusText { get; set; } =
        AppSettings.ProtocolRegisteredOnce ? "solian:// 已尝试注册到当前用户" : "尚未注册协议";

    [ObservableProperty]
    public partial string TrayStatusText { get; set; } = string.Empty;

    // —— Wallpaper ——

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WallpaperStatusText))]
    public partial bool WallpaperEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WallpaperStatusText))]
    public partial string WallpaperPathText { get; set; } = "未选择图片";

    [ObservableProperty]
    /// <summary>GPU-backed wallpaper preview (CanvasImageSource) or null.</summary>
    public partial ImageSource? WallpaperPreview { get; set; }

    /// <summary>0–100.</summary>
    [ObservableProperty]
    public partial double WallpaperOpacity { get; set; } = 100;

    /// <summary>0–100.</summary>
    [ObservableProperty]
    public partial double WallpaperBlur { get; set; } = 40;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGlassEffect))]
    [NotifyPropertyChangedFor(nameof(IsFrostedEffect))]
    public partial int WallpaperEffectIndex { get; set; } = 1;

    public bool IsGlassEffect
    {
        get => WallpaperEffectIndex == 1;
        set
        {
            if (value)
            {
                WallpaperEffectIndex = 1;
            }
            else if (WallpaperEffectIndex == 1)
            {
                WallpaperEffectIndex = 0;
            }
        }
    }

    public bool IsFrostedEffect
    {
        get => WallpaperEffectIndex == 2;
        set
        {
            if (value)
            {
                WallpaperEffectIndex = 2;
            }
            else if (WallpaperEffectIndex == 2)
            {
                WallpaperEffectIndex = 0;
            }
        }
    }

    public string WallpaperStatusText =>
        !WallpaperEnabled
            ? "壁纸已关闭"
            : WallpaperHelper.HasImage
                ? $"已启用 · 透明 {WallpaperOpacity:0}% · 模糊 {WallpaperBlur:0}% · {EffectLabel}"
                : "请先选择一张图片";

    private string EffectLabel => WallpaperEffectIndex switch
    {
        1 => "玻璃",
        2 => "磨砂",
        _ => "纯图",
    };

    public event EventHandler? LoggedOut;

    partial void OnCloseToTrayChanged(bool value) => AppSettings.CloseToTray = value;

    partial void OnMinimizeToTrayChanged(bool value) => AppSettings.MinimizeToTray = value;

    partial void OnUseSystemNotificationsChanged(bool value) => AppSettings.UseSystemNotifications = value;

    partial void OnChatMessageNotificationsChanged(bool value) => AppSettings.ChatMessageNotifications = value;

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
            StatusMessage = "MCP 服务切换失败：" + ex.Message;
            _toast.Error(StatusMessage);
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
            ? "MCP 服务运行中 · 仅允许本机令牌访问"
            : string.IsNullOrWhiteSpace(_mcp.LastError)
                ? "MCP 服务已关闭，不占用监听端口"
                : "MCP 启动失败：" + _mcp.LastError;
    }

    partial void OnFileThumbnailMaxConcurrencyChanged(double value)
    {
        if (!double.IsNaN(value))
        {
            AppSettings.FileThumbnailMaxConcurrency = (int)Math.Round(value);
        }
    }

    partial void OnWallpaperEnabledChanged(bool value)
    {
        if (!_wallpaperReady)
        {
            return;
        }

        WallpaperHelper.IsEnabled = value && WallpaperHelper.HasImage;
        if (value && !WallpaperHelper.HasImage)
        {
            WallpaperEnabled = false;
            StatusMessage = "请先选择壁纸图片";
            return;
        }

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
        OnPropertyChanged(nameof(IsGlassEffect));
        OnPropertyChanged(nameof(IsFrostedEffect));
        OnPropertyChanged(nameof(WallpaperStatusText));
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
            WallpaperPathText = WallpaperHelper.ImagePath!;
            _ = RefreshWallpaperPreviewAsync();
        }
        else
        {
            WallpaperPathText = "未选择图片";
            WallpaperPreview = null;
        }

        OnPropertyChanged(nameof(WallpaperStatusText));
    }

    private async Task RefreshWallpaperPreviewAsync()
    {
        try
        {
            // GPU surface, long edge 480 — avoids full-res BitmapImage (~32MB for 4K).
            WallpaperPreview = await WallpaperHelper.CreatePreviewImageSourceAsync(480)
                .ConfigureAwait(true);
        }
        catch
        {
            WallpaperPreview = null;
        }

        OnPropertyChanged(nameof(WallpaperStatusText));
    }

    private void PersistWallpaperAndApply()
    {
        OnPropertyChanged(nameof(WallpaperStatusText));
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

    [RelayCommand]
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
            StatusMessage = "壁纸已设置";
            _toast.Success(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusMessage = "选择壁纸失败：" + ex.Message;
            _toast.Error(StatusMessage);
        }
    }

    [RelayCommand]
    private void ClearWallpaper()
    {
        WallpaperHelper.ClearImage();
        WallpaperEnabled = false;
        RefreshWallpaperPreview();
        PersistWallpaperAndApply();
        StatusMessage = "已清除壁纸";
        _toast.Show(StatusMessage);
    }



    [RelayCommand]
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
        StatusMessage = $"主题已切换为：{ThemeLabel}";
        _toast.Success(StatusMessage);
    }

    [RelayCommand]
    private async Task LoadNotificationSettingsAsync()
    {
        if (IsLoadingNotificationSettings)
        {
            return;
        }

        IsLoadingNotificationSettings = true;
        try
        {
            var preferenceTask = _api.GetNotificationPreferencesAsync();
            var watchTask = _api.GetPostWatchPreferencesAsync();
            var pushTask = _api.GetNotificationPushSubscriptionsAsync();
            await Task.WhenAll(preferenceTask, watchTask, pushTask).ConfigureAwait(true);

            var custom = (await preferenceTask.ConfigureAwait(true))
                .ToDictionary(x => x.Topic, StringComparer.OrdinalIgnoreCase);
            NotificationPreferences.Clear();
            foreach (var (topic, description) in NotificationTopics)
            {
                NotificationPreferences.Add(new NotificationPreferenceRowViewModel(
                    topic,
                    description,
                    custom.TryGetValue(topic, out var value)
                        ? value.Preference
                        : NotificationPreferenceLevel.Normal));
            }

            PostWatchPreferences.Clear();
            foreach (var item in await watchTask.ConfigureAwait(true))
            {
                PostWatchPreferences.Add(new PostWatchPreferenceRowViewModel(item));
            }

            PushSubscriptions.Clear();
            foreach (var item in await pushTask.ConfigureAwait(true))
            {
                PushSubscriptions.Add(new NotificationPushSubscriptionRowViewModel(item));
            }

            NotificationSettingsStatus = "通知设置已刷新";
        }
        catch (Exception ex)
        {
            NotificationSettingsStatus = "通知设置暂不可用：" + ex.Message;
        }
        finally
        {
            IsLoadingNotificationSettings = false;
        }
    }

    [RelayCommand]
    private async Task SaveNotificationPreferenceAsync(NotificationPreferenceRowViewModel? row)
    {
        if (row is null) return;
        try
        {
            await _api.SetNotificationPreferenceAsync(
                row.Topic,
                (NotificationPreferenceLevel)Math.Clamp(row.LevelIndex, 0, 2)).ConfigureAwait(true);
            NotificationSettingsStatus = $"已更新 {row.Description}";
        }
        catch (SolarApiException ex)
        {
            NotificationSettingsStatus = $"更新失败：{ex.ApiMessage ?? ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SavePostWatchPreferencesAsync()
    {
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

            await _api.UpdatePostWatchPreferencesAsync(request).ConfigureAwait(true);
            NotificationSettingsStatus = "帖子 Watch 设置已保存";
        }
        catch (SolarApiException ex)
        {
            NotificationSettingsStatus = $"帖子 Watch 保存失败：{ex.ApiMessage ?? ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RegisterSopPushAsync()
    {
        try
        {
            await _api.RegisterSopNotificationSubscriptionAsync().ConfigureAwait(true);
            await LoadNotificationSettingsAsync().ConfigureAwait(true);
            NotificationSettingsStatus = "SOP 推送订阅已注册";
        }
        catch (SolarApiException ex)
        {
            NotificationSettingsStatus = $"SOP 注册失败：{ex.ApiMessage ?? ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeletePushSubscriptionAsync(NotificationPushSubscriptionRowViewModel? row)
    {
        if (row is null) return;
        try
        {
            await _api.DeleteNotificationPushSubscriptionAsync(row.Id).ConfigureAwait(true);
            PushSubscriptions.Remove(row);
            NotificationSettingsStatus = "推送订阅已删除";
        }
        catch (SolarApiException ex)
        {
            NotificationSettingsStatus = $"删除订阅失败：{ex.ApiMessage ?? ex.Message}";
        }
    }

    [RelayCommand]
    private void RefreshAccounts()
    {
        SavedAccounts.Clear();
        foreach (var p in _sessions.GetProfiles())
        {
            SavedAccounts.Add(p);
        }
    }

    [RelayCommand]
    private async Task SwitchAccountAsync(SavedAccountProfile? profile)
    {
        if (profile is null)
        {
            return;
        }

        try
        {
            StatusMessage = $"正在切换到 {profile.DisplayLabel}…";
            await _authService.SwitchAccountAsync(profile.AccountId).ConfigureAwait(true);
            if (_authService.IsAuthenticated)
            {
                StatusMessage = $"已切换到 {profile.DisplayLabel}";
                _toast.Success(StatusMessage);
                _systemNotifications.Show("账号已切换", profile.DisplayLabel);
                RefreshAccounts();
            }
            else
            {
                StatusMessage = "切换失败：该账号没有本地 token，请重新登录。";
                _toast.Error(StatusMessage);
                LoggedOut?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = "切换失败：" + ex.Message;
            _toast.Error(StatusMessage);
        }
    }

    [RelayCommand]
    private async Task RemoveAccountAsync(SavedAccountProfile? profile)
    {
        if (profile is null)
        {
            return;
        }

        try
        {
            await _sessions.RemoveAsync(profile.AccountId).ConfigureAwait(true);
            RefreshAccounts();
            StatusMessage = $"已移除本地账号 {profile.DisplayLabel}";
            _toast.Show(StatusMessage);
            if (_sessions.ActiveAccountId is null && !_authService.IsAuthenticated)
            {
                LoggedOut?.Invoke(this, EventArgs.Empty);
            }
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
        ProtocolStatusText = "solian:// 已写入当前用户注册表";
        StatusMessage = ProtocolStatusText + "。可在浏览器或运行框测试 solian://settings";
        _toast.Success("协议已注册");
    }

    [RelayCommand]
    private void TestSystemNotification()
    {
        _systemNotifications.Show(
            "Solar Network",
            "这是一条 Windows 系统通知测试。",
            launchArgs: "solian://settings");
        StatusMessage = "已发送系统通知（若未显示，请检查系统通知权限）。";
    }

    [RelayCommand]
    private void TestTray()
    {
        _tray.EnsureVisible();
        RefreshTrayStatus();
        if (_tray.IsInitialized)
        {
            _tray.ShowBalloon("Solar Network", "托盘图标已就绪。请看任务栏右下角应用图标。");
            StatusMessage = "托盘已刷新。请查看任务栏右下角（可能在 ^ 隐藏图标里）。";
            _toast.Success(StatusMessage);
        }
        else
        {
            StatusMessage = "托盘仍未初始化：" + (_tray.LastError ?? "未知错误");
            _toast.Error(StatusMessage);
        }
    }

    [RelayCommand]
    private void MinimizeToTrayNow()
    {
        if (App.Window is MainWindow mw)
        {
            mw.HideToTray();
            StatusMessage = "已请求最小化到托盘。";
        }
    }

    [RelayCommand]
    private void RefreshTrayStatus()
    {
        TrayStatusText = _tray.IsInitialized
            ? "托盘状态：已创建（任务栏右下角 .ico 图标）"
            : "托盘状态：未创建" + (string.IsNullOrWhiteSpace(_tray.LastError) ? string.Empty : " — " + _tray.LastError);
    }

    [RelayCommand]
    private void ClearOfflineCache()
    {
        OfflineCache.ClearAll();
        RefreshCacheStats();
        StatusMessage = "JSON 离线缓存已清空（不含聊天 SQLite）";
        _toast.Success(StatusMessage);
    }

    /// <summary>
    /// Phase 7: delete current account SQLite db (+ wal/shm), clear L1 message windows, re-migrate empty file.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanClearLocalChatData))]
    private async Task ClearLocalChatDataAsync()
    {
        var accountId = _authService.CurrentAccount?.Id
                        ?? _sessions.ActiveAccountId
                        ?? _accountDb.BoundAccountId;
        if (accountId is not { } id || id == Guid.Empty)
        {
            StatusMessage = "未登录，无法清除本地聊天库";
            _toast.Warning(StatusMessage);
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
                    throw new InvalidOperationException("账号已变更，请在当前账号下重新操作。");
                }

                await _writePump.CompleteAndDrainAsync().ConfigureAwait(true);
                _chatCache.ClearMessageWindows();
                _imageLoader.Clear();
                _accountDb.ResetBoundDatabase();
                _chatCache.BindAccount(id);
                _writePump.EnsureRunning();
            }
            finally
            {
                _authSession.Mutex.Release();
            }

            RefreshCacheStats();
            RefreshWritePumpStats();
            StatusMessage = "已清除当前账号本地聊天数据库";
            _toast.Success(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusMessage = "清除本地聊天失败：" + ex.Message;
            _toast.Error(StatusMessage);
        }
        finally
        {
            IsBusyClearChat = false;
            ClearLocalChatDataCommand.NotifyCanExecuteChanged();
        }
    }

    [ObservableProperty]
    public partial bool IsBusyClearChat { get; set; }

    private bool CanClearLocalChatData() => !IsBusyClearChat;

    [RelayCommand]
    private void RefreshCacheStats()
    {
        var bytes = OfflineCache.EstimateSizeBytes();
        CacheSizeText = bytes < 1024
            ? $"{bytes} B"
            : bytes < 1024 * 1024
                ? $"{bytes / 1024.0:0.#} KB"
                : $"{bytes / (1024.0 * 1024):0.##} MB";

        var dbPath = _accountDb.BoundDatabasePath;
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            LocalChatDbPathText = "未绑定账号库";
        }
        else if (File.Exists(dbPath))
        {
            var len = new FileInfo(dbPath).Length;
            var size = len < 1024 * 1024
                ? $"{len / 1024.0:0.#} KB"
                : $"{len / (1024.0 * 1024):0.##} MB";
            LocalChatDbPathText = $"{dbPath}  ({size})";
        }
        else
        {
            LocalChatDbPathText = dbPath + "  (文件尚未创建)";
        }
    }

    [RelayCommand]
    private void RefreshWritePumpStats()
    {
        WritePumpStatsText =
            $"队列深度 {_writePump.QueueDepth} · " +
            $"入队 {_writePump.EnqueuedTotal} · " +
            $"丢弃 {_writePump.DroppedTotal} · " +
            $"批成功 {_writePump.BatchesSucceeded} · " +
            $"批失败 {_writePump.BatchesFailed} · " +
            $"清理失败 {_writePump.CleanupFailed} · " +
            $"失败率 {_writePump.BatchFailureRate:P1} · " +
            $"待同步修复 {_writePump.PendingSyncRepairs.Count}";
    }

    [RelayCommand]
    private async Task LogoutAsync()
    {
        try
        {
            // ConfigureAwait(false): do not rely on WinUI SynchronizationContext (often missing).
            await _authService.LogoutAsync().ConfigureAwait(false);
        }
        catch
        {
            // Local sign-out still proceeds even if the network logout fails.
        }

        // Stop realtime / tray chat listener while signed out.
        try
        {
            App.Services.GetService<IChatMessageNotifier>()?.Stop();
        }
        catch
        {
            // ignore
        }

        // Navigation + toast must run on the UI thread.
        void FinishOnUi()
        {
            StatusMessage = "已退出登录";
            try
            {
                _toast.Success("已退出登录");
            }
            catch
            {
                // ignore
            }

            // Prefer direct root navigation (Settings lives inside Shell ContentFrame —
            // Page.Frame would only navigate the inner frame and leave the shell visible).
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
            // Fallback if enqueue fails
            FinishOnUi();
        }
    }

    private static string ResolveVersion()
    {
        try
        {
            var info = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                // Strip optional "+git" / metadata suffix
                var plus = info.IndexOf('+');
                return plus > 0 ? info[..plus] : info;
            }
        }
        catch
        {
            // fall through
        }

        try
        {
            var v = Package.Current.Id.Version;
            return v.Revision == 0
                ? $"{v.Major}.{v.Minor}.{v.Build}"
                : $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
        }
        catch
        {
            var av = Assembly.GetExecutingAssembly().GetName().Version;
            if (av is null)
            {
                return "2.0.3";
            }

            return av.Revision == 0
                ? $"{av.Major}.{av.Minor}.{av.Build}"
                : av.ToString();
        }
    }
}
