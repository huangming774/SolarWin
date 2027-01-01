using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace SolarWin.Views;

public sealed partial class WalletPage : Page
{
    private bool _isWideLayout;
    private bool _isShowingEmptyDetail = true;
    private bool _syncingSelectorBar;
    private bool? _lastCompactPadding;
    private bool? _lastStackedFilter;
    private bool? _lastCompactHints;
    private double _lastListViewportHeight = -1;

    public WalletViewModel ViewModel { get; }

    public WalletPage()
    {
        ViewModel = App.Services.GetRequiredService<WalletViewModel>();
        InitializeComponent();
        ActualThemeChanged += (_, _) =>
        {
            RefreshSegmentVisualStates();
            if (_isShowingEmptyDetail)
            {
                ShowEmptyDetailPlaceholder();
            }
        };
        RefreshSegmentVisualStates();
        ShowEmptyDetailPlaceholder();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.AttachRealtime();
        RefreshSegmentVisualStates();
        if (ViewModel.LoadCommand.CanExecute(null))
        {
            ViewModel.LoadCommand.Execute(null);
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.DetachRealtime();
        base.OnNavigatedFrom(e);
    }

    private void RootHost_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        if (width <= 0)
        {
            return;
        }

        var compactPadding = width < 680;
        if (_lastCompactPadding != compactPadding)
        {
            _lastCompactPadding = compactPadding;
            HeaderContainer.Padding = compactPadding
                ? new Thickness(14, 12, 14, 8)
                : new Thickness(24, 16, 24, 10);
            WorkspaceContainer.Padding = compactPadding
                ? new Thickness(14, 2, 14, 16)
                : new Thickness(24, 2, 24, 20);
        }

        var stackFilters = width < 620;
        if (_lastStackedFilter != stackFilters)
        {
            _lastStackedFilter = stackFilters;
            Grid.SetRow(ContextFilterHost, stackFilters ? 1 : 0);
            Grid.SetColumn(ContextFilterHost, stackFilters ? 0 : 1);
            Grid.SetColumnSpan(ContextFilterHost, stackFilters ? 2 : 1);
            ContextFilterHost.HorizontalAlignment = stackFilters
                ? HorizontalAlignment.Left
                : HorizontalAlignment.Right;
        }

        var hideHints = width < 560;
        if (_lastCompactHints != hideHints)
        {
            _lastCompactHints = hideHints;
            var hintVisibility = hideHints ? Visibility.Collapsed : Visibility.Visible;
            ActionHintTransfer.Visibility = hintVisibility;
            ActionHintQr.Visibility = hintVisibility;
            ActionHintFund.Visibility = hintVisibility;
            ActionHintExchange.Visibility = hintVisibility;
        }

        UpdateWalletListViewportHeight(e.NewSize.Height);

        var shouldBeWide = width >= 980;
        if (shouldBeWide == _isWideLayout && DetailColumn.Width.Value > 0 == shouldBeWide)
        {
            return;
        }

        _isWideLayout = shouldBeWide;
        if (shouldBeWide)
        {
            PrimaryColumn.Width = new GridLength(1.24, GridUnitType.Star);
            DetailColumn.Width = new GridLength(1, GridUnitType.Star);
            PrimaryContentHost.MaxWidth = double.PositiveInfinity;
            WideDetailHost.Visibility = Visibility.Visible;
            if (WideDetailPresenter.Content is null)
            {
                ShowEmptyDetailPlaceholder();
            }
        }
        else
        {
            PrimaryColumn.Width = new GridLength(1, GridUnitType.Star);
            DetailColumn.Width = new GridLength(0);
            PrimaryContentHost.MaxWidth = 860;
            WideDetailHost.Visibility = Visibility.Collapsed;
        }
    }

    private void WalletTopCardsHost_OnSizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateWalletListViewportHeight(RootHost.ActualHeight);

    private void UpdateWalletListViewportHeight(double pageHeight)
    {
        if (pageHeight <= 0 || WalletListViewportHost is null)
        {
            return;
        }

        var headerHeight = HeaderContainer?.ActualHeight > 0 ? HeaderContainer.ActualHeight : 58;
        var topCardsHeight = WalletTopCardsHost?.ActualHeight > 0 ? WalletTopCardsHost.ActualHeight : 380;
        var remaining = pageHeight - headerHeight - topCardsHeight - 36;
        // Finite bounded height (>= 340 DIPs) ensures ListView UI virtualization always engages,
        // while PrimaryScrollViewer lets short windows scroll the hero balance card out of the way.
        var target = Math.Max(340, Math.Round(remaining));
        if (Math.Abs(target - _lastListViewportHeight) >= 6)
        {
            _lastListViewportHeight = target;
            WalletListViewportHost.Height = target;
        }
    }

    private void CurrencyFlyout_OnOpening(object sender, object e)
    {
        if (sender is not MenuFlyout flyout)
        {
            return;
        }

        flyout.Items.Clear();
        foreach (var pocket in ViewModel.Pockets)
        {
            var isCurrent = string.Equals(
                pocket.Currency,
                ViewModel.SelectedPocket?.Currency,
                StringComparison.OrdinalIgnoreCase);
            var item = new ToggleMenuFlyoutItem
            {
                Text = ViewModel.IsBalanceVisible
                    ? $"{pocket.CurrencyShort}   ({WalletFormatting.FormatAmountWithSuffix(pocket.AvailableAmount)})"
                    : pocket.CurrencyShort,
                IsChecked = isCurrent,
                Icon = new FontIcon { Glyph = pocket.CurrencyGlyph },
            };
            var captured = pocket;
            item.Click += async (_, _) => await ViewModel.SelectPocketAsync(captured);
            flyout.Items.Add(item);
        }
    }

    private async void MainTabSelectorBar_OnSelectionChanged(
        SelectorBar sender,
        SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingSelectorBar || sender.SelectedItem is not SelectorBarItem item)
        {
            return;
        }

        var tabIndex = item.Tag switch
        {
            "1" => 1,
            "2" => 2,
            _ => 0,
        };

        if (ViewModel.MainTabIndex != tabIndex)
        {
            await ViewModel.SetMainTabAsync(tabIndex);
        }

