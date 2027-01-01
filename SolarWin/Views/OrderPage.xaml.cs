using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SolarWin.Helpers;
using SolarWin.ViewModels;
using Windows.System;

namespace SolarWin.Views;

public sealed partial class OrderPage : Page
{
    private const double WideLayoutThreshold = 900;
    private readonly PropertyChangedEventHandler _vmPropertyChangedHandler;
    private bool _syncingTokenBox;
    private bool _isActive;
    private bool? _lastIsWide;

    public OrderViewModel ViewModel { get; }

    public OrderPage()
    {
        NavigationCacheMode = NavigationCacheMode.Enabled;
        ViewModel = App.Services.GetRequiredService<OrderViewModel>();
        InitializeComponent();
        _vmPropertyChangedHandler = OnViewModelPropertyChanged;
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SyncTokenBox();
        ApplyResponsiveLayout(LayoutRoot.ActualWidth);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isActive = true;
        ViewModel.PropertyChanged -= _vmPropertyChangedHandler;
        ViewModel.PropertyChanged += _vmPropertyChangedHandler;

        try
        {
            await ViewModel.InitializeAsync();
            if (!_isActive) return;
            SyncTokenBox();
            ApplyResponsiveLayout(LayoutRoot.ActualWidth);
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"初始化点餐页面失败：{ex.Message}";
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;
        ViewModel.PropertyChanged -= _vmPropertyChangedHandler;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(OrderViewModel.Token) or "")
        {
            if (DispatcherQueue is { } dq && !dq.HasThreadAccess)
            {
                dq.TryEnqueue(SyncTokenBox);
            }
            else
            {
                SyncTokenBox();
            }
        }
    }

