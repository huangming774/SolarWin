using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;
using SolarWin.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace SolarWin.Views;

public sealed partial class SettingsPage : Page
{
    private readonly IToastService _toast;
    private bool? _lastCompact;
    private bool _hooksAttached;

    public SettingsViewModel ViewModel { get; }

    public SettingsPage()
    {
        NavigationCacheMode = NavigationCacheMode.Enabled;
        ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
        _toast = App.Services.GetRequiredService<IToastService>();
        InitializeComponent();
        SettingsSelectorBar.SelectedItem = GeneralTab;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!_hooksAttached)
        {
            _hooksAttached = true;
            ViewModel.LoggedOut += OnLoggedOut;
            ViewModel.UpdateAvailableFound += OnUpdateAvailableFound;
            SizeChanged += OnPageSizeChanged;
        }

        ViewModel.OnPageEntered();
        TriggerActiveSectionLazyLoad();
        UpdateResponsiveLayout(ActualWidth, force: false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.OnPageLeft();
        if (_hooksAttached)
        {
            _hooksAttached = false;
            ViewModel.LoggedOut -= OnLoggedOut;
            ViewModel.UpdateAvailableFound -= OnUpdateAvailableFound;
            SizeChanged -= OnPageSizeChanged;
        }

        base.OnNavigatedFrom(e);
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateResponsiveLayout(e.NewSize.Width, force: false);

    /// <summary>Asks the shell to replay the intro; the overlay lives on ShellPage, not here.</summary>
    private void ShowIntro_OnClick(object sender, RoutedEventArgs e)
        => App.Services.GetRequiredService<IIntroService>().RequestShow();

    private void UpdateResponsiveLayout(double width, bool force)
    {
        if (width <= 0)
        {
            return;
        }

        var compact = width < 640;
        if (!force && _lastCompact == compact)
        {
            return;
        }

        _lastCompact = compact;
        var horizontal = compact ? 14 : 24;
        HeaderContainer.Padding = new Thickness(horizontal, compact ? 12 : 16, horizontal, 10);
        var panelPadding = new Thickness(horizontal, 6, horizontal, 36);
        GeneralContent.Padding = panelPadding;
        if (NotificationsContent is not null) NotificationsContent.Padding = panelPadding;
        if (AccountDataContent is not null) AccountDataContent.Padding = panelPadding;
        if (AdvancedContent is not null) AdvancedContent.Padding = panelPadding;

        if (compact)
        {
            WallpaperSlidersGrid.ColumnSpacing = 0;
            WallpaperCol1.Width = new GridLength(0);
            Grid.SetColumn(WallpaperBlurSlider, 0);
            Grid.SetRow(WallpaperBlurSlider, 1);
        }
        else
        {
            WallpaperSlidersGrid.ColumnSpacing = 18;
            WallpaperCol1.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(WallpaperBlurSlider, 1);
            Grid.SetRow(WallpaperBlurSlider, 0);
        }
    }

    private void TriggerActiveSectionLazyLoad()
    {
        var tag = SettingsSelectorBar.SelectedItem?.Tag as string ?? "0";
        if (tag == "1") ViewModel.EnsureNotificationsLoaded();
        else if (tag == "2") ViewModel.EnsureCacheStatsLoaded();
    }

    private void SettingsSelectorBar_OnSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = sender.SelectedItem?.Tag as string ?? "0";
        var section = tag switch
        {
            "1" => nameof(NotificationsPanel),
            "2" => nameof(AccountDataPanel),
            "3" => nameof(AdvancedPanel),
            _ => nameof(GeneralPanel),
        };

        // FindName realizes deferred x:Load="False" panels on first visit.
        if (FindName(section) is not ScrollViewer selected)
        {
            return;
        }

        if (GeneralPanel is not null) GeneralPanel.Visibility = ReferenceEquals(GeneralPanel, selected) ? Visibility.Visible : Visibility.Collapsed;
        if (NotificationsPanel is not null) NotificationsPanel.Visibility = ReferenceEquals(NotificationsPanel, selected) ? Visibility.Visible : Visibility.Collapsed;
        if (AccountDataPanel is not null) AccountDataPanel.Visibility = ReferenceEquals(AccountDataPanel, selected) ? Visibility.Visible : Visibility.Collapsed;
        if (AdvancedPanel is not null) AdvancedPanel.Visibility = ReferenceEquals(AdvancedPanel, selected) ? Visibility.Visible : Visibility.Collapsed;
        TriggerActiveSectionLazyLoad();
        UpdateResponsiveLayout(ActualWidth, force: true);
    }

