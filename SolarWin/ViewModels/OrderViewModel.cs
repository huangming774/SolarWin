using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using SolarWin.Helpers;
using SolarWin.Services;
using System.Collections.ObjectModel;
using System.Text.Json;

namespace SolarWin.ViewModels;

public partial class OrderProduct : ObservableObject
{
    public int ProductId { get; init; }
    public string SkuCode { get; init; } = "";
    public string Name { get; init; } = "";
    public string? PictureUrl { get; init; }

    /// <summary>已选属性摘要（如“超大杯 / 热 / 少甜”）；空串表示直接加入的默认规格。</summary>
    public string AttrSummary { get; init; } = "";
    public bool HasAttrSummary => AttrSummary.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PriceText))]
    public partial double Price { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AmountText))]
    public partial int Amount { get; set; } = 1;

    public string PriceText => Price > 0 ? $"¥{Price:0.00}" : "价格以预览为准";
    public string AmountText => $"数量 {Amount}";

    private BitmapImage? _pictureSource;
    private bool _pictureSourceResolved;

    public BitmapImage? PictureSource
    {
        get
        {
            if (!_pictureSourceResolved)
            {
                _pictureSourceResolved = true;
                if (Uri.TryCreate(PictureUrl, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    _pictureSource = new BitmapImage(uri) { DecodePixelWidth = 360 };
                }
            }
            return _pictureSource;
        }
    }
}

public sealed class OrderShop
{
    public int DeptId { get; init; }
    public string Name { get; init; } = "";
    public string Address { get; init; } = "";
    public double Longitude { get; init; }
    public double Latitude { get; init; }
    public string WorkStatus { get; init; } = "";
    public bool IsOpen => !string.Equals(WorkStatus, "打烊中", StringComparison.Ordinal);
    public string DisplayText => IsOpen ? $"{Name}  {Address}" : $"{Name}（打烊中）  {Address}";
    /// <summary>门店名 + 地址（地址缺失时只显示门店名），用于确认弹窗/支付摘要里点明自提地点。</summary>
    public string NameWithAddress => Address.Length > 0 ? $"{Name}（{Address}）" : Name;
}

public partial class OrderViewModel : ObservableObject
{
    private const string DefaultUnconfiguredStatus = "请先在上方填写并保存瑞幸 MCP 密钥后开始点餐";
    private const string DefaultReadyStatus = "已加载本机保存的密钥，可直接查找门店点餐";

    private readonly ILuckinMcpService _mcp;
    private readonly IWeatherService _weather;
    private readonly IToastService? _toast;
    private JsonElement? _previewCouponCodeList;
    private string? _previewSignature;
    private double _previewInitialPrice;
    private double _previewPrivilegeMoney;
    private double _previewDiscountPrice;
    private long _previewAboutTime;
    private string _previewShopNameWithAddress = "";
    private int _draftGeneration;
    private int _orderSessionGeneration;
    private CancellationTokenSource? _opCts;
    private int _shopGeneration;
    private CancellationTokenSource? _menuCts;
    private bool _initialized;
    private string? _persistedToken;
    private Guid? _boundAccountId;
    private bool _hasBoundAccount;
    // 会话内 (deptId, productId) → 详情解析快照缓存，避免 FillPricesAsync 与 LoadCustomizeAsync
    // 对同参 queryProductDetailInfo 重复请求。缓存 Task（而非值）以便 ProductImage_OnClick
    // 绕过 RunAsync/IsBusy 门点开规格时合并并发的同参请求为一个网络往返。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int deptId, int productId), Task<LuckinProductSpec?>> _specCache = new();