    private void LayoutRoot_OnSizeChanged(object sender, SizeChangedEventArgs e)
        => ApplyResponsiveLayout(e.NewSize.Width);

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;
        var isWide = width >= WideLayoutThreshold;
        if (_lastIsWide == isWide) return;
        _lastIsWide = isWide;
        CartColumn.Width = isWide ? new GridLength(360) : new GridLength(0);
        WorkspaceGrid.ColumnSpacing = isWide ? 16 : 0;
        VisualStateManager.GoToState(this, isWide ? "Wide" : "Narrow", false);
    }

    private void SyncTokenBox()
    {
        try
        {
            if (TokenBox is null) return;
            var expected = ViewModel.Token ?? string.Empty;
            if (TokenBox.Password == expected) return;
            _syncingTokenBox = true;
            try
            {
                TokenBox.Password = expected;
            }
            finally
            {
                _syncingTokenBox = false;
            }
        }
        catch
        {
            // PasswordBox may not be loaded yet.
        }
    }

    private void TokenBox_OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingTokenBox) return;
        if (sender is PasswordBox box)
        {
            ViewModel.Token = box.Password ?? string.Empty;
        }
    }

    private void TokenBox_OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ViewModel.SaveTokenCommand.CanExecute(null))
        {
            ViewModel.SaveTokenCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void ShopSearch_OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ViewModel.SearchShopsCommand.CanExecute(null))
        {
            ViewModel.SearchShopsCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void ProductSearch_OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ViewModel.SearchProductsCommand.CanExecute(null))
        {
            ViewModel.SearchProductsCommand.Execute(null);
            e.Handled = true;
        }
    }

    private async void ClearToken_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "清除已保存的瑞幸 MCP 密钥？",
            Content = "清除后本机不再保留密钥，下次点餐需要重新填写。",
            PrimaryButtonText = "清除密钥",
            CloseButtonText = "保留",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowSafeAsync() == ContentDialogResult.Primary && ViewModel.ClearTokenCommand.CanExecute(null))
        {
            await ViewModel.ClearTokenCommand.ExecuteAsync(null);
        }
    }

    private async void ProductImage_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            // Tag="{x:Bind}" 即模板数据项本身，不依赖 DataContext 语义（x:Bind 模板内 DataContext 不可靠）
            if (sender is not FrameworkElement { Tag: OrderProduct product })
            {
                ViewModel.StatusText = "规格打开失败：未取到商品数据";
                return;
            }
            if (ViewModel.SelectedShop is null)
            {
                ViewModel.StatusText = "请先选择门店";
                return;
            }
            ViewModel.StatusText = $"正在读取「{product.Name}」的可选规格…";
            await OpenCustomizeDialogAsync(product);
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"打开规格对话框失败：{ex.Message}";
        }
    }

    private async Task OpenCustomizeDialogAsync(OrderProduct product)
    {
        var rootPanel = new StackPanel { Spacing = 12, MinWidth = 380 };
        var headerImage = !string.IsNullOrWhiteSpace(product.PictureUrl)
            ? new SolarWin.Controls.FastWin2DImage
            {
                Source = product.PictureUrl,
                Height = 140,
                DecodeWidth = 360,
                Stretch = Stretch.Uniform,
                EnableFadeIn = false,
                ShowPlaceholder = false,
                PauseWhenOffscreen = false,
            }
            : null;
        if (headerImage is not null)
        {
            rootPanel.Children.Add(headerImage);
        }

        var panel = new StackPanel { Spacing = 12 };
        rootPanel.Children.Add(panel);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"{product.Name} · 选择规格",
            Content = new ScrollViewer { Content = rootPanel, MaxHeight = 560, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "加入购物车",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        var closed = false;
        var rendering = false;
        OrderCustomizeState? state = null;
        var radios = new List<RadioButton>();

        void RenderLoading()
        {
            panel.Children.Clear();
            panel.Children.Add(new ProgressRing { IsActive = true, Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Center });
            panel.Children.Add(new TextBlock { Text = "正在读取可选规格…", HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.7 });
        }

        void RenderState()
        {
            if (state is null) return;
            rendering = true;
            try
            {
                if (headerImage is null && !string.IsNullOrWhiteSpace(state.PictureUrl))
                {
                    headerImage = new SolarWin.Controls.FastWin2DImage
                    {
                        Source = state.PictureUrl,
                        Height = 140,
                        DecodeWidth = 360,
                        Stretch = Stretch.Uniform,
                        EnableFadeIn = false,
                        ShowPlaceholder = false,
                        PauseWhenOffscreen = false,
                    };
                    rootPanel.Children.Insert(0, headerImage);
                }

                panel.Children.Clear();
                radios.Clear();
                if (state.Groups.Count == 0)
                {
                    panel.Children.Add(new TextBlock { Text = "该商品没有可选规格，将按默认配方下单", Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
                }
                foreach (var group in state.Groups)
                {
                    panel.Children.Add(new TextBlock { Text = group.Name, FontWeight = FontWeights.SemiBold });
                    var groupPanel = new StackPanel { Spacing = 4 };
                    foreach (var option in group.Options)
                    {
                        var radio = new RadioButton
                        {
                            Content = option.Label,
                            IsChecked = ReferenceEquals(option, group.SelectedOption),
                            GroupName = $"attr{group.AttributeId}",
                            Tag = (group, option),
                            IsEnabled = !state.IsSwitching && option.CanSelected,
                        };
                        radio.Checked += RadioOption_OnChecked;
                        radios.Add(radio);
                        groupPanel.Children.Add(radio);
                    }
                    panel.Children.Add(groupPanel);
                }
                panel.Children.Add(new TextBlock { Text = state.PriceText, FontSize = 18, FontWeight = FontWeights.SemiBold });
                panel.Children.Add(new TextBlock { Text = state.Summary, Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
            }
            finally
            {
                rendering = false;
            }
        }

        async void RadioOption_OnChecked(object sender, RoutedEventArgs args)
        {
            if (rendering || closed || state is null) return;
            if (sender is not RadioButton { Tag: (OrderAttrGroupState group, OrderAttrOptionState option) }) return;
            if (ReferenceEquals(option, group.SelectedOption)) return;

            try
            {
                dialog.IsPrimaryButtonEnabled = false;
                foreach (var item in radios) item.IsEnabled = false;
                // 成功与失败都以 state 为准整体重渲染（服务端可能重映射其它组，失败时状态未变）
                await ViewModel.SwitchCustomizeOptionAsync(state, group, option);
            }
            finally
            {
                dialog.IsPrimaryButtonEnabled = true;
                if (!closed) RenderState();
            }
        }

        RenderLoading();
        var showTask = dialog.ShowSafeAsync();
        if (showTask.IsCompleted)
        {
            return;
        }

        state = await ViewModel.LoadCustomizeAsync(product);
        if (state is null)
        {
            dialog.Hide();
            await showTask;
            return;
        }

        RenderState();
        var result = await showTask;
        closed = true;
        if (result == ContentDialogResult.Primary) ViewModel.AddCustomizedToCart(state);
    }

    private async void CreateOrder_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Cart.Count == 0)
        {
            ViewModel.StatusText = "请先加入商品";
            return;
        }
        if (!ViewModel.HasValidPreview)
        {
            ViewModel.StatusText = "请先预览最终价格；购物车变化后需要重新预览";
            return;
        }

        var confirmationSignature = ViewModel.CurrentDraftSignature;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "确认创建真实订单？",
            Content = ViewModel.ConfirmationText,
            PrimaryButtonText = "创建并生成支付二维码",
            CloseButtonText = "返回检查",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowSafeAsync() == ContentDialogResult.Primary)
        {
            if (!string.Equals(confirmationSignature, ViewModel.CurrentDraftSignature, StringComparison.Ordinal)
                || !ViewModel.HasValidPreview)
            {
                ViewModel.StatusText = "订单内容已变化，请重新预览后再创建";
                return;
            }

            if (ViewModel.CreateOrderCommand.CanExecute(null))
            {
                await ViewModel.CreateOrderCommand.ExecuteAsync(null);
            }
        }
    }

    private async void OpenPayment_OnClick(object sender, RoutedEventArgs e)
    {
        if (Uri.TryCreate(ViewModel.PayUrl, UriKind.Absolute, out var paymentUri) && paymentUri.Scheme is "https" or "http")
        {
            var launched = await Windows.System.Launcher.LaunchUriAsync(paymentUri);
            if (!launched) ViewModel.StatusText = "无法打开支付二维码，请直接使用页面中的二维码扫码支付";
        }
    }

    private async void CancelOrder_OnClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ViewModel.OrderId))
        {
            ViewModel.StatusText = "没有可取消的订单";
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "取消这笔订单？",
            Content = $"订单 {ViewModel.OrderId}\n仅未支付订单可取消；已支付订单请到瑞幸 App 处理。",
            PrimaryButtonText = "取消订单",
            CloseButtonText = "保留订单",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowSafeAsync() == ContentDialogResult.Primary && ViewModel.CancelOrderCommand.CanExecute(null))
        {
            await ViewModel.CancelOrderCommand.ExecuteAsync(null);
        }
    }
}