    private void Back_OnClick(object sender, RoutedEventArgs e)
    {
        if (Frame?.CanGoBack == true)
        {
            Frame.GoBack();
        }
        else
        {
            Frame?.Navigate(typeof(ProfilePage));
        }
    }

    private void Security_OnClick(object sender, RoutedEventArgs e)
    {
        Frame?.Navigate(typeof(SecurityPage));
    }

    private void NotificationLevel_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.RemovedItems.Count == 0 || ViewModel.IsLoadingNotificationSettings)
        {
            return;
        }

        if (sender is ComboBox { Tag: NotificationPreferenceRowViewModel row, SelectedIndex: >= 0 } combo
            && combo.IsLoaded)
        {
            if (row.LevelIndex != combo.SelectedIndex)
            {
                row.LevelIndex = combo.SelectedIndex;
            }

            ViewModel.SaveNotificationPreferenceCommand.Execute(row);
        }
    }

    private void DeletePushSubscription_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: NotificationPushSubscriptionRowViewModel row })
        {
            ViewModel.DeletePushSubscriptionCommand.Execute(row);
        }
    }

    private void SwitchAccount_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SavedAccountProfile profile })
        {
            ViewModel.SwitchAccountCommand.Execute(profile);
        }
    }

    private async void RemoveAccount_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: SavedAccountProfile profile })
        {
            return;
        }

        var confirmed = await ConfirmAsync(
            "移除已保存账户",
            $"确定要从本机移除“{profile.DisplayLabel}”吗？之后需要重新登录才能切换到该账户。",
            "移除");
        if (confirmed)
        {
            ViewModel.RemoveAccountCommand.Execute(profile);
        }
    }

    private async void ClearLocalChat_OnClick(object sender, RoutedEventArgs e)
    {
        var confirmed = await ConfirmAsync(
            "清除本地聊天记录缓存",
            "将清除当前账号保存在本机的聊天记录缓存，不会删除云端数据；重新打开会话时会自动同步。",
            "清除");
        if (confirmed && ViewModel.ClearLocalChatDataCommand.CanExecute(null))
        {
            ViewModel.ClearLocalChatDataCommand.Execute(null);
        }
    }

    private async void Logout_OnClick(object sender, RoutedEventArgs e)
    {
        var confirmed = await ConfirmAsync(
            "退出当前账户",
            "确定要退出当前登录的账户吗？本机保存的其他账户不会被删除。",
            "退出登录");
        if (confirmed)
        {
            ViewModel.LogoutCommand.Execute(null);
        }
    }

    private void CopyMcpEndpoint_OnClick(object sender, RoutedEventArgs e)
    {
        CopyToClipboard(ViewModel.McpEndpoint, "已复制 MCP 服务地址");
    }

    private void CopyMcpToken_OnClick(object sender, RoutedEventArgs e)
    {
        CopyToClipboard(ViewModel.McpAccessToken, "已复制访问令牌");
    }

    private void CopyToClipboard(string? text, string successMessage)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            var dp = new DataPackage();
            dp.SetText(text);
            Clipboard.SetContent(dp);
            _toast.Success(successMessage);
        }
        catch
        {
            _toast.Error("复制到剪贴板失败");
        }
    }

    private async Task<bool> ConfirmAsync(string title, string content, string primaryButtonText)
    {
        if (XamlRoot is null)
        {
            return true;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = content,
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        var result = await dialog.ShowSafeAsync();
        return result == ContentDialogResult.Primary;
    }

    private async void OnUpdateAvailableFound(object? sender, GitHubUpdateCheckResult result)
    {
        if (XamlRoot is null)
        {
            return;
        }

        try
        {
            await UpdateDialogHelper.ShowUpdateAvailableDialogAsync(XamlRoot, result, allowSkip: false);
        }
        catch
        {
            // Prevent unhandled dialog exception on UI thread.
        }
    }

    private void OnLoggedOut(object? sender, EventArgs e)
    {
        if (App.Window is MainWindow mainWindow)
        {
            mainWindow.NavigateToLogin();
        }
    }
}