        RefreshSegmentVisualStates();
    }

    private void SyncMainTabSelectorBar()
    {
        _syncingSelectorBar = true;
        try
        {
            MainTabSelectorBar.SelectedItem = ViewModel.MainTabIndex switch
            {
                1 => TabFundsItem,
                2 => TabOrdersItem,
                _ => TabTransactionsItem,
            };
        }
        finally
        {
            _syncingSelectorBar = false;
        }
    }

    private async void TransactionFilter_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || !int.TryParse(btn.Tag?.ToString(), out var filterIndex))
        {
            return;
        }

        await ViewModel.SetTransactionFilterAsync(filterIndex);
        RefreshSegmentVisualStates();
    }

    private async void OrdersMode_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || !int.TryParse(btn.Tag?.ToString(), out var modeIndex))
        {
            return;
        }

        await ViewModel.SetOrdersModeAsync(modeIndex);
        RefreshSegmentVisualStates();
    }

    private async void InvoiceFilter_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn)
        {
            return;
        }

        var raw = btn.Tag?.ToString();
        await ViewModel.SetInvoiceStatusFilterAsync(string.IsNullOrWhiteSpace(raw) ? null : raw);
        RefreshSegmentVisualStates();
    }

    private void RefreshSegmentVisualStates()
    {
        SyncMainTabSelectorBar();

        ApplySegmentButtonState(FilterAllButton, ViewModel.TransactionFilterIndex == 0);
        ApplySegmentButtonState(FilterIncomeButton, ViewModel.TransactionFilterIndex == 1);
        ApplySegmentButtonState(FilterOutgoingButton, ViewModel.TransactionFilterIndex == 2);

        ApplySegmentButtonState(OrdersModeOrdersButton, ViewModel.OrdersModeIndex == 0);
        ApplySegmentButtonState(OrdersModeInvoicesButton, ViewModel.OrdersModeIndex == 1);

        var inv = ViewModel.InvoiceStatusFilter;
        ApplyChipButtonState(InvoiceFilterAllButton, string.IsNullOrEmpty(inv));
        ApplyChipButtonState(InvoiceFilterOpenButton, string.Equals(inv, "open", StringComparison.OrdinalIgnoreCase));
        ApplyChipButtonState(InvoiceFilterPaidButton, string.Equals(inv, "paid", StringComparison.OrdinalIgnoreCase));
        ApplyChipButtonState(InvoiceFilterVoidButton, string.Equals(inv, "void", StringComparison.OrdinalIgnoreCase));
        ApplyChipButtonState(InvoiceFilterRefundedButton, string.Equals(inv, "refunded", StringComparison.OrdinalIgnoreCase));
    }

    private void ApplySegmentButtonState(Button button, bool isActive)
    {
        var activeBg = ResolveThemeBrush("WalletSegmentActiveBrush");
        var activeFg = ResolveThemeBrush("WalletSegmentActiveForegroundBrush");
        var inactiveFg = ResolveThemeBrush("WalletSegmentInactiveForegroundBrush");

        button.Background = isActive ? activeBg : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        button.Foreground = isActive ? activeFg : inactiveFg;
        button.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void ApplyChipButtonState(Button button, bool isActive)
    {
        var activeBg = ResolveThemeBrush("WalletSoftAccentBrush");
        var inactiveBg = ResolveAppBrush("CardBackgroundFillColorDefaultBrush", ResolveThemeBrush("WalletTonalSurfaceBrush"));
        var stroke = isActive
            ? ResolveThemeBrush("WalletHeroStrokeBrush")
            : ResolveAppBrush("CardStrokeColorDefaultBrush", new SolidColorBrush(Microsoft.UI.Colors.Transparent));
        var activeFg = ResolveThemeBrush("WalletSegmentActiveForegroundBrush");
        var inactiveFg = ResolveThemeBrush("WalletSegmentInactiveForegroundBrush");

        button.Background = isActive ? activeBg : inactiveBg;
        button.BorderBrush = stroke;
        button.Foreground = isActive ? activeFg : inactiveFg;
        button.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private Brush ResolveAppBrush(string key, Brush? fallback = null)
    {
        if (Application.Current?.Resources is { } appRes)
        {
            var themeKey = ActualTheme == ElementTheme.Dark ? "Dark" : "Light";
            if (appRes.ThemeDictionaries.TryGetValue(themeKey, out var tdObj)
                && tdObj is ResourceDictionary td
                && td.TryGetValue(key, out var themed)
                && themed is Brush themedBrush)
            {
                return themedBrush;
            }

            if (appRes.TryGetValue(key, out var val) && val is Brush brush)
            {
                return brush;
            }
        }

        return fallback ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private Brush ResolveThemeBrush(string key)
    {
        var themeKey = ActualTheme == ElementTheme.Dark ? "Dark" : "Light";
        if (Resources.ThemeDictionaries.TryGetValue(themeKey, out var dictObj)
            && dictObj is ResourceDictionary themeDict
            && themeDict.TryGetValue(key, out var val)
            && val is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void CopyWalletId_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedWallet is { } wallet)
        {
            CopyTextToClipboard(wallet.Id.ToString("D"), "钱包内部 ID 已复制到剪贴板。");
        }
    }

    private void CopyPublicId_OnClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(ViewModel.SelectedWallet?.PublicId))
        {
            CopyTextToClipboard(ViewModel.SelectedWallet!.PublicId!, "钱包 ID 已复制到剪贴板。");
        }
    }

    private void CopyTextToClipboard(string text, string feedback)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(text);
            Clipboard.SetContent(pkg);
            ViewModel.ActionMessage = feedback;
        }
        catch (Exception)
        {
            ViewModel.ErrorMessage = "剪贴板暂不可用，请稍后重试。";
        }
    }

    // —— Wallet Switcher Sheet / Dialog ——

    private async void WalletSwitcherPill_OnClick(object sender, RoutedEventArgs e)
    {
        var entries = ViewModel.BuildWalletSwitcherEntries();
        ContentDialog? dialog = null;

        var listStack = new StackPanel { Spacing = 8 };
        foreach (var entry in entries)
        {
            var card = new Border
            {
                Padding = new Thickness(14, 12, 14, 12),
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                BorderBrush = entry.IsSelected
                    ? ResolveThemeBrush("WalletHeroStrokeBrush")
                    : ResolveAppBrush("CardStrokeColorDefaultBrush"),
                Background = entry.IsSelected
                    ? ResolveThemeBrush("WalletHeroBackgroundBrush")
                    : ResolveAppBrush("LayerFillColorDefaultBrush", ResolveThemeBrush("WalletTonalSurfaceBrush")),
            };

            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconCircle = new Border
            {
                Width = 38,
                Height = 38,
                CornerRadius = new CornerRadius(10),
                Background = entry.IsSelected
                    ? ResolveThemeBrush("WalletHeroPillBackgroundBrush")
                    : ResolveThemeBrush("WalletSoftAccentBrush"),
                Child = new FontIcon
                {
                    Glyph = entry.IconGlyph,
                    FontSize = 15,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            row.Children.Add(iconCircle);

            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            titleRow.Children.Add(new TextBlock
            {
                Text = entry.Title,
                FontWeight = FontWeights.SemiBold,
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (entry.HasBadge)
            {
                titleRow.Children.Add(new Border
                {
                    Padding = new Thickness(8, 2, 8, 2),
                    CornerRadius = new CornerRadius(6),
                    Background = ResolveThemeBrush("WalletHeroPillBackgroundBrush"),
                    Child = new TextBlock
                    {
                        Text = entry.BadgeText,
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                    },
                });
            }

            var midStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            midStack.Children.Add(titleRow);
            midStack.Children.Add(new TextBlock
            {
                Text = entry.BalanceSummary,
                FontSize = 12,
                Opacity = 0.68,
            });

            var selectBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Content = midStack,
            };
            var capturedWallet = entry.Wallet;
            selectBtn.Click += async (_, _) =>
            {
                dialog?.Hide();
                await ViewModel.SelectWalletAsync(capturedWallet);
            };
            Grid.SetColumn(selectBtn, 1);
            row.Children.Add(selectBtn);

            var menu = new MenuFlyout();
            if (!capturedWallet.IsPrimary && capturedWallet.RealmId is null)
            {
                var setDefItem = new MenuFlyoutItem
                {
                    Text = "设为默认",
                    Icon = new FontIcon { Glyph = "\uE734" },
                };
                setDefItem.Click += async (_, _) =>
                {
                    dialog?.Hide();
                    await ViewModel.SetDefaultWalletByIdAsync(capturedWallet.Id);
                };
                menu.Items.Add(setDefItem);
            }

            var hasPub = !string.IsNullOrWhiteSpace(capturedWallet.PublicId);
            var togglePubItem = new MenuFlyoutItem
            {
                Text = hasPub ? "禁用钱包 ID" : "启用钱包 ID",
                Icon = new FontIcon { Glyph = "\uE943" },
            };
            togglePubItem.Click += async (_, _) =>
            {
                dialog?.Hide();
                await ViewModel.SetPublicIdForWalletAsync(capturedWallet.Id, !hasPub);
            };
            menu.Items.Add(togglePubItem);

            var moreBtn = new Button
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 6, 8, 6),
                Content = new FontIcon { Glyph = "\uE712", FontSize = 14 },
                Flyout = menu,
            };
            Grid.SetColumn(moreBtn, 2);
            row.Children.Add(moreBtn);

            card.Child = row;
            listStack.Children.Add(card);
        }

        var openCreateWallet = false;
        var createNewBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 9, 14, 9),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 8,
                Children =
                {
                    new FontIcon { Glyph = "\uE710", FontSize = 13 },
                    new TextBlock { Text = "创建新钱包", FontWeight = FontWeights.SemiBold },
                },
            },
        };
        createNewBtn.Click += (_, _) =>
        {
            openCreateWallet = true;
            dialog?.Hide();
        };

        var rootPanel = new StackPanel { Spacing = 14, MinWidth = 380 };
        rootPanel.Children.Add(new ScrollViewer
        {
            MaxHeight = 380,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = listStack,
        });
        rootPanel.Children.Add(createNewBtn);

        dialog = new ContentDialog
        {
            Title = "钱包",
            Content = rootPanel,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        await dialog.ShowSafeAsync();
        if (openCreateWallet)
        {
            await ShowCreateWalletDialogAsync();
        }
    }

    // —— Create Wallet (Personal or Realm) ——

    private async void CreateWallet_OnClick(object sender, RoutedEventArgs e)
        => await ShowCreateWalletDialogAsync();

    private async Task ShowCreateWalletDialogAsync()
    {
        var realms = await ViewModel.GetJoinedRealmsAsync();

        var nameBox = new TextBox
        {
            Header = "钱包名称",
            PlaceholderText = "输入钱包名称（例如：日常钱包）",
            MaxLength = 64,
        };

        var ownerOptions = new List<(string Label, Guid? RealmId)>
        {
            ("个人钱包", null),
        };
        foreach (var realm in realms)
        {
            var label = string.IsNullOrWhiteSpace(realm.Name) ? $"领域 ({realm.Slug})" : $"领域 · {realm.Name}";
            ownerOptions.Add((label, realm.Id));
        }

        var ownerCombo = new ComboBox
        {
            Header = "钱包所有者",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = ownerOptions.Select(static o => o.Label).ToList(),
            SelectedIndex = 0,
        };
        var ownerHint = new TextBlock
        {
            Text = "此钱包将是您的个人钱包。",
            FontSize = 12,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
        };
        ownerCombo.SelectionChanged += (_, _) =>
        {
            ownerHint.Text = ownerCombo.SelectedIndex > 0
                ? "此钱包将由领域拥有，可由领域管理员管理。"
                : "此钱包将是您的个人钱包。";
        };

        var errorText = CreateDialogErrorText();
        var panel = new StackPanel { Spacing = 12, MinWidth = 360 };
        panel.Children.Add(nameBox);
        panel.Children.Add(ownerCombo);
        panel.Children.Add(ownerHint);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "创建新钱包",
            Content = panel,
            PrimaryButtonText = "创建",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text))
            {
                errorText.Text = "请输入钱包名称。";
                args.Cancel = true;
            }
        };

        if (await dialog.ShowSafeAsync() == ContentDialogResult.Primary)
        {
            var idx = Math.Clamp(ownerCombo.SelectedIndex, 0, ownerOptions.Count - 1);
            await ViewModel.CreateWalletAsync(nameBox.Text, ownerOptions[idx].RealmId);
        }
    }

    // —— Transfer Dialog (with Account Picker, Public ID, QR/Request Link Import & Dynamic PIN) ——

    private async void Transfer_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedWallet is null)
        {
            return;
        }

        var pinStatusTask = ViewModel.GetPinStatusAsync();
        var initialFriendsTask = ViewModel.SearchAccountsForPickerAsync(null);

        SnAccount? selectedAccount = null;
        Guid? lockedTransferRequestId = null;

        var qrImportBox = new TextBox
        {
            PlaceholderText = "粘贴 solian:// 收款码或转账请求链接自动填充（可选）",
            FontSize = 12,
        };
        var qrImportBtn = new Button { Content = "解析", CornerRadius = new CornerRadius(8) };
        var qrImportGrid = new Grid { ColumnSpacing = 8 };
        qrImportGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        qrImportGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        qrImportGrid.Children.Add(qrImportBox);
        Grid.SetColumn(qrImportBtn, 1);
        qrImportGrid.Children.Add(qrImportBtn);

        var amountBox = new NumberBox
        {
            Header = "转账金额",
            Minimum = 0,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
            PlaceholderText = "0.00",
        };
        var currencyBox = new ComboBox
        {
            Header = "币种",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberPath = nameof(SnWalletPocket.DisplayName),
            ItemsSource = ViewModel.Pockets,
            SelectedItem = ViewModel.SelectedPocket ?? ViewModel.Pockets.FirstOrDefault(),
        };

        var payeeTypeBox = new ComboBox
        {
            Header = "交易方类型",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "Solar Network 账号", "钱包 ID (Public ID)" },
            SelectedIndex = 0,
        };

        // Account search & picker UI
        var selectedPayeeBanner = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = ResolveThemeBrush("WalletHeroForegroundBrush"),
            Visibility = Visibility.Collapsed,
        };
        var accountSearchBox = new TextBox
        {
            Header = "收款账号",
            PlaceholderText = "输入昵称或 @账号名 搜索，或直接填写账号名",
            MaxLength = 128,
        };
        var accountCandidatesList = new ListView
        {
            MaxHeight = 140,
            SelectionMode = ListViewSelectionMode.Single,
            Visibility = Visibility.Collapsed,
        };
        var accountModePanel = new StackPanel { Spacing = 8 };
        accountModePanel.Children.Add(accountSearchBox);
        accountModePanel.Children.Add(selectedPayeeBanner);
        accountModePanel.Children.Add(accountCandidatesList);

        var publicIdBox = new TextBox
        {
            Header = "钱包 ID",
            PlaceholderText = "例如：DNW-XXXX-XXXX-XXXX",
            MaxLength = 64,
            Visibility = Visibility.Collapsed,
        };

        void PopulateAccountCandidates(IReadOnlyList<SnAccount> accounts)
        {
            accountCandidatesList.Items.Clear();
            foreach (var acc in accounts.Take(8))
            {
                var label = string.IsNullOrWhiteSpace(acc.Nick)
                    ? $"@{acc.Name}"
                    : $"{acc.Nick} (@{acc.Name})";
                accountCandidatesList.Items.Add(new ListViewItem
                {
                    Content = label,
                    Tag = acc,
                });
            }

            accountCandidatesList.Visibility = accountCandidatesList.Items.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        var searchVersion = 0;
        accountSearchBox.TextChanged += async (_, _) =>
        {
            selectedAccount = null;
            selectedPayeeBanner.Visibility = Visibility.Collapsed;
            var v = ++searchVersion;
            var query = accountSearchBox.Text.Trim();
            await Task.Delay(220);
            if (v != searchVersion)
            {
                return;
            }

            var results = await ViewModel.SearchAccountsForPickerAsync(query);
            if (v == searchVersion)
            {
                PopulateAccountCandidates(results);
            }
        };

        accountCandidatesList.SelectionChanged += (_, _) =>
        {
            if (accountCandidatesList.SelectedItem is ListViewItem { Tag: SnAccount acc })
            {
                selectedAccount = acc;
                selectedPayeeBanner.Text = $"已选定收款人：{acc.Nick ?? acc.Name} (@{acc.Name})";
                selectedPayeeBanner.Visibility = Visibility.Visible;
            }
        };

        payeeTypeBox.SelectionChanged += (_, _) =>
        {
            var isPublicId = payeeTypeBox.SelectedIndex == 1;
            accountModePanel.Visibility = isPublicId ? Visibility.Collapsed : Visibility.Visible;
            publicIdBox.Visibility = isPublicId ? Visibility.Visible : Visibility.Collapsed;
        };

        var remarkBox = new TextBox
        {
            Header = "转账备注（可选）",
            PlaceholderText = "为转账添加备注",
            MaxLength = 200,
        };
        var freezeBox = new CheckBox
        {
            Content = "冻结转账（资金将冻结 24 小时后到账）",
        };
        var confirmationBox = new CheckBox
        {
            Content = "需要对方确认（对方确认后才能收到资金）",
        };

        var pinStatus = await pinStatusTask;
        var pinBox = new PasswordBox
        {
            Header = pinStatus.ValidationRequired ? "PIN 码（6 位数字）" : "PIN 码（当前账号免验证，可留空）",
            PlaceholderText = pinStatus.ValidationRequired ? "请输入您的 6 位 PIN 码以确认转账" : "无需 PIN 码确认",
            MaxLength = 6,
            Visibility = pinStatus.ValidationRequired ? Visibility.Visible : Visibility.Collapsed,
        };

        var errorText = CreateDialogErrorText();

        void UnlockTransferControls()
        {
            lockedTransferRequestId = null;
            amountBox.IsEnabled = true;
            currencyBox.IsEnabled = true;
            payeeTypeBox.IsEnabled = true;
            publicIdBox.IsReadOnly = false;
        }

        qrImportBtn.Click += async (_, _) =>
        {
            errorText.Text = string.Empty;
            var raw = qrImportBox.Text.Trim();
            if (WalletFormatting.TryParseTransferQrPayload(raw, out var qr) && qr is not null)
            {
                UnlockTransferControls();
                payeeTypeBox.SelectedIndex = 1;
                publicIdBox.Text = qr.PublicId;
                if (qr.Amount is { } amt)
                {
                    amountBox.Value = (double)amt;
                }

                if (!string.IsNullOrWhiteSpace(qr.Currency))
                {
                    var matched = ViewModel.Pockets.FirstOrDefault(
                        p => string.Equals(p.Currency, qr.Currency, StringComparison.OrdinalIgnoreCase));
                    if (matched is not null)
                    {
                        currencyBox.SelectedItem = matched;
                    }
                }

                if (!string.IsNullOrWhiteSpace(qr.Remark))
                {
                    remarkBox.Text = qr.Remark;
                }

                return;
            }

            if (WalletFormatting.TryParseTransferRequestId(raw, out var reqId))
            {
                var appliedLocks = false;
                try
                {
                    UnlockTransferControls();
                    var reqData = await ViewModel.GetTransferRequestAsync(reqId);
                    lockedTransferRequestId = reqData.Id;
                    amountBox.Value = (double)reqData.Amount;
                    amountBox.IsEnabled = false;
                    var matched = ViewModel.Pockets.FirstOrDefault(
                        p => string.Equals(p.Currency, reqData.Currency, StringComparison.OrdinalIgnoreCase));
                    if (matched is not null)
                    {
                        currencyBox.SelectedItem = matched;
                        currencyBox.IsEnabled = false;
                    }

                    if (!string.IsNullOrWhiteSpace(reqData.PayeePublicId))
                    {
                        payeeTypeBox.SelectedIndex = 1;
                        payeeTypeBox.IsEnabled = false;
                        publicIdBox.Text = reqData.PayeePublicId;
                        publicIdBox.IsReadOnly = true;
                    }

                    remarkBox.Text = reqData.Remark ?? string.Empty;
                    freezeBox.IsChecked = reqData.Freeze;
                    confirmationBox.IsChecked = reqData.RequireConfirmation;
                    appliedLocks = true;
                }
                catch (Exception ex)
                {
                    errorText.Text = $"无法读取转账请求：{ex.Message}";
                }
                finally
                {
                    if (!appliedLocks)
                    {
                        UnlockTransferControls();
                    }
                }

                return;
            }

            errorText.Text = "未识别的收款码或转账请求链接。";
        };

        PopulateAccountCandidates(await initialFriendsTask);

        var panel = new StackPanel { Spacing = 11, MinWidth = 390 };
        panel.Children.Add(qrImportGrid);
        panel.Children.Add(amountBox);
        panel.Children.Add(currencyBox);
        panel.Children.Add(payeeTypeBox);
        panel.Children.Add(accountModePanel);
        panel.Children.Add(publicIdBox);
        panel.Children.Add(remarkBox);
        panel.Children.Add(freezeBox);
        panel.Children.Add(confirmationBox);
        panel.Children.Add(pinBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = $"从“{ViewModel.TitleText}”创建转账",
            Content = new ScrollViewer
            {
                MaxHeight = 560,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
            },
            PrimaryButtonText = "确认转账",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        dialog.PrimaryButtonClick += (_, args) =>
        {
            var usePub = payeeTypeBox.SelectedIndex == 1;
            var recipientText = usePub
                ? publicIdBox.Text
                : selectedAccount?.Name ?? accountSearchBox.Text;
            errorText.Text = ValidateTransferInput(
                amountBox,
                currencyBox,
                recipientText,
                selectedAccount,
                usePub,
                pinStatus.ValidationRequired,
                pinBox,
                out decimal _,
                out SnWalletPocket? _);
            args.Cancel = !string.IsNullOrEmpty(errorText.Text);
        };

        if (await dialog.ShowSafeAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var usePublicId = payeeTypeBox.SelectedIndex == 1;
        var recipient = usePublicId
            ? publicIdBox.Text
            : selectedAccount?.Name ?? accountSearchBox.Text;
        _ = ValidateTransferInput(
            amountBox,
            currencyBox,
            recipient,
            selectedAccount,
            usePublicId,
            pinStatus.ValidationRequired,
            pinBox,
            out var amount,
            out var pocket);

        await ViewModel.TransferAsync(
            amount,
            pocket!.Currency!,
            recipient,
            usePublicId,
            pinStatus.ValidationRequired ? pinBox.Password : null,
            remarkBox.Text,
            freezeBox.IsChecked == true,
            confirmationBox.IsChecked == true,
            resolvedPayeeAccountId: usePublicId ? null : selectedAccount?.Id,
            transferRequestId: lockedTransferRequestId);
    }

    // —— Create Cheque / Fund Dialog (Normal & Fundraising Modes) ——

    private async void CreateFund_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedWallet is null)
        {
            return;
        }

        var pinStatusTask = ViewModel.GetPinStatusAsync();
        var friendsTask = ViewModel.SearchAccountsForPickerAsync(null);

        var selectedRecipients = new List<SnAccount>();

        var currencyBox = new ComboBox
        {
            Header = "支票币种",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberPath = nameof(SnWalletPocket.DisplayName),
            ItemsSource = ViewModel.Pockets,
            SelectedItem = ViewModel.SelectedPocket ?? ViewModel.Pockets.FirstOrDefault(),
        };

        var amountBox = new NumberBox
        {
            Header = "支票总金额",
            Minimum = 0,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
            PlaceholderText = "0.00",
        };
        var splitsBox = new NumberBox
        {
            Header = "份数",
            Value = 1,
            Minimum = 1,
            Maximum = 1000,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
        };
        var splitTypeBox = new ComboBox
        {
            Header = "拆分类型",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "平均分配", "随机分配" },
            SelectedIndex = 0,
        };

        var raisingSwitch = new ToggleSwitch
        {
            Header = "募捐模式",
            OffContent = "分发支票（由我出资发放）",
            OnContent = "收集捐款（向他人筹款）",
        };

        var targetAmountBox = new NumberBox
        {
            Header = "筹款目标金额（0 表示无上限）",
            Value = 0,
            Minimum = 0,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
            PlaceholderText = "0.00",
        };
        var contributionTypeBox = new ComboBox
        {
            Header = "捐款金额模式",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "自由金额", "固定金额" },
            SelectedIndex = 0,
        };
        var fixedContributionBox = new NumberBox
        {
            Header = "每人固定捐款金额",
            Minimum = 0,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
            PlaceholderText = "0.00",
            Visibility = Visibility.Collapsed,
        };
        contributionTypeBox.SelectionChanged += (_, _) =>
        {
            fixedContributionBox.Visibility = contributionTypeBox.SelectedIndex == 1
                ? Visibility.Visible
                : Visibility.Collapsed;
        };

        var deadlineCheck = new CheckBox { Content = "设置筹款截止时间" };
        var deadlineDatePicker = new DatePicker
        {
            Date = DateTimeOffset.Now.AddDays(7),
            Visibility = Visibility.Collapsed,
        };
        var deadlineTimePicker = new TimePicker
        {
            Time = DateTimeOffset.Now.TimeOfDay,
            Visibility = Visibility.Collapsed,
        };
        deadlineCheck.Checked += (_, _) =>
        {
            deadlineDatePicker.Visibility = Visibility.Visible;
            deadlineTimePicker.Visibility = Visibility.Visible;
        };
        deadlineCheck.Unchecked += (_, _) =>
        {
            deadlineDatePicker.Visibility = Visibility.Collapsed;
            deadlineTimePicker.Visibility = Visibility.Collapsed;
        };

        var raisingOptionsPanel = new StackPanel
        {
            Spacing = 10,
            Visibility = Visibility.Collapsed,
        };
        raisingOptionsPanel.Children.Add(targetAmountBox);
        raisingOptionsPanel.Children.Add(contributionTypeBox);
        raisingOptionsPanel.Children.Add(fixedContributionBox);
        raisingOptionsPanel.Children.Add(deadlineCheck);
        raisingOptionsPanel.Children.Add(deadlineDatePicker);
        raisingOptionsPanel.Children.Add(deadlineTimePicker);

        var openToAllCheck = new CheckBox
        {
            IsChecked = true,
            Content = "开放给所有人（关闭后仅限下方选定的指定账号参与）",
        };

        raisingSwitch.Toggled += (_, _) =>
        {
            var raising = raisingSwitch.IsOn;
            raisingOptionsPanel.Visibility = raising ? Visibility.Visible : Visibility.Collapsed;
            amountBox.Visibility = raising ? Visibility.Collapsed : Visibility.Visible;
            splitTypeBox.Visibility = raising ? Visibility.Collapsed : Visibility.Visible;
            splitsBox.Header = raising ? "参与人数上限" : "份数";
        };

        // Recipients / Contributors picker
        var selectedRecipientsPanel = new StackPanel { Spacing = 6 };
        void RebuildSelectedRecipientsUi()
        {
            selectedRecipientsPanel.Children.Clear();
            foreach (var rec in selectedRecipients)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock
                {
                    Text = $"{rec.Nick ?? rec.Name} (@{rec.Name})",
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12.5,
                });
                var removeBtn = new Button
                {
                    Content = "移除",
                    FontSize = 11.5,
                    Padding = new Thickness(8, 3, 8, 3),
                };
                var captured = rec;
                removeBtn.Click += (_, _) =>
                {
                    selectedRecipients.RemoveAll(a => a.Id == captured.Id);
                    RebuildSelectedRecipientsUi();
                };
                Grid.SetColumn(removeBtn, 1);
                row.Children.Add(removeBtn);
                selectedRecipientsPanel.Children.Add(row);
            }
        }

        var recipientSearchBox = new TextBox
        {
            Header = "指定收款人 / 参与人（可选）",
            PlaceholderText = "搜索昵称或 @账号名 点击添加",
        };
        var recipientSearchResults = new ListView
        {
            MaxHeight = 120,
            IsItemClickEnabled = true,
            SelectionMode = ListViewSelectionMode.None,
            Visibility = Visibility.Collapsed,
        };
        void PopulateRecipientCandidates(IReadOnlyList<SnAccount> candidates)
        {
            recipientSearchResults.Items.Clear();
            foreach (var acc in candidates.Where(c => selectedRecipients.All(s => s.Id != c.Id)).Take(6))
            {
                recipientSearchResults.Items.Add(new ListViewItem
                {
                    Content = $"+ {acc.Nick ?? acc.Name} (@{acc.Name})",
                    Tag = acc,
                });
            }

            recipientSearchResults.Visibility = recipientSearchResults.Items.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        var recSearchVer = 0;
        recipientSearchBox.TextChanged += async (_, _) =>
        {
            var v = ++recSearchVer;
            var q = recipientSearchBox.Text.Trim();
            await Task.Delay(220);
            if (v != recSearchVer)
            {
                return;
            }

            var res = await ViewModel.SearchAccountsForPickerAsync(q);
            if (v == recSearchVer)
            {
                PopulateRecipientCandidates(res);
            }
        };
        recipientSearchResults.ItemClick += (_, clickArgs) =>
        {
            if (clickArgs.ClickedItem is SnAccount acc && selectedRecipients.All(s => s.Id != acc.Id))
            {
                selectedRecipients.Add(acc);
                if (double.IsNaN(splitsBox.Value) || splitsBox.Value < selectedRecipients.Count)
                {
                    splitsBox.Value = selectedRecipients.Count;
                }

                RebuildSelectedRecipientsUi();
                recipientSearchBox.Text = string.Empty;
            }
            else if (clickArgs.ClickedItem is ListViewItem { Tag: SnAccount tagged }
                     && selectedRecipients.All(s => s.Id != tagged.Id))
            {
                selectedRecipients.Add(tagged);
                if (double.IsNaN(splitsBox.Value) || splitsBox.Value < selectedRecipients.Count)
                {
                    splitsBox.Value = selectedRecipients.Count;
                }

                RebuildSelectedRecipientsUi();
                recipientSearchBox.Text = string.Empty;
            }
        };

        var messageBox = new TextBox
        {
            Header = "个人消息（可选）",
            PlaceholderText = "为收款人添加寄语或说明",
            AcceptsReturn = true,
            MinHeight = 64,
            MaxLength = 240,
        };

        var pinStatus = await pinStatusTask;
        var pinBox = new PasswordBox
        {
            Header = "PIN 码（6 位数字）",
            PlaceholderText = "输入您的 6 位 PIN 码以确认付款",
            MaxLength = 6,
            Visibility = pinStatus.ValidationRequired ? Visibility.Visible : Visibility.Collapsed,
        };

        PopulateRecipientCandidates(await friendsTask);

        var errorText = CreateDialogErrorText();
        var panel = new StackPanel { Spacing = 11, MinWidth = 400 };
        panel.Children.Add(currencyBox);
        panel.Children.Add(raisingSwitch);
        panel.Children.Add(amountBox);
        panel.Children.Add(splitsBox);
        panel.Children.Add(splitTypeBox);
        panel.Children.Add(raisingOptionsPanel);
        panel.Children.Add(openToAllCheck);
        panel.Children.Add(selectedRecipientsPanel);
        panel.Children.Add(recipientSearchBox);
        panel.Children.Add(recipientSearchResults);
        panel.Children.Add(messageBox);
        panel.Children.Add(pinBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "创建支票",
            Content = new ScrollViewer
            {
                MaxHeight = 560,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
            },
            PrimaryButtonText = "创建支票",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        dialog.PrimaryButtonClick += (_, args) =>
        {
            errorText.Text = string.Empty;
            var pocket = currencyBox.SelectedItem as SnWalletPocket;
            if (pocket is null || string.IsNullOrWhiteSpace(pocket.Currency))
            {
                errorText.Text = "请选择支票币种。";
                args.Cancel = true;
                return;
            }

            if (double.IsNaN(splitsBox.Value) || splitsBox.Value < 1)
            {
                errorText.Text = "请输入大于等于 1 的份数。";
                args.Cancel = true;
                return;
            }

            var isRaising = raisingSwitch.IsOn;
            if (!isRaising)
            {
                if (double.IsNaN(amountBox.Value) || amountBox.Value <= 0)
                {
                    errorText.Text = "请输入大于 0 的支票金额。";
                    args.Cancel = true;
                    return;
                }

                var decAmount = decimal.Round(Convert.ToDecimal(amountBox.Value), 2);
                if (decAmount > pocket.AvailableAmount)
                {
                    errorText.Text = $"可用余额不足，当前可用 {pocket.AvailableAmount:0.##} {pocket.CurrencyShort}。";
                    args.Cancel = true;
                    return;
                }
            }
            else if (contributionTypeBox.SelectedIndex == 1
                     && (double.IsNaN(fixedContributionBox.Value) || fixedContributionBox.Value <= 0))
            {
                errorText.Text = "固定金额模式下，请输入大于 0 的单次捐款金额。";
                args.Cancel = true;
                return;
            }

            if (openToAllCheck.IsChecked != true && selectedRecipients.Count == 0)
            {
                errorText.Text = "关闭“开放给所有人”时，请至少选择一位指定对象。";
                args.Cancel = true;
                return;
            }

            if (pinStatus.ValidationRequired
                && !isRaising
                && (pinBox.Password.Length != 6 || pinBox.Password.Any(static c => !char.IsDigit(c))))
            {
                errorText.Text = "请输入 6 位数字 PIN 码。";
                args.Cancel = true;
            }
        };

        if (await dialog.ShowSafeAsync() != ContentDialogResult.Primary
            || currencyBox.SelectedItem is not SnWalletPocket selectedPocket
            || string.IsNullOrWhiteSpace(selectedPocket.Currency))
        {
            return;
        }

        var raisingMode = raisingSwitch.IsOn;
        DateTimeOffset? deadlineAt = null;
        if (raisingMode && deadlineCheck.IsChecked == true)
        {
            var d = deadlineDatePicker.Date;
            var t = deadlineTimePicker.Time;
            deadlineAt = new DateTimeOffset(d.Year, d.Month, d.Day, t.Hours, t.Minutes, 0, d.Offset);
        }

        var req = new CreateWalletFundRequest
        {
            Currency = selectedPocket.Currency,
            TotalAmount = raisingMode ? 0m : decimal.Round(Convert.ToDecimal(amountBox.Value), 2),
            AmountOfSplits = Math.Max(1, (int)Math.Round(splitsBox.Value)),
            SplitType = splitTypeBox.SelectedIndex == 1 ? 1 : 0,
            RecipientAccountIds = selectedRecipients.Select(static a => a.Id).ToList(),
            Message = string.IsNullOrWhiteSpace(messageBox.Text) ? null : messageBox.Text.Trim(),
            PinCode = pinStatus.ValidationRequired && !string.IsNullOrWhiteSpace(pinBox.Password)
                ? pinBox.Password
                : null,
            PayerWalletId = ViewModel.SelectedWallet.Id,
            IsRaising = raisingMode,
            TargetAmount = raisingMode && !double.IsNaN(targetAmountBox.Value) && targetAmountBox.Value > 0
                ? decimal.Round(Convert.ToDecimal(targetAmountBox.Value), 2)
                : 0m,
            ContributionType = raisingMode && contributionTypeBox.SelectedIndex == 1 ? 1 : 0,
            ContributionAmount = raisingMode && contributionTypeBox.SelectedIndex == 1 && !double.IsNaN(fixedContributionBox.Value)
                ? decimal.Round(Convert.ToDecimal(fixedContributionBox.Value), 2)
                : 0m,
            IsOpen = openToAllCheck.IsChecked == true,
            DeadlineAt = deadlineAt,
        };

        var created = await ViewModel.CreateFundAsync(req, async order =>
        {
            if (!pinStatus.ValidationRequired)
            {
                return null;
            }

            return await PromptPinForOrderAsync(order) ?? "__CANCEL__";
        });

        if (created)
        {
            await ViewModel.SetMainTabAsync(1);
            RefreshSegmentVisualStates();
        }
    }

    // —— Currency Exchange Dialog (matching original ExchangeCurrencySheet) ——

    private async void Exchange_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedWallet is null)
        {
            return;
        }

        List<SnWalletExchangeOption> options;
        try
        {
            options = await ViewModel.GetExchangeOptionsAsync();
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = $"无法获取兑换比例：{ex.Message}";
            return;
        }

        if (options.Count == 0)
        {
            var emptyDialog = new ContentDialog
            {
                Title = "兑换",
                Content = new TextBlock
                {
                    Text = "当前没有可用的兑换选项。",
                    TextWrapping = TextWrapping.Wrap,
                },
                CloseButtonText = "关闭",
                XamlRoot = XamlRoot,
            };
            await emptyDialog.ShowSafeAsync();
            return;
        }

        var rateCombo = new ComboBox
        {
            Header = "兑换比例",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberPath = nameof(SnWalletExchangeOption.RateDisplayText),
            ItemsSource = options,
            SelectedIndex = 0,
        };

        var preferredOpt = options.FirstOrDefault(
            o => string.Equals(o.SourceCurrency, ViewModel.SelectedPocket?.Currency, StringComparison.OrdinalIgnoreCase));
        if (preferredOpt is not null)
        {
            rateCombo.SelectedItem = preferredOpt;
        }

        var amountBox = new TextBox
        {
            Header = "兑换数量",
            PlaceholderText = "0.000",
        };
        var availableHint = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.65,
        };

        var previewTargetValue = new TextBlock
        {
            Text = "—",
            FontSize = 28,
            FontWeight = FontWeights.Bold,
            Foreground = ResolveThemeBrush("WalletHeroForegroundBrush"),
        };
        var previewFormulaText = new TextBlock
        {
            FontSize = 12,
            Foreground = ResolveThemeBrush("WalletHeroMutedForegroundBrush"),
        };

        var previewCard = new Border
        {
            Padding = new Thickness(18, 14, 18, 14),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = ResolveThemeBrush("WalletHeroStrokeBrush"),
            Background = ResolveThemeBrush("WalletHeroBackgroundBrush"),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock
                    {
                        Text = "将获得",
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = ResolveThemeBrush("WalletHeroMutedForegroundBrush"),
                    },
                    previewTargetValue,
                    previewFormulaText,
                },
            },
        };

        void RefreshPreview()
        {
            if (rateCombo.SelectedItem is not SnWalletExchangeOption opt)
            {
                return;
            }

            var srcPocket = ViewModel.Pockets.FirstOrDefault(
                p => string.Equals(p.Currency, opt.SourceCurrency, StringComparison.OrdinalIgnoreCase));
            var avail = srcPocket?.AvailableAmount ?? 0m;
            availableHint.Text = $"当前可用：{avail:0.###} {opt.SourceCurrencyShort}";
            amountBox.Header = $"兑换数量 ({opt.SourceCurrencyShort})";
            previewFormulaText.Text = opt.FormulaBadgeText;

            if (decimal.TryParse(amountBox.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
                && parsed > 0)
            {
                var target = WalletFormatting.CalculateExchangeTargetAmount(parsed, opt.SourceAmount, opt.TargetAmount);
                previewTargetValue.Text = $"{WalletFormatting.FormatExchangeAmount(target)} {opt.TargetCurrencyShort}";
            }
            else
            {
                previewTargetValue.Text = $"— {opt.TargetCurrencyShort}";
            }
        }

        rateCombo.SelectionChanged += (_, _) => RefreshPreview();
        amountBox.TextChanged += (_, _) => RefreshPreview();
        RefreshPreview();

        var errorText = CreateDialogErrorText();
        var panel = new StackPanel { Spacing = 12, MinWidth = 370 };
        panel.Children.Add(rateCombo);
        panel.Children.Add(amountBox);
        panel.Children.Add(availableHint);
        panel.Children.Add(previewCard);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "兑换",
            Content = panel,
            PrimaryButtonText = "确认兑换",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        decimal validatedAmount = 0m;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            errorText.Text = string.Empty;
            if (rateCombo.SelectedItem is not SnWalletExchangeOption opt)
            {
                errorText.Text = "请选择兑换比例。";
                args.Cancel = true;
                return;
            }

            if (!decimal.TryParse(amountBox.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var amt)
                || amt <= 0)
            {
                errorText.Text = "请输入大于 0 的有效兑换数量。";
                args.Cancel = true;
                return;
            }

            if (decimal.Round(amt, 3) != amt)
            {
                errorText.Text = "兑换数量最多支持 3 位小数。";
                args.Cancel = true;
                return;
            }

            var srcPocket = ViewModel.Pockets.FirstOrDefault(
                p => string.Equals(p.Currency, opt.SourceCurrency, StringComparison.OrdinalIgnoreCase));
            if (srcPocket is not null && amt > srcPocket.AvailableAmount)
            {
                errorText.Text = $"余额不足，当前可用 {srcPocket.AvailableAmount:0.###} {opt.SourceCurrencyShort}。";
                args.Cancel = true;
                return;
            }

            validatedAmount = amt;
        };

        if (await dialog.ShowSafeAsync() == ContentDialogResult.Primary
            && rateCombo.SelectedItem is SnWalletExchangeOption chosenOption)
        {
            await ViewModel.ExchangeCurrencyAsync(validatedAmount, chosenOption);
        }
    }

    // —— Receive QR & Locked Transfer Request Dialog ——

    private async void ReceiveQr_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedWallet is null)
        {
            return;
        }

        var qrImage = new Image
        {
            Width = 200,
            Height = 200,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var qrBoxBorder = new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(16),
            Background = new SolidColorBrush(Microsoft.UI.Colors.White),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = qrImage,
        };
        var qrCaption = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.72,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        var linkOutputBox = new TextBox
        {
            Header = "收款链接",
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
        };
        var copyLinkBtn = new Button
        {
            Content = "复制收款链接",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(10),
        };
        copyLinkBtn.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(linkOutputBox.Text))
            {
                CopyTextToClipboard(linkOutputBox.Text, "收款链接已复制到剪贴板。");
            }
        };

        async Task RenderQrAsync(string payload, string caption)
        {
            linkOutputBox.Text = payload;
            qrCaption.Text = caption;
            qrImage.Source = await QrCodeImageHelper.CreateBitmapAsync(payload);
        }

        var panel = new StackPanel { Spacing = 12, MinWidth = 380 };

        if (string.IsNullOrWhiteSpace(ViewModel.SelectedWallet.PublicId))
        {
            var enableInfo = new TextBlock
            {
                Text = "请先启用当前钱包的公开钱包 ID，才能生成通用收款二维码；或直接在下方创建精确金额收款请求。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12.5,
                Opacity = 0.78,
            };
            var enableBtn = new Button
            {
                Content = "立即启用钱包 ID",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            enableBtn.Click += async (_, _) =>
            {
                if (ViewModel.TogglePublicIdCommand.CanExecute(null))
                {
                    await ViewModel.TogglePublicIdCommand.ExecuteAsync(null);
                    if (!string.IsNullOrWhiteSpace(ViewModel.SelectedWallet?.PublicId))
                    {
                        enableInfo.Visibility = Visibility.Collapsed;
                        enableBtn.Visibility = Visibility.Collapsed;
                        var uri = WalletFormatting.BuildTransferQrData(
                            ViewModel.SelectedWallet.PublicId!,
                            ViewModel.TitleText,
                            ViewModel.SelectedPocket?.Currency);
                        await RenderQrAsync(uri, $"钱包 ID：{ViewModel.SelectedWallet.PublicId} · 扫码即可向此钱包转账");
                        qrBoxBorder.Visibility = Visibility.Visible;
                    }
                }
            };
            qrBoxBorder.Visibility = Visibility.Collapsed;
            panel.Children.Add(enableInfo);
            panel.Children.Add(enableBtn);
        }
        else
        {
            var uri = WalletFormatting.BuildTransferQrData(
                ViewModel.SelectedWallet.PublicId!,
                ViewModel.TitleText,
                ViewModel.SelectedPocket?.Currency);
            await RenderQrAsync(uri, $"钱包 ID：{ViewModel.SelectedWallet.PublicId} · 让对方扫码即可向你发起转账");
        }

        panel.Children.Add(qrBoxBorder);
        panel.Children.Add(qrCaption);
        panel.Children.Add(linkOutputBox);
        panel.Children.Add(copyLinkBtn);

        // Exact payment request section (/stargate/wallets/transfer/requests)
        var reqAmountBox = new NumberBox
        {
            Header = "精确收款金额（生成锁定请求）",
            Minimum = 0,
            PlaceholderText = "0.00",
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
        };
        var reqCurrencyBox = new ComboBox
        {
            Header = "收款币种",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberPath = nameof(SnWalletPocket.CurrencyShort),
            ItemsSource = ViewModel.Pockets,
            SelectedItem = ViewModel.SelectedPocket ?? ViewModel.Pockets.FirstOrDefault(),
        };
        var reqRemarkBox = new TextBox
        {
            Header = "收款备注（可选）",
            PlaceholderText = "例如：AA 聚餐分摊",
        };
        var reqStatusText = CreateDialogErrorText();
        var createReqBtn = new Button
        {
            Content = "生成精确收款请求二维码",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(10),
        };
        createReqBtn.Click += async (_, _) =>
        {
            reqStatusText.Text = string.Empty;
            if (double.IsNaN(reqAmountBox.Value) || reqAmountBox.Value <= 0)
            {
                reqStatusText.Text = "请输入大于 0 的收款金额。";
                return;
            }

            if (reqCurrencyBox.SelectedItem is not SnWalletPocket pocket || string.IsNullOrWhiteSpace(pocket.Currency))
            {
                reqStatusText.Text = "请选择收款币种。";
                return;
            }

            try
            {
                createReqBtn.IsEnabled = false;
                var amt = decimal.Round(Convert.ToDecimal(reqAmountBox.Value), 2);
                var created = await ViewModel.CreateTransferRequestAsync(amt, pocket.Currency, reqRemarkBox.Text);
                var shareUrl = WalletFormatting.BuildTransferRequestShareUrl(created.Id);
                qrBoxBorder.Visibility = Visibility.Visible;
                var expLabel = created.ExpiresAt is { } exp ? $" · 到期 {exp.ToLocalTime():MM-dd HH:mm}" : string.Empty;
                await RenderQrAsync(shareUrl, $"精确请求：{amt:0.##} {pocket.CurrencyShort}{expLabel}");
            }
            catch (Exception ex)
            {
                reqStatusText.Text = $"生成收款请求失败：{ex.Message}";
            }
            finally
            {
                createReqBtn.IsEnabled = true;
            }
        };

        var reqExpander = new Expander
        {
            Header = "生成精确金额收款请求",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    reqAmountBox,
                    reqCurrencyBox,
                    reqRemarkBox,
                    createReqBtn,
                    reqStatusText,
                },
            },
        };
        panel.Children.Add(reqExpander);

        var dialog = new ContentDialog
        {
            Title = "收款二维码",
            Content = new ScrollViewer
            {
                MaxHeight = 560,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
            },
            CloseButtonText = "关闭",
            XamlRoot = XamlRoot,
        };
        await dialog.ShowSafeAsync();
    }

    // —— Lookup / Claim Cheque by ID or Link ——

    private async void LookupFund_OnClick(object sender, RoutedEventArgs e)
    {
        var inputBox = new TextBox
        {
            Header = "支票 ID 或链接",
            PlaceholderText = "粘贴支票 UUID 或分享链接",
        };
        var errorText = CreateDialogErrorText();
        var panel = new StackPanel { Spacing = 10, MinWidth = 360 };
        panel.Children.Add(inputBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "查找 / 领取支票",
            Content = panel,
            PrimaryButtonText = "查看支票",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        Guid parsedFundId = Guid.Empty;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (!WalletFormatting.TryParseFundId(inputBox.Text, out parsedFundId))
            {
                errorText.Text = "请输入有效的支票 UUID 或链接。";
                args.Cancel = true;
            }
        };

        if (await dialog.ShowSafeAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            var fund = await ViewModel.GetFundDetailAsync(parsedFundId);
            await PresentFundDetailAsync(new WalletFundItemViewModel(fund));
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = $"未找到该支票：{ex.Message}";
        }
    }

    // —— Item Click Handlers (Wide Detail Pane or Narrow ContentDialog) ——

    private async void Transactions_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is WalletTransactionItemViewModel item)
        {
            await PresentTransactionDetailAsync(item);
        }
    }

    private async void Funds_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is WalletFundItemViewModel item)
        {
            try
            {
                var fresh = await ViewModel.GetFundDetailAsync(item.Id);
                item = new WalletFundItemViewModel(fresh);
            }
            catch
            {
                // Fallback to list snapshot
            }

            await PresentFundDetailAsync(item);
        }
    }

    private async void Orders_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is WalletOrderItemViewModel item)
        {
            try
            {
                var fresh = await ViewModel.GetOrderDetailAsync(item.Id);
                item = new WalletOrderItemViewModel(fresh);
            }
            catch
            {
                // Fallback to list snapshot
            }

            await PresentOrderDetailAsync(item);
        }
    }

    private async void Invoices_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is WalletInvoiceItemViewModel item)
        {
            try
            {
                var fresh = await ViewModel.GetInvoiceDetailAsync(item.Id);
                item = new WalletInvoiceItemViewModel(fresh);
            }
            catch
            {
                // Fallback to list snapshot
            }

            await PresentInvoiceDetailAsync(item);
        }
    }

    private void ShowEmptyDetailPlaceholder()
    {
        _isShowingEmptyDetail = true;
        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 10,
            Margin = new Thickness(0, 72, 0, 72),
        };
        stack.Children.Add(new Border
        {
            Width = 52,
            Height = 52,
            CornerRadius = new CornerRadius(14),
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = ResolveThemeBrush("WalletSoftAccentBrush"),
            Child = new FontIcon
            {
                Glyph = "\uE9D9",
                FontSize = 21,
                Foreground = ResolveAppBrush("AccentTextFillColorPrimaryBrush", ResolveThemeBrush("WalletActionTransferIconBrush")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });
        stack.Children.Add(new TextBlock
        {
            Text = "选择记录查看详情",
            FontSize = 15.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        stack.Children.Add(new TextBlock
        {
            Text = "从左侧列表中点击任意交易、支票、订单或账单，即可在此检视详情并执行操作。",
            FontSize = 12.5,
            Opacity = 0.65,
            MaxWidth = 300,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        WideDetailPresenter.Content = stack;
    }

    private async Task PresentTransactionDetailAsync(WalletTransactionItemViewModel item)
    {
        ContentDialog? modal = null;
        var panel = BuildTransactionDetailView(item, () => modal?.Hide());
        if (_isWideLayout)
        {
            _isShowingEmptyDetail = false;
            WideDetailPresenter.Content = panel;
            return;
        }

        modal = new ContentDialog
        {
            Title = "交易详情",
            Content = new ScrollViewer
            {
                MaxHeight = 540,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
            },
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        await modal.ShowSafeAsync();
    }

    private FrameworkElement BuildTransactionDetailView(WalletTransactionItemViewModel item, Action closeIfModal)
    {
        var root = new StackPanel { Spacing = 14, MinWidth = 360 };

        var headerCard = new Border
        {
            Padding = new Thickness(18),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = ResolveAppBrush("CardStrokeColorDefaultBrush"),
            Background = ResolveAppBrush("SubtleFillColorSecondaryBrush", ResolveThemeBrush("WalletTonalSurfaceBrush")),
        };
        var headerStack = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        headerStack.Children.Add(new TextBlock
        {
            Text = item.DirectionText,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = item.AmountForeground,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        headerStack.Children.Add(new TextBlock
        {
            Text = item.FullAmountText,
            FontSize = 28,
            FontWeight = FontWeights.Bold,
            Foreground = item.AmountForeground,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        headerStack.Children.Add(new Border
        {
            Padding = new Thickness(9, 3, 9, 3),
            CornerRadius = new CornerRadius(6),
            Background = item.StatusBackground,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock
            {
                Text = item.StatusText,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = item.StatusForeground,
            },
        });
        headerCard.Child = headerStack;
        root.Children.Add(headerCard);

        var infoCard = CreateDetailSectionCard("交易信息",
            CreateDetailRow("日期", item.FullTimeText),
            CreateDetailRow("交易类型", item.TypeLabel),
            CreateDetailRow("货币", item.CurrencyShort),
            CreateDetailRow("生命周期", item.LifecycleText),
            CreateDetailRow("付款方", item.FromText),
            CreateDetailRow("收款方", item.ToText),
            CreateDetailRow("备注", item.RemarksText));
        root.Children.Add(infoCard);

        if (item.CanRespond)
        {
            var actionGrid = new Grid { ColumnSpacing = 10 };
            actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var rejectBtn = new Button
            {
                Content = "拒绝并退款",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8),
            };
            rejectBtn.Click += async (_, _) =>
            {
                closeIfModal();
                if (await ViewModel.RespondToTransactionAsync(item.Id, accept: false))
                {
                    ShowEmptyDetailPlaceholder();
                }
            };

            var confirmBtn = new Button
            {
                Content = "确认收款",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            };
            confirmBtn.Click += async (_, _) =>
            {
                closeIfModal();
                if (await ViewModel.RespondToTransactionAsync(item.Id, accept: true))
                {
                    ShowEmptyDetailPlaceholder();
                }
            };

            actionGrid.Children.Add(rejectBtn);
            Grid.SetColumn(confirmBtn, 1);
            actionGrid.Children.Add(confirmBtn);
            root.Children.Add(actionGrid);
        }

        var techCard = CreateDetailSectionCard("技术详情",
            CreateCopyableDetailRow("交易 ID", item.Id.ToString("D")),
            CreateCopyableDetailRow("付款钱包 ID", item.PayerWalletIdText),
            CreateCopyableDetailRow("收款钱包 ID", item.PayeeWalletIdText));
        root.Children.Add(techCard);

        return root;
    }

    private async Task PresentFundDetailAsync(WalletFundItemViewModel item)
    {
        ContentDialog? modal = null;
        var panel = BuildFundDetailView(item, () => modal?.Hide());
        if (_isWideLayout)
        {
            _isShowingEmptyDetail = false;
            WideDetailPresenter.Content = panel;
            return;
        }

        modal = new ContentDialog
        {
            Title = "支票详情",
            Content = new ScrollViewer
            {
                MaxHeight = 540,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
            },
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        await modal.ShowSafeAsync();
    }

    private FrameworkElement BuildFundDetailView(WalletFundItemViewModel item, Action closeIfModal)
    {
        var fund = item.Fund;
        var root = new StackPanel { Spacing = 14, MinWidth = 370 };

        var hero = new Border
        {
            Padding = new Thickness(18),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = ResolveThemeBrush("WalletHeroStrokeBrush"),
            Background = ResolveThemeBrush("WalletHeroBackgroundBrush"),
        };
        var heroStack = new StackPanel { Spacing = 6 };
        heroStack.Children.Add(new TextBlock
        {
            Text = item.TitleText,
            FontSize = 24,
            FontWeight = FontWeights.Bold,
            Foreground = ResolveThemeBrush("WalletHeroForegroundBrush"),
        });
        heroStack.Children.Add(new TextBlock
        {
            Text = $"{item.StatusText} · {item.ProgressSummaryText}",
            FontSize = 12.5,
            Foreground = ResolveThemeBrush("WalletHeroMutedForegroundBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        hero.Child = heroStack;
        root.Children.Add(hero);

        var detailRows = new List<FrameworkElement>
        {
            CreateDetailRow("模式", item.ModeText),
            CreateDetailRow("可见性", item.OpenBadgeText),
            CreateDetailRow("创建时间", item.CreatedTimeText),
        };
        if (fund.CreatorAccount is { } creator)
        {
            detailRows.Add(CreateDetailRow("创建者", creator.Nick ?? $"@{creator.Name}"));
        }

        if (fund.DeadlineAt is { Year: > 1 } dl)
        {
            detailRows.Add(CreateDetailRow("截止时间", dl.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        }

        if (fund.ExpiredAt is { Year: > 1 } exp)
        {
            detailRows.Add(CreateDetailRow("到期时间", exp.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        }

        if (!string.IsNullOrWhiteSpace(item.MessageText))
        {
            detailRows.Add(CreateDetailRow("个人消息", item.MessageText));
        }

        detailRows.Add(CreateCopyableDetailRow("支票 ID", fund.Id.ToString("D")));
        root.Children.Add(CreateDetailSectionCard("支票概述", detailRows.ToArray()));

        var recipients = fund.Recipients ?? [];
        if (recipients.Count > 0)
        {
            var recRows = recipients
                .Select(r =>
                {
                    var who = r.RecipientAccount?.Nick
                              ?? (string.IsNullOrWhiteSpace(r.RecipientAccount?.Name)
                                  ? (r.RecipientAccountId?.ToString("N")[..8] ?? "匿名用户")
                                  : $"@{r.RecipientAccount!.Name}");
                    var state = r.IsReceived
                        ? $"已完成 · {r.Amount:0.##} {item.CurrencyShort}"
                        : $"待领取 · {r.Amount:0.##} {item.CurrencyShort}";
                    return (FrameworkElement)CreateDetailRow(who, state);
                })
                .ToArray();
            root.Children.Add(CreateDetailSectionCard(fund.IsRaising ? "捐款记录" : "领取名单", recRows));
        }

        // Actions: Claim, Contribute, Copy ID, Delete (if creator)
        var actions = new StackPanel { Spacing = 8 };
        if (item.CanClaimForAccount(ViewModel.CurrentAccountId))
        {
            var claimBtn = new Button
            {
                Content = "领取支票",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9, 12, 9),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            };
            claimBtn.Click += async (_, _) =>
            {
                closeIfModal();
                if (await ViewModel.ClaimFundAsync(fund.Id))
                {
                    ShowEmptyDetailPlaceholder();
                }
            };
            actions.Children.Add(claimBtn);
        }

        if (item.CanContribute)
        {
            var contribAmountBox = new NumberBox
            {
                Header = fund.ContributionType == 1
                    ? $"固定捐款金额 ({item.CurrencyShort})"
                    : $"捐款金额 ({item.CurrencyShort})",
                Value = fund.ContributionType == 1 ? (double)fund.ContributionAmount : double.NaN,
                IsEnabled = fund.ContributionType != 1,
                Minimum = 0,
                PlaceholderText = "0.00",
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
            };
            var contribBtn = new Button
            {
                Content = "确认捐款",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9, 12, 9),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            };
            contribBtn.Click += async (_, _) =>
            {
                var amt = fund.ContributionType == 1
                    ? fund.ContributionAmount
                    : (!double.IsNaN(contribAmountBox.Value) && contribAmountBox.Value > 0
                        ? decimal.Round(Convert.ToDecimal(contribAmountBox.Value), 2)
                        : 0m);
                if (amt <= 0)
                {
                    ViewModel.ErrorMessage = "请输入大于 0 的捐款金额。";
                    return;
                }

                closeIfModal();
                if (await ViewModel.ContributeToFundAsync(fund.Id, amt))
                {
                    ShowEmptyDetailPlaceholder();
                }
            };
            actions.Children.Add(contribAmountBox);
            actions.Children.Add(contribBtn);
        }

        if (ViewModel.CurrentAccountId is { } myId && fund.CreatorAccountId == myId)
        {
            var deleteBtn = new Button
            {
                Content = "删除支票",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8),
            };
            deleteBtn.Click += async (_, _) =>
            {
                closeIfModal();
                if (await ViewModel.DeleteFundAsync(fund.Id))
                {
                    ShowEmptyDetailPlaceholder();
                }
            };
            actions.Children.Add(deleteBtn);
        }

        if (actions.Children.Count > 0)
        {
            root.Children.Add(actions);
        }

        return root;
    }

    private async Task PresentOrderDetailAsync(WalletOrderItemViewModel item)
    {
        ContentDialog? modal = null;
        var panel = BuildOrderDetailView(item, () => modal?.Hide());
        if (_isWideLayout)
        {
            _isShowingEmptyDetail = false;
            WideDetailPresenter.Content = panel;
            return;
        }

        modal = new ContentDialog
        {
            Title = "订单详情",
            Content = new ScrollViewer
            {
                MaxHeight = 540,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
            },
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        await modal.ShowSafeAsync();
    }

    private FrameworkElement BuildOrderDetailView(WalletOrderItemViewModel item, Action closeIfModal)
    {
        var order = item.Order;
        var root = new StackPanel { Spacing = 14, MinWidth = 370 };

        var hero = new Border
        {
            Padding = new Thickness(18),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = ResolveThemeBrush("WalletHeroStrokeBrush"),
            Background = ResolveThemeBrush("WalletHeroBackgroundBrush"),
        };
        var heroStack = new StackPanel { Spacing = 6 };
        heroStack.Children.Add(new TextBlock
        {
            Text = item.Title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = ResolveThemeBrush("WalletHeroForegroundBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        heroStack.Children.Add(new TextBlock
        {
            Text = item.FullAmountText,
            FontSize = 26,
            FontWeight = FontWeights.Bold,
            Foreground = ResolveThemeBrush("WalletHeroForegroundBrush"),
        });
        heroStack.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(9, 3, 9, 3),
            CornerRadius = new CornerRadius(6),
            Background = item.StatusBackground,
            Child = new TextBlock
            {
                Text = item.StatusText,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = item.StatusForeground,
            },
        });
        hero.Child = heroStack;
        root.Children.Add(hero);

        var rows = new List<FrameworkElement>
        {
            CreateDetailRow("状态", item.StatusText),
            CreateCopyableDetailRow("订单 ID", order.Id.ToString("D")),
        };
        if (order.TransactionId is { } txId)
        {
            rows.Add(CreateCopyableDetailRow("交易 ID", txId.ToString("D")));
        }

        if (order.CreatedAt is { } created)
        {
            rows.Add(CreateDetailRow("创建时间", created.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")));
        }

        if (order.EffectiveExpiredAt is { } exp)
        {
            rows.Add(CreateDetailRow("到期时间", exp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")));
        }

        if (!string.IsNullOrWhiteSpace(order.Developer?.PublisherName))
        {
            rows.Add(CreateDetailRow("开发者", order.Developer!.PublisherName!));
        }

        rows.Add(CreateCopyableDetailRow("付款钱包 ID", order.PayerWalletId?.ToString("D") ?? "-"));
        rows.Add(CreateCopyableDetailRow("收款钱包 ID", order.PayeeWalletId?.ToString("D") ?? "-"));

        if (!string.IsNullOrWhiteSpace(order.Remarks))
        {
            rows.Add(CreateDetailRow("备注", order.Remarks!));
        }

        root.Children.Add(CreateDetailSectionCard("详情", rows.ToArray()));

        if (order.Items.Count > 0)
        {
            var itemRows = order.Items
                .Select(i =>
                {
                    var cur = string.IsNullOrWhiteSpace(i.Currency)
                        ? item.CurrencyShort
                        : WalletFormatting.CurrencyShortName(i.Currency);
                    return (FrameworkElement)CreateDetailRow(
                        i.ProductIdentifier,
                        $"{i.Quantity} × {i.UnitPrice:0.##} {cur}");
                })
                .ToArray();
            root.Children.Add(CreateDetailSectionCard("付款摘要", itemRows));
        }

        if (item.IsPayable)
        {
            var payBtn = new Button
            {
                Content = "完成支付 (Solarpay)",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 10, 14, 10),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            };
            payBtn.Click += async (_, _) =>
            {
                closeIfModal();
                await ShowPayOrderDialogAsync(order);
            };
            root.Children.Add(payBtn);
        }

        return root;
    }

    private async Task ShowPayOrderDialogAsync(SnWalletOrder order)
    {
        var pinStatus = await ViewModel.GetPinStatusAsync();
        var currencyShort = WalletFormatting.CurrencyShortName(order.Currency);

        var walletCombo = new ComboBox
        {
            Header = "付款钱包",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberPath = nameof(SnWallet.DisplayName),
            ItemsSource = ViewModel.Wallets,
            SelectedItem = ViewModel.Wallets.FirstOrDefault(w => w.Id == order.PayerWalletId)
                           ?? ViewModel.SelectedWallet
                           ?? ViewModel.Wallets.FirstOrDefault(),
        };
        var pinBox = new PasswordBox
        {
            Header = "PIN 码（6 位数字）",
            PlaceholderText = "请输入您的 6 位数字 PIN 以确认付款",
            MaxLength = 6,
            Visibility = pinStatus.ValidationRequired ? Visibility.Visible : Visibility.Collapsed,
        };
        var errorText = CreateDialogErrorText();

        var summary = new Border
        {
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = ResolveThemeBrush("WalletHeroStrokeBrush"),
            Background = ResolveThemeBrush("WalletHeroBackgroundBrush"),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock
                    {
                        Text = "付款摘要",
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = ResolveThemeBrush("WalletHeroMutedForegroundBrush"),
                    },
                    new TextBlock
                    {
                        Text = $"{WalletFormatting.FormatFullAmount(order.Amount)} {currencyShort}",
                        FontSize = 26,
                        FontWeight = FontWeights.Bold,
                        Foreground = ResolveThemeBrush("WalletHeroForegroundBrush"),
                    },
                    new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(order.Remarks) ? order.Id.ToString("D") : order.Remarks!,
                        FontSize = 12,
                        Foreground = ResolveThemeBrush("WalletHeroMutedForegroundBrush"),
                        TextWrapping = TextWrapping.Wrap,
                    },
                },
            },
        };

        var panel = new StackPanel { Spacing = 12, MinWidth = 360 };
        panel.Children.Add(summary);
        panel.Children.Add(walletCombo);
        panel.Children.Add(pinBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Solarpay 付款确认",
            Content = panel,
            PrimaryButtonText = "确认付款",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (walletCombo.SelectedItem is not SnWallet)
            {
                errorText.Text = "请选择付款钱包。";
                args.Cancel = true;
                return;
            }

            if (pinStatus.ValidationRequired
                && (pinBox.Password.Length != 6 || pinBox.Password.Any(static c => !char.IsDigit(c))))
            {
                errorText.Text = "请输入 6 位数字 PIN 码。";
                args.Cancel = true;
            }
        };

        if (await dialog.ShowSafeAsync() == ContentDialogResult.Primary
            && walletCombo.SelectedItem is SnWallet payerWallet)
        {
            if (await ViewModel.PayOrderAsync(
                    order.Id,
                    payerWallet.Id,
                    pinStatus.ValidationRequired ? pinBox.Password : null))
            {
                ShowEmptyDetailPlaceholder();
            }
        }
    }

    private async Task<string?> PromptPinForOrderAsync(SnWalletOrder order)
    {
        var currencyShort = WalletFormatting.CurrencyShortName(order.Currency);
        var pinBox = new PasswordBox
        {
            Header = $"确认支付 {WalletFormatting.FormatFullAmount(order.Amount)} {currencyShort}",
            PlaceholderText = "请输入 6 位数字 PIN 码",
            MaxLength = 6,
        };
        var errorText = CreateDialogErrorText();
        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(pinBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "请输入 PIN 码",
            Content = panel,
            PrimaryButtonText = "确认",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (pinBox.Password.Length != 6 || pinBox.Password.Any(static c => !char.IsDigit(c)))
            {
                errorText.Text = "PIN 码必须是 6 位数字。";
                args.Cancel = true;
            }
        };

        return await dialog.ShowSafeAsync() == ContentDialogResult.Primary ? pinBox.Password : null;
    }

    private async Task PresentInvoiceDetailAsync(WalletInvoiceItemViewModel item)
    {
        ContentDialog? modal = null;
        var panel = BuildInvoiceDetailView(item, () => modal?.Hide());
        if (_isWideLayout)
        {
            _isShowingEmptyDetail = false;
            WideDetailPresenter.Content = panel;
            return;
        }

        modal = new ContentDialog
        {
            Title = "账单详情",
            Content = new ScrollViewer
            {
                MaxHeight = 540,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
            },
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        await modal.ShowSafeAsync();
    }

    private FrameworkElement BuildInvoiceDetailView(WalletInvoiceItemViewModel item, Action closeIfModal)
    {
        var inv = item.Invoice;
        var root = new StackPanel { Spacing = 14, MinWidth = 370 };

        var hero = new Border
        {
            Padding = new Thickness(18),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = ResolveThemeBrush("WalletHeroStrokeBrush"),
            Background = ResolveThemeBrush("WalletHeroBackgroundBrush"),
        };
        var heroStack = new StackPanel { Spacing = 6 };
        heroStack.Children.Add(new TextBlock
        {
            Text = item.Title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = ResolveThemeBrush("WalletHeroForegroundBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        heroStack.Children.Add(new TextBlock
        {
            Text = item.FullAmountText,
            FontSize = 26,
            FontWeight = FontWeights.Bold,
            Foreground = ResolveThemeBrush("WalletHeroForegroundBrush"),
        });
        heroStack.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(9, 3, 9, 3),
            CornerRadius = new CornerRadius(6),
            Background = item.StatusBackground,
            Child = new TextBlock
            {
                Text = item.StatusText,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = item.StatusForeground,
            },
        });
        hero.Child = heroStack;
        root.Children.Add(hero);

        if (inv.Items.Count > 0)
        {
            var lineRows = inv.Items
                .Select(line => (FrameworkElement)CreateDetailRow(
                    line.Description,
                    $"{WalletFormatting.FormatAmountWithSuffix(line.Amount)} {item.CurrencyShort}"))
                .ToArray();
            root.Children.Add(CreateDetailSectionCard("账单明细", lineRows));
        }

        var rows = new List<FrameworkElement>
        {
            CreateDetailRow("状态", item.StatusText),
        };
        if (!string.IsNullOrWhiteSpace(inv.Reference))
        {
            rows.Add(CreateCopyableDetailRow("参考编号", inv.Reference));
        }

        rows.Add(CreateCopyableDetailRow("账单 ID", inv.Id.ToString("D")));
        if (inv.TransactionId is { } txId)
        {
            rows.Add(CreateCopyableDetailRow("交易 ID", txId.ToString("D")));
        }

        if (inv.CreatedAt is { Year: > 1 } created)
        {
            rows.Add(CreateDetailRow("创建时间", created.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        }

        if (inv.DueAt is { Year: > 1 } due)
        {
            rows.Add(CreateDetailRow("到期时间", due.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        }

        rows.Add(CreateDetailRow("自动扣款", inv.AutoCharge ? "是" : "否"));
        if (inv.PayerWalletId is { } payer)
        {
            rows.Add(CreateCopyableDetailRow("付款钱包 ID", payer.ToString("D")));
        }

        if (inv.PayeeWalletId is { } payee)
        {
            rows.Add(CreateCopyableDetailRow("收款钱包 ID", payee.ToString("D")));
        }

        if (!string.IsNullOrWhiteSpace(inv.PaymentError))
        {
            rows.Add(CreateDetailRow("扣款错误信息", inv.PaymentError!));
        }

        root.Children.Add(CreateDetailSectionCard("详情", rows.ToArray()));

        if (item.IsOpen)
        {
            var payBtn = new Button
            {
                Content = "支付账单",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 10, 14, 10),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            };
            payBtn.Click += async (_, _) =>
            {
                closeIfModal();
                if (await ViewModel.PayInvoiceAsync(inv.Id))
                {
                    ShowEmptyDetailPlaceholder();
                }
            };
            root.Children.Add(payBtn);
        }

        return root;
    }

    // —— Helpers ——

    private static string ValidateTransferInput(
        NumberBox amountBox,
        ComboBox currencyBox,
        string? recipientText,
        SnAccount? selectedAccount,
        bool usePublicId,
        bool requirePin,
        PasswordBox pinBox,
        out decimal amount,
        out SnWalletPocket? pocket)
    {
        amount = 0;
        pocket = currencyBox.SelectedItem as SnWalletPocket;
        if (double.IsNaN(amountBox.Value) || double.IsInfinity(amountBox.Value) || amountBox.Value <= 0)
        {
            return "请输入大于 0 的转账金额。";
        }

        amount = Convert.ToDecimal(amountBox.Value);
        if (decimal.Round(amount, 2) != amount)
        {
            return "转账金额最多保留两位小数。";
        }

        if (pocket is null || string.IsNullOrWhiteSpace(pocket.Currency))
        {
            return "请选择转账币种。";
        }

        if (amount > pocket.AvailableAmount)
        {
            return $"可用余额不足，当前可用 {pocket.AvailableAmount:0.##} {pocket.CurrencyShort}。";
        }

        if (usePublicId && string.IsNullOrWhiteSpace(recipientText))
        {
            return "请输入收款方的钱包 ID。";
        }

        if (!usePublicId && selectedAccount is null && string.IsNullOrWhiteSpace(recipientText))
        {
            return "请选择或输入收款账号。";
        }

        if (requirePin && (pinBox.Password.Length != 6 || pinBox.Password.Any(static c => !char.IsDigit(c))))
        {
            return "PIN 码必须是 6 位数字。";
        }

        return string.Empty;
    }

    private Border CreateDetailSectionCard(string title, params FrameworkElement[] children)
    {
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Opacity = 0.72,
        });
        foreach (var child in children)
        {
            stack.Children.Add(child);
        }

        return new Border
        {
            Padding = new Thickness(15, 13, 15, 13),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            BorderBrush = ResolveAppBrush("CardStrokeColorDefaultBrush"),
            Background = ResolveAppBrush("SubtleFillColorSecondaryBrush", ResolveThemeBrush("WalletTonalSurfaceBrush")),
            Child = stack,
        };
    }

    private static Grid CreateDetailRow(string label, string value)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var labelBlock = new TextBlock
        {
            Text = label,
            Opacity = 0.6,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Top,
        };
        var valueBlock = new TextBlock
        {
            Text = value,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextAlignment = TextAlignment.Right,
        };
        Grid.SetColumn(valueBlock, 1);
        grid.Children.Add(labelBlock);
        grid.Children.Add(valueBlock);
        return grid;
    }

    private Grid CreateCopyableDetailRow(string label, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "-")
        {
            return CreateDetailRow(label, "-");
        }

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var labelBlock = new TextBlock
        {
            Text = label,
            Opacity = 0.6,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var copyBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 2, 6, 2),
            CornerRadius = new CornerRadius(6),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new TextBlock
                    {
                        Text = value,
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 11.5,
                        MaxWidth = 220,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    },
                    new FontIcon { Glyph = "\uE8C8", FontSize = 11, Opacity = 0.7 },
                },
            },
        };
        ToolTipService.SetToolTip(copyBtn, "点击复制");
        copyBtn.Click += (_, _) => CopyTextToClipboard(value, $"{label} 已复制到剪贴板。");

        Grid.SetColumn(copyBtn, 1);
        grid.Children.Add(labelBlock);
        grid.Children.Add(copyBtn);
        return grid;
    }

    private static TextBlock CreateDialogErrorText()
        => new()
        {
            Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 196, 43, 28)),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
}