    public OrderViewModel(ILuckinMcpService mcp, IWeatherService weather, IAuthService auth, IToastService? toast = null)
    {
        _mcp = mcp;
        _weather = weather;
        _toast = toast;
        Endpoint = AppSettings.LuckinMcpEndpoint;
        LocationText = AppSettings.LuckinLastCity;

        Shops.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ShopsCountText));
            OnPropertyChanged(nameof(ShopsCountVisibility));
        };
        Products.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ProductsCountText));
            OnPropertyChanged(nameof(ProductsCountVisibility));
            OnPropertyChanged(nameof(ProductsVisibility));
            OnPropertyChanged(nameof(EmptyProductsVisibility));
        };
        Cart.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CartCountText));
            OnPropertyChanged(nameof(CartVisibility));
            OnPropertyChanged(nameof(EmptyCartVisibility));
        };

        auth.AuthenticationStateChanged += (_, _) =>
        {
            var nextAccountId = auth.IsAuthenticated ? auth.CurrentAccount?.Id : null;
            BindAccount(nextAccountId);
        };
    }

    public ObservableCollection<OrderShop> Shops { get; } = [];
    public ObservableCollection<OrderProduct> Products { get; } = [];
    public ObservableCollection<OrderProduct> Cart { get; } = [];

    [ObservableProperty] public partial string Token { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomEndpoint))]
    [NotifyPropertyChangedFor(nameof(ResetEndpointVisibility))]
    [NotifyPropertyChangedFor(nameof(EndpointSummaryText))]
    public partial string Endpoint { get; set; } = AppSettings.DefaultLuckinMcpEndpoint;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TokenStatusText))]
    [NotifyPropertyChangedFor(nameof(ClearTokenVisibility))]
    [NotifyPropertyChangedFor(nameof(TokenSavedVisibility))]
    [NotifyPropertyChangedFor(nameof(TokenMissingVisibility))]
    public partial bool HasSavedToken { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfigVisibility))]
    [NotifyPropertyChangedFor(nameof(ConfigToggleLabel))]
    public partial bool IsConfigExpanded { get; set; } = true;

    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial string LocationText { get; set; } = "";
    [ObservableProperty] public partial string ShopKeyword { get; set; } = "";
    [ObservableProperty] public partial OrderShop? SelectedShop { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = DefaultUnconfiguredStatus;
    [ObservableProperty] public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PayVisibility))]
    [NotifyPropertyChangedFor(nameof(PaySource))]
    [NotifyPropertyChangedFor(nameof(PayImageSource))]
    [NotifyPropertyChangedFor(nameof(CanOpenPayInBrowser))]
    [NotifyPropertyChangedFor(nameof(EmptyCartVisibility))]
    public partial string? PayUrl { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PayVisibility))]
    [NotifyPropertyChangedFor(nameof(PayImageSource))]
    [NotifyPropertyChangedFor(nameof(EmptyCartVisibility))]
    public partial BitmapImage? PayQrImage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOrderId))]
    [NotifyPropertyChangedFor(nameof(DisplayPaymentSummary))]
    [NotifyPropertyChangedFor(nameof(HasPaymentSummaryVisibility))]
    [NotifyPropertyChangedFor(nameof(EmptyCartVisibility))]
    public partial string OrderId { get; set; } = "";
    public bool HasOrderId => OrderId.Trim().Length > 0;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayPaymentSummary))]
    [NotifyPropertyChangedFor(nameof(HasPaymentSummaryVisibility))]
    public partial string PaymentSummary { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayPaymentSummary))]
    [NotifyPropertyChangedFor(nameof(HasPaymentSummaryVisibility))]
    public partial string DraftPaymentSummary { get; set; } = "";

    public string DisplayPaymentSummary => HasOrderId
        ? PaymentSummary
        : string.IsNullOrWhiteSpace(DraftPaymentSummary) ? PaymentSummary : DraftPaymentSummary;

    public Visibility HasPaymentSummaryVisibility => string.IsNullOrWhiteSpace(DisplayPaymentSummary)
        ? Visibility.Collapsed
        : Visibility.Visible;

    public Visibility ConfigVisibility => IsConfigExpanded ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ClearTokenVisibility => HasSavedToken ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TokenSavedVisibility => HasSavedToken ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TokenMissingVisibility => HasSavedToken ? Visibility.Collapsed : Visibility.Visible;
    public string TokenStatusText => HasSavedToken ? "已保存密钥" : "未配置密钥";
    public string ConfigToggleLabel => IsConfigExpanded ? "收起配置" : "API 与密钥";
    public bool IsCustomEndpoint => !string.Equals(Endpoint.Trim(), AppSettings.DefaultLuckinMcpEndpoint, StringComparison.OrdinalIgnoreCase);
    public Visibility ResetEndpointVisibility => IsCustomEndpoint ? Visibility.Visible : Visibility.Collapsed;
    public string EndpointSummaryText => $"MCP 接口：{Endpoint}";

    public string ShopsCountText => Shops.Count == 0 ? string.Empty : $"共 {Shops.Count} 家";
    public Visibility ShopsCountVisibility => Shops.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ProductsCountText => Products.Count == 0 ? string.Empty : $"共 {Products.Count} 款";
    public Visibility ProductsCountVisibility => Products.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProductsVisibility => Products.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyProductsVisibility => Products.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private string? _cachedPayUrl;
    private BitmapImage? _cachedPaySource;

    private static bool TryGetHttpUri(string? raw, out Uri? uri)
        => Uri.TryCreate(raw, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private bool HasHttpPayUrl => TryGetHttpUri(PayUrl, out _);

    public string CartCountText => Cart.Count == 0 ? "空" : $"{Cart.Sum(x => x.Amount)} 杯";
    public Visibility CartVisibility => Cart.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyCartVisibility => Cart.Count == 0 && !HasOrderId && !HasHttpPayUrl && PayQrImage is null
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string? CurrentDraftSignature => BuildOrderSignature();

    public Visibility PayVisibility => HasHttpPayUrl || PayQrImage is not null ? Visibility.Visible : Visibility.Collapsed;
    public BitmapImage? PaySource
    {
        get
        {
            if (string.Equals(_cachedPayUrl, PayUrl, StringComparison.Ordinal))
            {
                return _cachedPaySource;
            }

            _cachedPayUrl = PayUrl;
            _cachedPaySource = TryGetHttpUri(PayUrl, out var uri)
                ? new BitmapImage(uri!) { DecodePixelWidth = 360 }
                : null;
            return _cachedPaySource;
        }
    }
    public BitmapImage? PayImageSource => PaySource ?? PayQrImage;
    public bool CanOpenPayInBrowser => HasHttpPayUrl;
    public double CartTotal => Cart.Sum(x => x.Price * x.Amount);
    public string CartTotalText => $"商品估价 ¥{CartTotal:0.00}";
    public string CartTotalAmountText => $"¥{CartTotal:0.00}";
    public bool HasValidPreview => _previewSignature is not null
        && _previewSignature == BuildOrderSignature();
    public string ConfirmationText =>
        $"自提门店：{_previewShopNameWithAddress}\n商品：{Cart.Count} 项\n原价：¥{_previewInitialPrice:0.00}\n优惠：¥{_previewPrivilegeMoney:0.00}\n应付：¥{_previewDiscountPrice:0.00}\n确认后将创建真实订单（到店自取，无配送），并生成支付二维码。";

    partial void OnSelectedShopChanged(OrderShop? value)
    {
        CancelMenuLoad();
        _specCache.Clear();
        Products.Clear();
        Cart.Clear();
        OnCartChanged();

        if (value is { DeptId: > 0 } shop && string.IsNullOrWhiteSpace(SearchText))
        {
            TryHydrateShopMenuFromOfflineCache(shop);
        }
    }

    /// <summary>
    /// 进入点餐页时加载本机保存的密钥与 API 配置；首次加载后跨切页保留会话状态，不覆盖用户当前编辑。
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (_initialized)
            {
                if (string.IsNullOrWhiteSpace(Token))
                {
                    var recovered = await _mcp.GetTokenAsync(cancellationToken);
                    if (!string.IsNullOrWhiteSpace(recovered))
                    {
                        _persistedToken = recovered;
                        Token = recovered;
                        HasSavedToken = true;
                    }
                }
                return;
            }

            Endpoint = AppSettings.LuckinMcpEndpoint;
            if (string.IsNullOrWhiteSpace(LocationText))
            {
                LocationText = AppSettings.LuckinLastCity;
            }

            var savedToken = await _mcp.GetTokenAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(savedToken))
            {
                _persistedToken = savedToken;
                Token = savedToken;
                HasSavedToken = true;
                IsConfigExpanded = false;
                if (string.Equals(StatusText, DefaultUnconfiguredStatus, StringComparison.Ordinal))
                {
                    StatusText = DefaultReadyStatus;
                }
            }
            else
            {
                _persistedToken = null;
                HasSavedToken = false;
                IsConfigExpanded = true;
                if (string.Equals(StatusText, DefaultReadyStatus, StringComparison.Ordinal))
                {
                    StatusText = DefaultUnconfiguredStatus;
                }
            }

            _initialized = true;
        }
        catch (OperationCanceledException)
        {
            // Ignore navigation cancellation.
        }
        catch (Exception ex)
        {
            StatusText = $"读取本机密钥失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 绑定当前激活的 SolarWin 账号以隔离瑞幸 MCP 密钥、购物车、订单预览与支付二维码。
    /// 同一已登录账号的令牌刷新保持幂等，不打断正在进行的点餐会话；跨账号切换或登出时清空全部状态并断开旧 MCP 客户端。
    /// </summary>
    public void BindAccount(Guid? accountId)
    {
        var normalized = accountId is { } id && id != Guid.Empty ? id : (Guid?)null;
        if (_hasBoundAccount && _boundAccountId == normalized && normalized is not null)
        {
            return;
        }

        var changed = !_hasBoundAccount || _boundAccountId != normalized;
        _hasBoundAccount = true;
        _boundAccountId = normalized;
        _mcp.BindAccount(normalized);

        if (!changed && normalized is null && !_initialized && Cart.Count == 0 && Shops.Count == 0 && string.IsNullOrEmpty(Token))
        {
            return;
        }

        if (App.DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(ResetUiSessionCore);
        }
        else
        {
            ResetUiSessionCore();
        }
    }

    /// <summary>登出 / 跨账号切换时调用：清空全部会话状态并解绑点餐密钥作用域。
    /// 因为 OrderViewModel 是 Singleton，会话数据跨导航保留，必须显式清理避免下一账号看到上一会话的密钥、购物车或未支付订单入口。
    /// </summary>
    public void Reset()
    {
        _hasBoundAccount = true;
        _boundAccountId = null;
        _mcp.BindAccount(null);
        if (App.DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(ResetUiSessionCore);
        }
        else
        {
            ResetUiSessionCore();
        }
    }

    private void ResetUiSessionCore()
    {
        try
        {
            _orderSessionGeneration++;
            _opCts?.Cancel();
            _menuCts?.Cancel();
            _initialized = false;
            _persistedToken = null;
            _specCache.Clear();
            // 先清 SelectedShop 触发 OnSelectedShopChanged（CancelMenuLoad + 清 Products/Cart + 失效预览签名）
            SelectedShop = null;
            Shops.Clear();
            Products.Clear();
            Cart.Clear();
            _previewInitialPrice = 0;
            _previewPrivilegeMoney = 0;
            _previewDiscountPrice = 0;
            InvalidatePreviewAndPayment();
            Token = "";
            HasSavedToken = false;
            IsConfigExpanded = true;
            Endpoint = AppSettings.LuckinMcpEndpoint;
            SearchText = "";
            LocationText = "";
            ShopKeyword = "";
            StatusText = DefaultUnconfiguredStatus;
            ClearPaymentDisplay();
            OrderId = "";
            PaymentSummary = "";
            DraftPaymentSummary = "";
            OnPropertyChanged(nameof(CartTotal));
            OnPropertyChanged(nameof(CartTotalText));
            OnPropertyChanged(nameof(CartTotalAmountText));
            OnPropertyChanged(nameof(CartCountText));
            OnPropertyChanged(nameof(DisplayPaymentSummary));
            OnPropertyChanged(nameof(HasPaymentSummaryVisibility));
        }
        catch
        {
            // best-effort：登出清理失败不影响登出流程
        }
    }

    private void ClearPaymentDisplay()
    {
        _cachedPayUrl = null;
        _cachedPaySource = null;
        PayUrl = null;
        PayQrImage = null;
    }

    /// <summary>中止进行中的菜单加载（切店 / 重新搜索门店）。代际计数 + 菜单专用 CTS，
    /// 仿 ChatDetailViewModel.CancelMessageLoad（ViewModels/ChatDetailViewModel.cs:490）。
    /// </summary>
    private void CancelMenuLoad()
    {
        _shopGeneration++;
        if (_menuCts is null) return;
        try { _menuCts.Cancel(); }
        catch { }
        _menuCts.Dispose();
        _menuCts = null;
    }

    private bool IsStaleMenuLoad(int generation)
        => generation != _shopGeneration;

    [RelayCommand]
    private void ToggleConfig() => IsConfigExpanded = !IsConfigExpanded;

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ResetEndpointAsync()
    {
        try
        {
            Endpoint = AppSettings.DefaultLuckinMcpEndpoint;
            AppSettings.LuckinMcpEndpoint = AppSettings.DefaultLuckinMcpEndpoint;
            await _mcp.ResetClientAsync();
            StatusText = "已恢复默认瑞幸 MCP API 地址";
            _toast?.ShowInAppOnly("已恢复默认 API 地址", ToastKind.Info);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            StatusText = $"恢复默认地址失败：{ex.Message}";
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ClearTokenAsync()
    {
        try
        {
            await _mcp.ClearTokenAsync();
            _persistedToken = null;
            Token = "";
            HasSavedToken = false;
            IsConfigExpanded = true;
            StatusText = "已清除本机保存的密钥，请重新填写后再点餐";
            _toast?.ShowInAppOnly("已清除本机保存的点餐密钥", ToastKind.Info);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            StatusText = $"清除密钥失败：{ex.Message}";
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SaveTokenAsync()
    {
        try
        {
            if (!LuckinTokenStore.TryNormalizeEndpoint(Endpoint, out var normalizedEndpoint, out var endpointError))
            {
                StatusText = endpointError ?? "MCP API 地址格式无效";
                return;
            }

            var endpointChanged = !string.Equals(AppSettings.LuckinMcpEndpoint, normalizedEndpoint, StringComparison.Ordinal);
            AppSettings.LuckinMcpEndpoint = normalizedEndpoint;
            Endpoint = normalizedEndpoint;

            var normalizedInput = LuckinTokenStore.NormalizeToken(Token);
            if (!string.IsNullOrWhiteSpace(normalizedInput))
            {
                var validated = LuckinTokenStore.ValidateAndNormalizeToken(normalizedInput);
                await _mcp.SaveTokenAsync(validated);
                _persistedToken = validated;
                Token = validated;
                HasSavedToken = true;
                IsConfigExpanded = false;
                StatusText = "密钥与 API 配置已加密保存，切页或重启后自动生效";
                _toast?.ShowInAppOnly("点餐密钥与 API 配置已保存", ToastKind.Success);
                return;
            }

            if (HasSavedToken)
            {
                var existing = await _mcp.GetTokenAsync();
                if (!string.IsNullOrWhiteSpace(existing))
                {
                    _persistedToken = existing;
                    Token = existing;
                    if (endpointChanged)
                    {
                        await _mcp.ResetClientAsync();
                    }

                    IsConfigExpanded = false;
                    StatusText = "API 地址已保存，继续使用本机已保存的密钥";
                    _toast?.ShowInAppOnly("点餐 API 地址已保存", ToastKind.Success);
                    return;
                }
            }

            HasSavedToken = false;
            IsConfigExpanded = true;
            StatusText = "请输入瑞幸 MCP 密钥";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
        }
    }

    internal async Task<bool> EnsureConfigReadyForCallAsync(CancellationToken cancellationToken)
    {
        if (!LuckinTokenStore.TryNormalizeEndpoint(Endpoint, out var normalizedEndpoint, out var endpointError))
        {
            IsConfigExpanded = true;
            StatusText = endpointError ?? "MCP API 地址格式无效";
            return false;
        }

        if (!string.Equals(AppSettings.LuckinMcpEndpoint, normalizedEndpoint, StringComparison.Ordinal))
        {
            AppSettings.LuckinMcpEndpoint = normalizedEndpoint;
            Endpoint = normalizedEndpoint;
            await _mcp.ResetClientAsync(cancellationToken);
        }

        var normalizedInput = LuckinTokenStore.NormalizeToken(Token);
        if (!string.IsNullOrWhiteSpace(normalizedInput))
        {
            var validated = LuckinTokenStore.ValidateAndNormalizeToken(normalizedInput);
            if (!HasSavedToken || !string.Equals(validated, _persistedToken, StringComparison.Ordinal))
            {
                await _mcp.SaveTokenAsync(validated, cancellationToken);
                _persistedToken = validated;
                Token = validated;
                HasSavedToken = true;
                IsConfigExpanded = false;
            }

            return true;
        }

        var persisted = await _mcp.GetTokenAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(persisted))
        {
            _persistedToken = persisted;
            Token = persisted;
            HasSavedToken = true;
            return true;
        }

        HasSavedToken = false;
        IsConfigExpanded = true;
        StatusText = "请先填写并保存瑞幸 MCP 密钥";
        return false;
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SearchShopsAsync()
    {
        var sessionGeneration = _orderSessionGeneration;
        await RunAsync(async ct =>
        {
            if (!await EnsureConfigReadyForCallAsync(ct)) return;
            var cityName = LocationText.Trim();
            AppSettings.LuckinLastCity = cityName;
            StatusText = cityName.Length == 0 ? "正在自动定位并查找附近门店…" : $"正在查找「{cityName}」附近门店…";
            var location = cityName.Length == 0
                ? await _weather.ResolveLocationFromIpAsync(ct)
                : (await _weather.SearchChinaCitiesAsync(cityName, ct)).FirstOrDefault();
            if (sessionGeneration != _orderSessionGeneration || ct.IsCancellationRequested) return;
            if (location is null)
            {
                Shops.Clear();
                SelectedShop = null;
                StatusText = $"没有找到城市“{cityName}”，请换用完整城市名";
                return;
            }

            var args = new Dictionary<string, object?>
            {
                ["longitude"] = location.Longitude,
                ["latitude"] = location.Latitude
            };
            var keyword = ShopKeyword.Trim();
            if (keyword.Length > 0) args["deptName"] = keyword;
            var response = await _mcp.CallAsync("queryShopList", args, ct);
            if (sessionGeneration != _orderSessionGeneration || ct.IsCancellationRequested) return;
            var shops = LuckinJson.FindEntities(response, "deptId", "deptID");

            Shops.Clear();
            foreach (var item in shops)
            {
                var id = LuckinJson.Int32(item, "deptId", "deptID", "id");
                if (id <= 0) continue;
                Shops.Add(new OrderShop
                {
                    DeptId = id,
                    Name = LuckinJson.String(item, "deptName", "name", "shopName"),
                    Address = LuckinJson.String(item, "address", "deptAddress", "shopAddress"),
                    Longitude = LuckinJson.Number(item, "longitude", "lng"),
                    Latitude = LuckinJson.Number(item, "latitude", "lat"),
                    WorkStatus = LuckinJson.String(item, "workStatus")
                });
            }

            SelectedShop = Shops.FirstOrDefault(x => x.IsOpen) ?? Shops.FirstOrDefault();
            // 点名省份（如“珠海市（广东）”），避免同名小地名再次造成静默错位。
            var resolvedName = string.IsNullOrWhiteSpace(location.Name)
                ? cityName
                : !string.IsNullOrWhiteSpace(location.Admin1) &&
                  !string.Equals(location.Admin1.TrimEnd('市'), location.Name.TrimEnd('市'), StringComparison.Ordinal)
                    ? $"{location.Name}（{location.Admin1}）"
                    : location.Name;
            var closedCount = Shops.Count(x => !x.IsOpen);
            if (Products.Count > 0 && SelectedShop is { } selectedCached)
            {
                StatusText = closedCount == 0
                    ? $"{resolvedName}附近找到 {Shops.Count} 家门店；已从本地缓存秒开「{selectedCached.Name}」{Products.Count} 款咖啡"
                    : $"{resolvedName}附近找到 {Shops.Count} 家门店（{closedCount} 家打烊中）；已从本地缓存秒开「{selectedCached.Name}」{Products.Count} 款咖啡";
            }
            else
            {
                StatusText = closedCount == 0
                    ? $"{resolvedName}附近找到 {Shops.Count} 家门店，请确认自提门店"
                    : $"{resolvedName}附近找到 {Shops.Count} 家门店（{closedCount} 家打烊中），请确认自提门店";
            }
        });
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SearchProductsAsync()
    {
        if (SelectedShop is not { } shop)
        {
            StatusText = "请先选择门店";
            return;
        }

        // 全量菜单扫描合法耗时可达数分钟（首次盲扫最多 300 次搜索 + N 次详情补价；词典加速后仅 ~35-50 次），
        // 必须放宽应用层超时上限，否则正常扫描会被半路打断丢数据。
        await RunAsync(async ct =>
        {
            if (!await EnsureConfigReadyForCallAsync(ct)) return;
            CancelMenuLoad();
            _menuCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var menuCt = _menuCts.Token;
            var generation = _shopGeneration;

            var search = SearchText.Trim();
            if (search.Length > 0)
            {
                Products.Clear();
                var keywordFound = new Dictionary<string, OrderProduct>(StringComparer.OrdinalIgnoreCase);
                var batch = await SearchProductBatchAsync(shop.DeptId, search, suppressErrors: false, menuCt);
                if (IsStaleMenuLoad(generation)) return;
                AppendProducts(batch.Products, keywordFound);
                RecordKnownProductNames(batch.Products);
                StatusText = Products.Count == 0
                    ? $"没有找到“{search}”，请换个商品关键词"
                    : $"找到 {Products.Count} 款与“{search}”相关的商品，正在读取价格…";
                try { await FillPricesAsync(shop.DeptId, batch.Products, menuCt); }
                catch (OperationCanceledException) { return; }
                if (IsStaleMenuLoad(generation)) return;
                if (Products.Count > 0)
                {
                    StatusText = $"找到 {Products.Count} 款与“{search}”相关的商品";
                }
                return;
            }

            // Stale-While-Revalidate：若当前列表已有本地缓存菜单，刷新期间保留现有商品与已缓存价格，不清空白屏等待。
            if (Products.Count == 0)
            {
                TryHydrateShopMenuFromOfflineCache(shop);
            }

            var cachedPricesByKey = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var found = new Dictionary<string, OrderProduct>(StringComparer.OrdinalIgnoreCase);
            var hadPreloadedCache = Products.Count > 0;
            foreach (var existing in Products)
            {
                var key = GetProductDedupKey(existing);
                found[key] = existing;
                if (existing.Price > 0)
                {
                    cachedPricesByKey[key] = existing.Price;
                }
            }

            var liveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var issued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failed = 0;

            var knownNames = LoadKnownProductNames();
            var useDictionaryFastPath = knownNames.Count >= 12;

            if (useDictionaryFastPath)
            {
                var probeQueries = LuckinMenuSweep.BuildDictionaryProbeQueries(knownNames, issued);
                StatusText = hadPreloadedCache
                    ? $"已秒开缓存菜单（{Products.Count} 款），正在用词典定向校验实时在售（{probeQueries.Count} 次探测）…"
                    : $"正在使用跨店词典快速探测当前门店菜单（{probeQueries.Count} 次定向查询）…";

                var probeResult = await ExecuteMenuQueryWaveAsync(
                    shop.DeptId,
                    roundLabel: "词典快扫",
                    probeQueries,
                    concurrency: 6,
                    generation,
                    issued,
                    found,
                    liveKeys,
                    cachedPricesByKey,
                    menuCt);
                if (probeResult.IsStale) return;
                failed += probeResult.FailedCount;

                // 若该门店命中过少（例如特殊主题店或首次词典不完整），自动无缝回退补跑经典多轮增量扫描
                if (liveKeys.Count < 8 && failed == 0)
                {
                    useDictionaryFastPath = false;
                }
            }

            if (!useDictionaryFastPath)
            {
                if (issued.Add(LuckinMenuSweep.SeedQueries[0]))
                {
                    StatusText = hadPreloadedCache
                        ? $"已显示缓存菜单（{Products.Count} 款），正在同步当前门店咖啡菜单…"
                        : "正在读取当前门店的咖啡菜单…";
                    var primary = await SearchProductBatchAsync(shop.DeptId, LuckinMenuSweep.SeedQueries[0], suppressErrors: true, menuCt);
                    if (IsStaleMenuLoad(generation)) return;
                    if (primary.Error is not null) failed++;
                    MergeDiscoveredProducts(primary.Products, found, liveKeys, cachedPricesByKey);
                    StatusText = $"已先显示 {Products.Count} 款，正在按分类并行补全咖啡菜单…";
                }

                for (var round = 1; ; round++)
                {
                    var seedSource = liveKeys.Count > 0
                        ? found.Where(kv => liveKeys.Contains(kv.Key)).Select(kv => kv.Value.Name)
                        : found.Values.Select(x => x.Name);
                    var wave = LuckinMenuSweep.BuildWave(round, seedSource, issued);
                    if (wave.Count == 0) break;

                    var waveResult = await ExecuteMenuQueryWaveAsync(
                        shop.DeptId,
                        roundLabel: $"第 {round} 轮",
                        wave,
                        concurrency: 6,
                        generation,
                        issued,
                        found,
                        liveKeys,
                        cachedPricesByKey,
                        menuCt);
                    if (waveResult.IsStale) return;
                    failed += waveResult.FailedCount;
                    if (waveResult.NewlyDiscoveredLiveCount == 0) break;
                }
            }

            // 若整轮网络扫描无失败且此前预填了缓存，剔除当前门店已下架/售罄不在售的残留项
            if (hadPreloadedCache && failed == 0 && liveKeys.Count > 0)
            {
                for (var i = Products.Count - 1; i >= 0; i--)
                {
                    var key = GetProductDedupKey(Products[i]);
                    if (!liveKeys.Contains(key))
                    {
                        Products.RemoveAt(i);
                        found.Remove(key);
                    }
                }
            }

            StatusText = failed == 0
                ? $"已合并当前门店可搜索到的 {Products.Count} 款咖啡（{issued.Count} 次查询），正在读取价格…"
                : $"已显示 {Products.Count} 款咖啡；{failed} 个查询暂时加载失败，可重试补全；正在读取价格…";

            try { await FillPricesAsync(shop.DeptId, Products.ToArray(), menuCt); }
            catch (OperationCanceledException) { return; }
            if (IsStaleMenuLoad(generation)) return;

            SaveShopMenuToOfflineCache(shop.DeptId, Products, isComplete: failed == 0);
            RecordKnownProductNames(Products);

            StatusText = failed == 0
                ? $"已同步当前门店 {Products.Count} 款咖啡（仅 {issued.Count} 次查询，已写入本地秒开缓存）"
                : $"已显示 {Products.Count} 款咖啡；{failed} 个查询暂时加载失败，可重试补全";
        }, TimeSpan.FromSeconds(240));
    }

    [RelayCommand]
    private void AddToCart(OrderProduct? product)
    {
        if (product is null) return;
        var existing = Cart.FirstOrDefault(x =>
            x.ProductId == product.ProductId && !string.IsNullOrWhiteSpace(product.SkuCode)
            && string.Equals(x.SkuCode, product.SkuCode, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            Cart.Add(new OrderProduct
            {
                ProductId = product.ProductId,
                SkuCode = product.SkuCode,
                Name = product.Name,
                Price = product.Price,
                PictureUrl = product.PictureUrl
            });
        }
        else
        {
            existing.Amount++;
        }

        OnCartChanged();
    }

    [RelayCommand]
    private void IncreaseCartItem(OrderProduct? item)
    {
        if (item is null || !Cart.Contains(item)) return;
        item.Amount++;
        OnCartChanged();
    }

    [RelayCommand]
    private void DecreaseCartItem(OrderProduct? item)
    {
        if (item is null || !Cart.Contains(item)) return;
        if (item.Amount > 1)
        {
            item.Amount--;
        }
        else
        {
            Cart.Remove(item);
        }
        OnCartChanged();
    }

    [RelayCommand]
    private void RemoveFromCart(OrderProduct? item)
    {
        if (item is null || !Cart.Remove(item)) return;
        OnCartChanged();
    }

    private void OnCartChanged()
    {
        _draftGeneration++;
        InvalidatePreviewAndPayment();
        OnPropertyChanged(nameof(CartTotal));
        OnPropertyChanged(nameof(CartTotalText));
        OnPropertyChanged(nameof(CartTotalAmountText));
        OnPropertyChanged(nameof(CartCountText));
        OnPropertyChanged(nameof(DisplayPaymentSummary));
        OnPropertyChanged(nameof(HasPaymentSummaryVisibility));
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task PreviewAsync()
    {
        if (SelectedShop is not { } shop || Cart.Count == 0)
        {
            StatusText = "请选择门店并加入商品";
            return;
        }

        await RunAsync(async ct =>
        {
            if (!await EnsureConfigReadyForCallAsync(ct)) return;
            var previewGeneration = _draftGeneration;
            var previewSessionGeneration = _orderSessionGeneration;
            var previewSignature = BuildOrderSignature();
            var previewShop = shop;
            var productList = BuildProductList();
            if (previewSignature is null)
            {
                StatusText = "订单内容已变化，请重新预览";
                return;
            }

            InvalidatePreviewOnly();
            var response = await _mcp.CallAsync("previewOrder", new Dictionary<string, object?>
            {
                ["deptId"] = previewShop.DeptId,
                ["productList"] = productList
            }, ct);

            // The cart/shop can change while the server is calculating. Never attach
            // an old response to the newer draft or mark it valid for creation.
            if (previewSessionGeneration != _orderSessionGeneration
                || !ViewModelRaceOwnership.OwnsOrderDraft(
                    previewGeneration,
                    _draftGeneration,
                    previewSignature,
                    BuildOrderSignature()))
            {
                StatusText = "订单内容已变化，预览结果已过期，请重新预览";
                return;
            }

            if (!LuckinJson.TryNumber(response, out _previewDiscountPrice, "discountPrice"))
            {
                throw new InvalidOperationException("订单预览未返回明确的应付金额，已停止创建订单");
            }

            _previewInitialPrice = LuckinJson.TryNumber(response, out var initial, "totalInitialPrice") ? initial : CartTotal;
            _previewPrivilegeMoney = LuckinJson.TryNumber(response, out var privilege, "privilegeMoney") ? privilege : Math.Max(0, _previewInitialPrice - _previewDiscountPrice);
            _previewAboutTime = LuckinJson.TryNumber(response, out var aboutTime, "aboutTime") ? (long)aboutTime : 0;
            _previewCouponCodeList = LuckinJson.TryFindProperty(response, out var coupons, "couponCodeList") && coupons.ValueKind == JsonValueKind.Array
                ? coupons.Clone()
                : null;
            _previewSignature = previewSignature;
            _previewShopNameWithAddress = previewShop.NameWithAddress;
            DraftPaymentSummary = BuildPaymentSummary(_previewShopNameWithAddress);
            StatusText = $"订单预览完成，应付 ¥{_previewDiscountPrice:0.00}";
            OnPropertyChanged(nameof(HasValidPreview));
            OnPropertyChanged(nameof(ConfirmationText));
            OnPropertyChanged(nameof(DisplayPaymentSummary));
        });
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task CreateOrderAsync()
    {
        if (SelectedShop is not { } shop || Cart.Count == 0)
        {
            StatusText = "请选择门店并加入商品";
            return;
        }
        if (!HasValidPreview)
        {
            StatusText = "订单内容已变化，请重新预览后再创建";
            return;
        }

        await RunAsync(async ct =>
        {
            if (!await EnsureConfigReadyForCallAsync(ct)) return;
            var createGeneration = _draftGeneration;
            var createSessionGeneration = _orderSessionGeneration;
            var createSignature = BuildOrderSignature();
            var createShop = shop;
            var createProductList = BuildProductList();
            var createCouponCodeList = _previewCouponCodeList?.Clone();
            var createInitialPrice = _previewInitialPrice;
            var createPrivilegeMoney = _previewPrivilegeMoney;
            var createDiscountPrice = _previewDiscountPrice;
            var createAboutTime = _previewAboutTime;
            var createShopNameWithAddress = _previewShopNameWithAddress;
            if (createSessionGeneration != _orderSessionGeneration
                || !HasValidPreview
                || !ViewModelRaceOwnership.OwnsOrderDraft(
                    createGeneration,
                    _draftGeneration,
                    createSignature,
                    _previewSignature))
            {
                StatusText = "订单内容已变化，请重新预览后再创建";
                return;
            }

            var args = new Dictionary<string, object?>
            {
                ["deptId"] = createShop.DeptId,
                ["productList"] = createProductList,
                ["longitude"] = createShop.Longitude,
                ["latitude"] = createShop.Latitude
            };
            if (createCouponCodeList is { ValueKind: JsonValueKind.Array } coupons && coupons.GetArrayLength() > 0)
            {
                args["couponCodeList"] = coupons;
            }

            var response = await _mcp.CallAsync("createOrder", args, ct);
            if (createSessionGeneration != _orderSessionGeneration)
            {
                return;
            }
            // createOrder 成功响应格式此前未实测过（2026-09-08 店铺打烊），落盘留现场便于排查
            LogOrderResponse(response);

            // 先存订单号：二维码异常时订单已在瑞幸后台创建，必须保住查询/取消入口
            var createdOrderId = LuckinJson.String(response, "orderIdStr", "orderId");
            var createdDiscount = LuckinJson.TryNumber(response, out var serverDiscountPrice, "discountPrice")
                ? serverDiscountPrice
                : createDiscountPrice;
            var createdSummary = BuildPaymentSummary(
                createInitialPrice,
                createPrivilegeMoney,
                createdDiscount,
                createAboutTime,
                createShopNameWithAddress);
            OrderId = createdOrderId;
            PaymentSummary = createdSummary;
            // 先清空上一笔订单残留的二维码，避免新订单未返回或解析失败时用户误扫旧订单支付码
            ClearPaymentDisplay();

            var paymentPayload = LuckinJson.String(response, PaymentPayloadFields);
            var paymentShown = await TryShowPaymentAsync(paymentPayload, ct, createSessionGeneration);
            if (createSessionGeneration != _orderSessionGeneration)
            {
                return;
            }
            StatusText = (paymentShown, createdOrderId.Length > 0) switch
            {
                (true, true) => $"真实订单 {createdOrderId} 已创建，请使用下方二维码完成支付",
                (true, false) => "真实订单已创建，请使用下方二维码完成支付",
                (false, true) => $"真实订单 {createdOrderId} 已创建，但瑞幸未返回支付二维码；点「查询支付状态」重试，或到瑞幸 App 完成支付",
                _ => "订单已创建但未返回订单号和支付二维码；请到瑞幸 App 查看待支付订单，请勿重复下单"
            };

            // Do not remove a newer draft created while the server/QR was pending.
            if (createGeneration == _draftGeneration
                && string.Equals(createSignature, BuildOrderSignature(), StringComparison.Ordinal))
            {
                Cart.Clear();
                _draftGeneration++;
                _previewSignature = null;
                _previewCouponCodeList = null;
                DraftPaymentSummary = "";
                OnPropertyChanged(nameof(CartTotal));
                OnPropertyChanged(nameof(CartTotalText));
                OnPropertyChanged(nameof(CartTotalAmountText));
                OnPropertyChanged(nameof(CartCountText));
                OnPropertyChanged(nameof(HasValidPreview));
                OnPropertyChanged(nameof(ConfirmationText));
                OnPropertyChanged(nameof(DisplayPaymentSummary));
                OnPropertyChanged(nameof(HasPaymentSummaryVisibility));
            }
            else
            {
                OnPropertyChanged(nameof(DisplayPaymentSummary));
                OnPropertyChanged(nameof(HasPaymentSummaryVisibility));
            }
        });
    }

    private async Task<ProductSearchBatch> SearchProductBatchThrottledAsync(int deptId, string query, SemaphoreSlim throttle, CancellationToken cancellationToken)
    {
        await throttle.WaitAsync(cancellationToken);
        try
        {
            return await SearchProductBatchAsync(deptId, query, suppressErrors: true, cancellationToken);
        }
        finally
        {
            throttle.Release();
        }
    }

    private async Task<ProductSearchBatch> SearchProductBatchAsync(int deptId, string query, bool suppressErrors, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _mcp.CallAsync("searchProductForMcp", new Dictionary<string, object?>
            {
                ["deptId"] = deptId,
                ["query"] = query
            }, cancellationToken);
            var products = LuckinJson.FindEntities(response, "productId", "skuCode")
                .Select(ToProduct)
                .Where(product => product is not null)
                .Cast<OrderProduct>()
                .ToArray();
            return new ProductSearchBatch(products, null);
        }
        catch (Exception ex) when (suppressErrors && ex is not OperationCanceledException)
        {
            // 单个分类查询失败不阻断菜单补全，但取消必须向上传播（让 RunAsync 区分用户取消与失败）
            return new ProductSearchBatch([], ex.Message);
        }
    }

    private static string GetProductDedupKey(OrderProduct product)
        => product.ProductId > 0 ? $"id:{product.ProductId}" : $"sku:{product.SkuCode}";

    private void AppendProducts(IEnumerable<OrderProduct> products, IDictionary<string, OrderProduct> found)
    {
        foreach (var product in products)
        {
            // 菜单展示按 productId 去重：不同查询可能对同一商品带回不同推荐 sku，商品卡片只应出现一次
            var key = GetProductDedupKey(product);
            if (found.TryAdd(key, product)) Products.Add(product);
        }
    }

    private int MergeDiscoveredProducts(
        IEnumerable<OrderProduct> products,
        IDictionary<string, OrderProduct> found,
        ISet<string> liveKeys,
        IReadOnlyDictionary<string, double> cachedPricesByKey)
    {
        var newLive = 0;
        foreach (var product in products)
        {
            var key = GetProductDedupKey(product);
            if (liveKeys.Add(key))
            {
                newLive++;
            }

            if (product.Price <= 0 && cachedPricesByKey.TryGetValue(key, out var cachedPrice) && cachedPrice > 0)
            {
                product.Price = cachedPrice;
            }

            if (found.TryGetValue(key, out var existing))
            {
                if (product.Price > 0 && existing.Price <= 0)
                {
                    existing.Price = product.Price;
                }
            }
            else
            {
                found[key] = product;
                Products.Add(product);
            }
        }

        return newLive;
    }

    private async Task<(bool IsStale, int FailedCount, int NewlyDiscoveredLiveCount)> ExecuteMenuQueryWaveAsync(
        int deptId,
        string roundLabel,
        IReadOnlyList<string> wave,
        int concurrency,
        int generation,
        IReadOnlyCollection<string> issued,
        IDictionary<string, OrderProduct> found,
        ISet<string> liveKeys,
        IReadOnlyDictionary<string, double> cachedPricesByKey,
        CancellationToken menuCt)
    {
        if (wave.Count == 0) return (false, 0, 0);

        using var throttle = new SemaphoreSlim(concurrency, concurrency);
        var pending = wave
            .Select(query => SearchProductBatchThrottledAsync(deptId, query, throttle, menuCt))
            .ToList();

        var completed = 0;
        var failed = 0;
        var newlyDiscoveredLive = 0;
        Exception? cancelled = null;

        while (pending.Count > 0)
        {
            var finished = await Task.WhenAny(pending);
            pending.Remove(finished);
            ProductSearchBatch batch;
            try { batch = await finished; }
            catch (OperationCanceledException ex) { cancelled = ex; break; }

            if (IsStaleMenuLoad(generation)) break;
            completed++;
            if (batch.Error is not null) failed++;
            newlyDiscoveredLive += MergeDiscoveredProducts(batch.Products, found, liveKeys, cachedPricesByKey);
            StatusText = $"正在同步咖啡菜单：{roundLabel} {completed}/{wave.Count}，累计 {issued.Count} 次查询，已显示 {Products.Count} 款";
        }

        if (IsStaleMenuLoad(generation))
        {
            try { await Task.WhenAll(pending); } catch { }
            return (true, failed, newlyDiscoveredLive);
        }

        if (cancelled is not null)
        {
            try { await Task.WhenAll(pending); } catch { }
            throw cancelled;
        }

        return (false, failed, newlyDiscoveredLive);
    }

    private static readonly TimeSpan ShopMenuFreshTtl = TimeSpan.FromHours(12);
    private static readonly TimeSpan ShopMenuMaxStaleAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan KnownCatalogTtl = TimeSpan.FromDays(30);

    private string GetEndpointCacheSegment()
    {
        var raw = string.IsNullOrWhiteSpace(Endpoint) ? AppSettings.DefaultLuckinMcpEndpoint : Endpoint.Trim().ToLowerInvariant();
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();
    }

    private string? GetShopMenuCacheKey(int deptId)
    {
        if (deptId <= 0) return null;
        // 严格按当前绑定账号隔离门店菜单缓存；未绑定账号且无本机密钥时不跨会话落盘
        var accountScope = _boundAccountId is { } id && id != Guid.Empty
            ? id.ToString("N")
            : HasSavedToken || !string.IsNullOrWhiteSpace(_persistedToken)
                ? "local"
                : null;
        if (accountScope is null) return null;
        return $"luckin_shop_menu_v1_{accountScope}_{GetEndpointCacheSegment()}_{deptId}";
    }

    private string GetKnownCatalogCacheKey()
        => $"luckin_known_catalog_v1_{GetEndpointCacheSegment()}";

    internal bool TryHydrateShopMenuFromOfflineCache(OrderShop shop)
    {
        if (GetShopMenuCacheKey(shop.DeptId) is not { } cacheKey) return false;
        if (!OfflineCache.TryGetJson<LuckinCachedShopMenu>(cacheKey, out var cached, allowExpired: true)
            || cached?.Products is not { Count: > 0 })
        {
            return false;
        }

        var age = DateTimeOffset.UtcNow - cached.SavedAtUtc;
        if (age > ShopMenuMaxStaleAge)
        {
            return false;
        }

        var dedup = new Dictionary<string, OrderProduct>(StringComparer.OrdinalIgnoreCase);
        Products.Clear();
        foreach (var item in cached.Products)
        {
            if (item.ProductId <= 0 && string.IsNullOrWhiteSpace(item.SkuCode)) continue;
            var vm = new OrderProduct
            {
                ProductId = item.ProductId,
                SkuCode = item.SkuCode ?? "",
                Name = string.IsNullOrWhiteSpace(item.Name) ? "咖啡" : item.Name,
                PictureUrl = item.PictureUrl,
                Price = item.Price,
            };
            AppendProducts((OrderProduct[])[vm], dedup);
        }

        if (Products.Count == 0) return false;

        var isFresh = age <= ShopMenuFreshTtl && cached.IsComplete;
        StatusText = isFresh
            ? $"已从本地缓存秒开「{shop.Name}」{Products.Count} 款咖啡菜单（点击「读取菜单」可同步最新在售）"
            : $"已先展示本地缓存的 {Products.Count} 款咖啡（点击「读取菜单」可刷新最新价格与库存）";
        return true;
    }

    private void SaveShopMenuToOfflineCache(int deptId, IReadOnlyCollection<OrderProduct> products, bool isComplete)
    {
        if (products.Count == 0 || GetShopMenuCacheKey(deptId) is not { } cacheKey) return;
        var payload = new LuckinCachedShopMenu
        {
            DeptId = deptId,
            SavedAtUtc = DateTimeOffset.UtcNow,
            IsComplete = isComplete,
            Products = products.Select(static p => new LuckinCachedProduct
            {
                ProductId = p.ProductId,
                SkuCode = p.SkuCode,
                Name = p.Name,
                PictureUrl = p.PictureUrl,
                Price = p.Price,
            }).ToList(),
        };
        OfflineCache.SetJsonInBackground(cacheKey, payload, ShopMenuFreshTtl);
    }

    private List<string> LoadKnownProductNames()
    {
        if (OfflineCache.TryGetJson<LuckinKnownProductCatalog>(GetKnownCatalogCacheKey(), out var catalog, allowExpired: true)
            && catalog?.Names is { Count: > 0 } names)
        {
            return names;
        }
        return [];
    }

    private void RecordKnownProductNames(IEnumerable<OrderProduct> discovered)
    {
        var merged = new HashSet<string>(LoadKnownProductNames(), StringComparer.OrdinalIgnoreCase);
        var before = merged.Count;
        foreach (var item in discovered)
        {
            if (string.IsNullOrWhiteSpace(item.Name)) continue;
            var canonical = LuckinMenuSweep.CanonicalizeProductName(item.Name);
            if (canonical.Length >= 2)
            {
                merged.Add(canonical);
            }
        }

        if (merged.Count == 0 || merged.Count == before) return;
        var payload = new LuckinKnownProductCatalog
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Names = merged.OrderBy(static n => n, StringComparer.Ordinal).ToList(),
        };
        OfflineCache.SetJsonInBackground(GetKnownCatalogCacheKey(), payload, KnownCatalogTtl);
    }

    /// <summary>searchProductForMcp 不返回价格，用 queryProductDetailInfo 节流补全，并同步购物车中同 sku 项。
/// 详情响应本身（含 productAttrs/skuCode）一并解析为 LuckinProductSpec 写入 _specCache，供 LoadCustomizeAsync 复用。</summary>
    private async Task FillPricesAsync(int deptId, IReadOnlyCollection<OrderProduct> targets, CancellationToken cancellationToken)
    {
        // 先按会话缓存命中取价：缓存 key 含 deptId，OnSelectedShopChanged 已 Clear 缓存
        var pending = new List<OrderProduct>();
        foreach (var product in targets)
        {
            if (product.Price > 0 || product.ProductId <= 0) continue;
            var cachedTask = TryGetCachedSpec(deptId, product.ProductId);
            if (cachedTask is { } && cachedTask.IsCompletedSuccessfully && cachedTask.Result is { } cached)
            {
                ApplyPrice(product, ResolvePrice(cached.EstimatePrice, cached.InitialPrice));
                SyncCartPrice(product);
            }
            else
            {
                pending.Add(product);
            }
        }

        if (pending.Count == 0)
        {
            OnPropertyChanged(nameof(CartTotal));
            OnPropertyChanged(nameof(CartTotalText));
            OnPropertyChanged(nameof(CartTotalAmountText));
            return;
        }

        using var throttle = new SemaphoreSlim(6, 6);
        var tasks = pending.Select(async product =>
        {
            await throttle.WaitAsync(cancellationToken);
            try
            {
                var spec = await GetOrFetchSpecAsync(deptId, product.ProductId, cancellationToken);
                if (spec is null) return;
                var price = ResolvePrice(spec.EstimatePrice, spec.InitialPrice);
                if (price <= 0) return;

                product.Price = price;
                SyncCartPrice(product);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 单个商品价格读取失败不阻断菜单，价格保留“以预览为准”
            }
            finally
            {
                throttle.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks);
        OnPropertyChanged(nameof(CartTotal));
        OnPropertyChanged(nameof(CartTotalText));
        OnPropertyChanged(nameof(CartTotalAmountText));
    }

    /// <summary>同步购物车中同 sku / 同 productId 商品的价格。</summary>
    private void SyncCartPrice(OrderProduct product)
    {
        foreach (var cartItem in Cart.Where(x =>
            (!string.IsNullOrWhiteSpace(product.SkuCode) && string.Equals(x.SkuCode, product.SkuCode, StringComparison.OrdinalIgnoreCase)) ||
            (string.IsNullOrWhiteSpace(product.SkuCode) && x.ProductId == product.ProductId)))
        {
            cartItem.Price = product.Price;
        }
    }

    /// <summary>从会话缓存取同参 (deptId, productId) 的已解析规格（仍处于 in-flight 的返回其 Task）。
    /// 返回 null 表示未缓存或缓存项已失败。</summary>
    private Task<LuckinProductSpec?>? TryGetCachedSpec(int deptId, int productId)
        => _specCache.TryGetValue((deptId, productId), out var task) ? task : null;

    /// <summary>合并同参并发请求为一个网络往返：调用方 await 返回的 Task，
    /// 内部走 LuckinProductAttrs.Parse 同时给规格对话框与价格补全消费。</summary>
    private async Task<LuckinProductSpec?> GetOrFetchSpecAsync(int deptId, int productId, CancellationToken cancellationToken)
    {
        var key = (deptId, productId);
        var task = _specCache.GetOrAdd(key, _ => FetchAndCacheSpecAsync(deptId, productId, cancellationToken));
        var result = await task;
        if (result is null) _specCache.TryRemove(new KeyValuePair<(int, int), Task<LuckinProductSpec?>>(key, task));
        return result;
    }

    private async Task<LuckinProductSpec?> FetchAndCacheSpecAsync(int deptId, int productId, CancellationToken cancellationToken)
    {
        try
        {
            var detail = await _mcp.CallAsync("queryProductDetailInfo", new Dictionary<string, object?>
            {
                ["deptId"] = deptId,
                ["productId"] = productId
            }, cancellationToken);
            var spec = LuckinProductAttrs.Parse(detail);
            // 失败/空响应不缓存：避免"价格以预览为准"被永久钉死
            return spec.EstimatePrice > 0 || spec.InitialPrice > 0 || spec.SkuCode.Length > 0 ? spec : null;
        }
        catch
        {
            _specCache.TryRemove((deptId, productId), out _);
            return null;
        }
    }

    private static double ResolvePrice(double estimate, double initial)
        => estimate > 0 ? estimate : initial > 0 ? initial : 0;

    private static void ApplyPrice(OrderProduct product, double price)
    {
        if (price > 0) product.Price = price;
    }

    private static OrderProduct? ToProduct(JsonElement item)
    {
        var productId = LuckinJson.Int32(item, "productId", "id");
        var skuCode = LuckinJson.String(item, "skuCode", "sku");
        if (productId <= 0 && skuCode.Length == 0) return null;
        var name = LuckinJson.String(item, "productName", "name");
        var picture = LuckinJson.String(item, "pictureUrl", "bigPicUrl", "breviaryPicUrl");
        return new OrderProduct
        {
            ProductId = productId,
            SkuCode = skuCode,
            Name = name.Length > 0 ? name : "咖啡",
            PictureUrl = picture.Length > 0 ? picture : null,
            Price = LuckinJson.Number(item, "estimatePrice", "price")
        };
    }

    /// <summary>createOrder/queryOrderDetailInfo 里可能出现的支付载体字段（候选名，2026-09-10 前未实测，按宽收）。</summary>
    private static readonly string[] PaymentPayloadFields =
        ["payOrderQrCodeUrl", "payQrCodeUrl", "payQrcodeUrl", "payUrl", "qrCodeUrl", "paymentUrl", "cashierUrl", "mwebUrl"];

    /// <summary>把支付载体显示出来：http(s) 直接按图片展示（浏览器打开兜底），其它字符串（如 weixin:// 支付串）本地生成二维码。返回是否成功显示。</summary>
    private async Task<bool> TryShowPaymentAsync(
        string paymentPayload,
        CancellationToken cancellationToken,
        int? orderSessionGeneration = null)
    {
        if (orderSessionGeneration is { } initialGeneration
            && initialGeneration != _orderSessionGeneration)
        {
            return false;
        }

        // 确保任何空响应或二维码渲染异常都不会残留下一次之前的支付二维码
        ClearPaymentDisplay();

        if (Uri.TryCreate(paymentPayload, UriKind.Absolute, out var paymentUri) && paymentUri.Scheme is ("https" or "http"))
        {
            if (orderSessionGeneration is { } urlGeneration
                && urlGeneration != _orderSessionGeneration)
            {
                return false;
            }
            PayQrImage = null;
            PayUrl = paymentUri.AbsoluteUri;
            return true;
        }
        if (string.IsNullOrWhiteSpace(paymentPayload)) return false;

        try
        {
            var qrImage = await QrCodeImageHelper.CreateBitmapAsync(paymentPayload, cancellationToken);
            if (orderSessionGeneration is { } qrGeneration
                && qrGeneration != _orderSessionGeneration)
            {
                return false;
            }
            PayQrImage = qrImage;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ClearPaymentDisplay();
            // 支付串生成二维码失败不丢订单：保留 OrderId，用户可查询/取消
            return false;
        }
    }

    private static void LogOrderResponse(JsonElement response)
    {
        try
        {
            var dir = Path.Combine(AppPaths.RootDirectory, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "luckin-orders.log"),
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] createOrder => {response.GetRawText()}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响下单
        }
    }

    private object[] BuildProductList()
        => Cart.Select(x => (object)new { amount = x.Amount, productId = x.ProductId, skuCode = x.SkuCode }).ToArray();

    private string? BuildOrderSignature()
    {
        if (SelectedShop is not { } shop || Cart.Count == 0) return null;
        return $"{shop.DeptId}|{string.Join(';', Cart.OrderBy(x => x.ProductId).ThenBy(x => x.SkuCode).Select(x => $"{x.ProductId}:{x.SkuCode}:{x.Amount}"))}";
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task QueryOrderStatusAsync()
    {
        if (string.IsNullOrWhiteSpace(OrderId))
        {
            StatusText = "请先创建订单";
            return;
        }

        await RunAsync(async ct =>
        {
            if (!await EnsureConfigReadyForCallAsync(ct)) return;
            var querySessionGeneration = _orderSessionGeneration;
            var response = await _mcp.CallAsync("queryOrderDetailInfo", new Dictionary<string, object?>
            {
                ["orderId"] = OrderId
            }, ct);
            if (querySessionGeneration != _orderSessionGeneration)
            {
                return;
            }

            var payStatus = LuckinJson.String(response, "payStatusDesc", "payStatusText", "payStatus");
            var orderStatus = LuckinJson.String(response, "orderStatusDesc", "statusDesc", "orderStatus", "status");
            var pickCode = LuckinJson.String(response, "pickUpCode", "pickupCode", "takeCode", "code");
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(payStatus)) parts.Add($"支付状态：{payStatus}");
            if (!string.IsNullOrWhiteSpace(orderStatus)) parts.Add($"订单状态：{orderStatus}");
            if (!string.IsNullOrWhiteSpace(pickCode)) parts.Add($"取餐码：{pickCode}");
            // 找回路径：创建时没显示出二维码的订单，详情里若带回支付载体则补显示
            if (PayImageSource is null
                && await TryShowPaymentAsync(
                    LuckinJson.String(response, PaymentPayloadFields),
                    ct,
                    querySessionGeneration))
            {
                parts.Add("已找回支付二维码");
            }
            if (querySessionGeneration != _orderSessionGeneration)
            {
                return;
            }
            StatusText = parts.Count > 0
                ? string.Join("；", parts)
                : $"订单 {OrderId} 详情：{response.GetRawText()[..Math.Min(300, response.GetRawText().Length)]}";
        });
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task CancelOrderAsync()
    {
        var sessionGeneration = _orderSessionGeneration;
        var orderId = OrderId;
        if (string.IsNullOrWhiteSpace(OrderId))
        {
            StatusText = "没有可取消的订单";
            return;
        }

        await RunAsync(async ct =>
        {
            if (!await EnsureConfigReadyForCallAsync(ct)) return;
            await _mcp.CallAsync("cancelOrder", new Dictionary<string, object?>
            {
                ["orderId"] = orderId
            }, ct);
            if (sessionGeneration != _orderSessionGeneration || ct.IsCancellationRequested || OrderId != orderId) return;
            StatusText = $"订单 {OrderId} 已取消";
            PayUrl = null;
            PayQrImage = null;
            OrderId = "";
            PaymentSummary = "";
        });
    }

    private string BuildPaymentSummary(string? shopNameWithAddress = null)
        => BuildPaymentSummary(
            _previewInitialPrice,
            _previewPrivilegeMoney,
            _previewDiscountPrice,
            _previewAboutTime,
            shopNameWithAddress);

    private static string BuildPaymentSummary(
        double initialPrice,
        double privilegeMoney,
        double discountPrice,
        long aboutTime,
        string? shopNameWithAddress)
    {
        var summary = $"原价 ¥{initialPrice:0.00} · 优惠 ¥{privilegeMoney:0.00} · 应付 ¥{discountPrice:0.00}";
        if (aboutTime > 0)
        {
            var pickup = DateTimeOffset.FromUnixTimeMilliseconds(aboutTime).ToLocalTime();
            summary += $" · 预计 {pickup:HH:mm} 可取";
        }
        // MCP 只支持到店自提，摘要里始终点明订单下到哪家门店、去哪取
        if (!string.IsNullOrWhiteSpace(shopNameWithAddress))
        {
            summary += $"\n到店自取：{shopNameWithAddress}";
        }
        return summary;
    }

    private void InvalidatePreviewAndPayment()
    {
        InvalidatePreviewOnly();
        OnPropertyChanged(nameof(HasValidPreview));
        OnPropertyChanged(nameof(ConfirmationText));
    }

    private void InvalidatePreviewOnly()
    {
        _previewSignature = null;
        _previewCouponCodeList = null;
        _previewAboutTime = 0;
        _previewShopNameWithAddress = "";
        DraftPaymentSummary = "";
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
        => await RunAsync(action, TimeSpan.FromSeconds(120));

    /// <summary>
    /// 每个 RunAsync 命令自带应用层超时，防止服务端挂起时用户被锁死。默认 120s；少数长操作（如全量菜单扫描）
    /// 可显式传入更长预算，但需要其内部的子 CTS 主动通过 CreateLinkedTokenSource 链接进来才能生效——否则就是空跑。
    /// </summary>
    private async Task RunAsync(Func<CancellationToken, Task> action, TimeSpan timeout)
    {
        if (IsBusy)
        {
            StatusText = "上一个操作仍在进行，请稍候重试";
            return;
        }

        _opCts?.Cancel();
        _opCts?.Dispose();
        var cts = new CancellationTokenSource(timeout);
        _opCts = cts;
        var sessionGeneration = _orderSessionGeneration;
        try
        {
            IsBusy = true;
            await action(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Logout/reset owns the newer session and its status must not be overwritten
            // by the canceled operation from the previous account.
            if (sessionGeneration == _orderSessionGeneration)
            {
                // 统一视为“操作被打断”：无论是本 CTS 超时、还是菜单 CTS（与本 CTS 通过 CreateLinkedTokenSource
                // 或裸关联取消）触发的下游 OCE，都向用户提示可重试，避免 TaskCanceledException 原文落进 StatusText。
                StatusText = "操作已取消或超时，可重试";
            }
        }
        catch (LuckinAuthException ex)
        {
            if (sessionGeneration == _orderSessionGeneration)
            {
                IsConfigExpanded = true;
                StatusText = ex.Message;
            }
        }
        catch (Exception ex)
        {
            if (sessionGeneration == _orderSessionGeneration)
            {
                StatusText = ex.Message;
            }
        }
        finally
        {
            IsBusy = false;
            if (ReferenceEquals(_opCts, cts))
            {
                _opCts = null;
            }
            cts.Dispose();
        }
    }

    private sealed record ProductSearchBatch(IReadOnlyList<OrderProduct> Products, string? Error);
}

internal sealed class LuckinCachedShopMenu
{
    public int DeptId { get; set; }
    public DateTimeOffset SavedAtUtc { get; set; }
    public bool IsComplete { get; set; }
    public List<LuckinCachedProduct> Products { get; set; } = [];
}

internal sealed class LuckinCachedProduct
{
    public int ProductId { get; set; }
    public string SkuCode { get; set; } = "";
    public string Name { get; set; } = "";
    public string? PictureUrl { get; set; }
    public double Price { get; set; }
}

internal sealed class LuckinKnownProductCatalog
{
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public List<string> Names { get; set; } = [];
}
