using System.Collections.ObjectModel;
using System.Net;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

public partial class WalletViewModel : ObservableObject
{
    private const int PageSize = 20;
    private const int MaxListItems = 150;
    private const int StatsPeriodDays = 30;

    private readonly ISolarApiClient _api;
    private readonly IAuthService? _auth;
    private readonly IChatWebSocketService? _webSocket;

    private readonly List<SnWalletTransaction> _rawTransactions = [];
    private Guid? _walletId;
    private string _selectedCurrencyCode = "points";

    private int _offset;
    private bool _hasMore;
    private int _loadVersion;
    private int _statsVersion;
    private string? _direction;

    private int _fundsOffset;
    private bool _hasMoreFunds;
    private int _fundsVersion;
    private bool _fundsLoaded;

    private int _ordersOffset;
    private bool _hasMoreOrders;
    private int _ordersVersion;
    private bool _ordersLoaded;

    private int _invoicesOffset;
    private bool _hasMoreInvoices;
    private int _invoicesVersion;
    private bool _invoicesLoaded;
    private string? _invoiceStatusFilter;

    private bool _isRealtimeAttached;
    private bool _pendingRealtimeRefresh;

    public WalletViewModel(
        ISolarApiClient api,
        IAuthService? auth = null,
        IChatWebSocketService? webSocket = null)
    {
        _api = api;
        _auth = auth;
        _webSocket = webSocket;
    }

    public Guid? CurrentAccountId => _auth?.CurrentAccount?.Id;

    public ObservableCollection<SnWallet> Wallets { get; } = [];

    public ObservableCollection<SnWalletPocket> Pockets { get; } = [];

    public ObservableCollection<WalletTransactionItemViewModel> Transactions { get; } = [];

    public ObservableCollection<WalletFundItemViewModel> Funds { get; } = [];

    public ObservableCollection<WalletOrderItemViewModel> Orders { get; } = [];

    public ObservableCollection<WalletInvoiceItemViewModel> Invoices { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTransactionsEmpty))]
    [NotifyPropertyChangedFor(nameof(TransactionsEmptyVisibility))]
    [NotifyPropertyChangedFor(nameof(NoWalletVisibility))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderBusy))]
    [NotifyPropertyChangedFor(nameof(HeaderBusyVisibility))]
    [NotifyPropertyChangedFor(nameof(CanRefresh))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFundsEmpty))]
    [NotifyPropertyChangedFor(nameof(FundsEmptyVisibility))]
    public partial bool IsLoadingFunds { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMoreFunds { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOrdersEmpty))]
    [NotifyPropertyChangedFor(nameof(OrdersEmptyVisibility))]
    public partial bool IsLoadingOrders { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMoreOrders { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInvoicesEmpty))]
    [NotifyPropertyChangedFor(nameof(InvoicesEmptyVisibility))]
    public partial bool IsLoadingInvoices { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMoreInvoices { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHeaderBusy))]
    [NotifyPropertyChangedFor(nameof(HeaderBusyVisibility))]
    public partial bool IsMutating { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(IsTransactionsEmpty))]
    [NotifyPropertyChangedFor(nameof(TransactionsEmptyVisibility))]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionMessage))]
    public partial string? ActionMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatsErrorVisibility))]
    [NotifyPropertyChangedFor(nameof(StatsCardsVisibility))]
    public partial bool HasStatsError { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWallet))]
    [NotifyPropertyChangedFor(nameof(WalletContentVisibility))]
    [NotifyPropertyChangedFor(nameof(NoWalletVisibility))]
    [NotifyPropertyChangedFor(nameof(SetDefaultVisibility))]
    [NotifyPropertyChangedFor(nameof(CopyPublicIdVisibility))]
    [NotifyPropertyChangedFor(nameof(PublicIdPillVisibility))]
    [NotifyPropertyChangedFor(nameof(WalletFooterChipsVisibility))]
    public partial SnWallet? SelectedWallet { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeldBadgeVisibility))]
    [NotifyPropertyChangedFor(nameof(WalletFooterChipsVisibility))]
    public partial SnWalletPocket? SelectedPocket { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TransactionsTabVisibility))]
    [NotifyPropertyChangedFor(nameof(FundsTabVisibility))]
    [NotifyPropertyChangedFor(nameof(OrdersTabVisibility))]
    public partial int MainTabIndex { get; set; }

    [ObservableProperty]
    public partial int TransactionFilterIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PurchaseOrdersVisibility))]
    [NotifyPropertyChangedFor(nameof(InvoicesVisibility))]
    public partial int OrdersModeIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BalanceEyeGlyph))]
    [NotifyPropertyChangedFor(nameof(BalanceEyeToolTip))]
    [NotifyPropertyChangedFor(nameof(ExpandAmountMenuVisibility))]
    [NotifyPropertyChangedFor(nameof(HeldBadgeVisibility))]
    [NotifyPropertyChangedFor(nameof(WalletFooterChipsVisibility))]
    [NotifyPropertyChangedFor(nameof(TotalSummaryVisibility))]
    public partial bool IsBalanceVisible { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandAmountMenuText))]
    public partial bool IsFullAmountVisible { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusVisibility))]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TitleText { get; set; } = "钱包";

    [ObservableProperty]
    public partial string WalletPillGlyph { get; set; } = "\uE8C7";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WalletKindVisibility))]
    public partial string WalletKindText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string BalanceText { get; set; } = "0.00";

    [ObservableProperty]
    public partial string CurrencyText { get; set; } = "Bits";

    [ObservableProperty]
    public partial string CurrencyGlyph { get; set; } = "\uE74E";

    [ObservableProperty]
    public partial string TotalBalanceText { get; set; } = "0.00";

    [ObservableProperty]
    public partial string HeldBalanceText { get; set; } = "0.00";

    [ObservableProperty]
    public partial string HeldBadgeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PublicIdText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PublicIdButtonText { get; set; } = "启用钱包 ID";

    [ObservableProperty]
    public partial string IncomeText { get; set; } = "0.00 Bits";

    [ObservableProperty]
    public partial string OutgoingText { get; set; } = "0.00 Bits";

    [ObservableProperty]
    public partial string StatsCountText { get; set; } = "—";

    [ObservableProperty]
    public partial string StatsPeriodText { get; set; } = $"近 {StatsPeriodDays} 天";

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool HasActionMessage => !string.IsNullOrWhiteSpace(ActionMessage);

    public bool HasWallet => SelectedWallet is not null;

    public bool ShowHeaderBusy => IsBusy || IsMutating;

    public bool CanRefresh => !IsBusy;

    public Visibility HeaderBusyVisibility => ShowHeaderBusy ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StatusVisibility => string.IsNullOrWhiteSpace(StatusText) ? Visibility.Collapsed : Visibility.Visible;

    public Visibility WalletKindVisibility => string.IsNullOrWhiteSpace(WalletKindText) ? Visibility.Collapsed : Visibility.Visible;

    public Visibility TotalSummaryVisibility => IsBalanceVisible ? Visibility.Visible : Visibility.Collapsed;

    public string BalanceEyeGlyph => IsBalanceVisible ? "\uE7B3" : "\uED1A";

    public string BalanceEyeToolTip => IsBalanceVisible ? "隐藏余额" : "显示余额";

    public string ExpandAmountMenuText => IsFullAmountVisible ? "折叠显示" : "展开显示";

    public Visibility ExpandAmountMenuVisibility => IsBalanceVisible ? Visibility.Visible : Visibility.Collapsed;

    public Visibility WalletContentVisibility => HasWallet ? Visibility.Visible : Visibility.Collapsed;

    public Visibility NoWalletVisibility => HasWallet || IsBusy ? Visibility.Collapsed : Visibility.Visible;

    public Visibility SetDefaultVisibility => SelectedWallet is { IsPrimary: false, RealmId: null }
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility CopyPublicIdVisibility => !string.IsNullOrWhiteSpace(SelectedWallet?.PublicId)
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility PublicIdPillVisibility => !string.IsNullOrWhiteSpace(SelectedWallet?.PublicId)
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility HeldBadgeVisibility => IsBalanceVisible && SelectedPocket is { HeldAmount: > 0 }
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility WalletFooterChipsVisibility
        => PublicIdPillVisibility == Visibility.Visible || HeldBadgeVisibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;

    public Visibility StatsErrorVisibility => HasStatsError ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StatsCardsVisibility => HasStatsError ? Visibility.Collapsed : Visibility.Visible;

    public Visibility TransactionsTabVisibility => MainTabIndex == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility FundsTabVisibility => MainTabIndex == 1 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility OrdersTabVisibility => MainTabIndex == 2 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility PurchaseOrdersVisibility => OrdersModeIndex == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility InvoicesVisibility => OrdersModeIndex == 1 ? Visibility.Visible : Visibility.Collapsed;

    public bool IsTransactionsEmpty => HasWallet && !IsBusy && !HasError && Transactions.Count == 0;

    public Visibility TransactionsEmptyVisibility => IsTransactionsEmpty ? Visibility.Visible : Visibility.Collapsed;

    public Visibility LoadMoreVisibility => _hasMore && HasWallet ? Visibility.Visible : Visibility.Collapsed;

    public bool IsFundsEmpty => HasWallet && !IsLoadingFunds && Funds.Count == 0;

    public Visibility FundsEmptyVisibility => IsFundsEmpty ? Visibility.Visible : Visibility.Collapsed;

    public Visibility LoadMoreFundsVisibility => _hasMoreFunds && HasWallet ? Visibility.Visible : Visibility.Collapsed;

    public bool IsOrdersEmpty => HasWallet && !IsLoadingOrders && Orders.Count == 0;

    public Visibility OrdersEmptyVisibility => IsOrdersEmpty ? Visibility.Visible : Visibility.Collapsed;

    public Visibility LoadMoreOrdersVisibility => _hasMoreOrders && HasWallet ? Visibility.Visible : Visibility.Collapsed;

    public bool IsInvoicesEmpty => HasWallet && !IsLoadingInvoices && Invoices.Count == 0;

    public Visibility InvoicesEmptyVisibility => IsInvoicesEmpty ? Visibility.Visible : Visibility.Collapsed;

    public Visibility LoadMoreInvoicesVisibility => _hasMoreInvoices && HasWallet ? Visibility.Visible : Visibility.Collapsed;

    public string? InvoiceStatusFilter => _invoiceStatusFilter;

    public void AttachRealtime()
    {
        if (_isRealtimeAttached || _webSocket is null)
        {
            return;
        }

        _webSocket.PacketReceived += OnWebSocketPacketReceived;
        _isRealtimeAttached = true;
    }

    public void DetachRealtime()
    {
        if (!_isRealtimeAttached || _webSocket is null)
        {
            return;
        }

        _webSocket.PacketReceived -= OnWebSocketPacketReceived;
        _isRealtimeAttached = false;
        _pendingRealtimeRefresh = false;
    }

    partial void OnTransactionFilterIndexChanged(int value)
    {
        _direction = ResolveDirectionForFilter(value);
    }

    private static string? ResolveDirectionForFilter(int filterIndex) => filterIndex switch
    {
        1 => "income",
        2 => "outcome",
        _ => null,
    };

    private void TriggerPendingRealtimeRefreshIfIdle()
    {
        if (!_pendingRealtimeRefresh || IsBusy || IsMutating || !_isRealtimeAttached)
        {
            return;
        }

        _pendingRealtimeRefresh = false;
        _ = LoadAsync();
    }

    [RelayCommand]
    private void ToggleBalanceVisibility()
    {
        IsBalanceVisible = !IsBalanceVisible;
        ApplyPocket(SelectedPocket);
    }

    [RelayCommand]
    private void ToggleFullAmount()
    {
        IsFullAmountVisible = !IsFullAmountVisible;
        ApplyPocket(SelectedPocket);
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        _pendingRealtimeRefresh = false;
        _direction = ResolveDirectionForFilter(TransactionFilterIndex);
        var preferredWalletId = SelectedWallet?.Id ?? _walletId;

        try
        {
            IsBusy = true;
            ErrorMessage = null;

            var wallets = await _api.GetWalletsAsync();
            if (version != _loadVersion)
            {
                return;
            }

            Wallets.Clear();
            foreach (var wallet in wallets.DistinctBy(static w => w.Id))
            {
                Wallets.Add(wallet);
            }

            var selected = preferredWalletId is { } walletId
                ? Wallets.FirstOrDefault(w => w.Id == walletId)
                : null;
            selected ??= Wallets.FirstOrDefault(static w => w.IsPrimary) ?? Wallets.FirstOrDefault();

            if (selected is null)
            {
                ResetWalletState();
                return;
            }

            ApplyWallet(selected, keepPocketCurrency: true);
            await LoadSelectedWalletDataAsync(version);

            if (version != _loadVersion)
            {
                return;
            }

            if (MainTabIndex == 1)
            {
                await LoadFundsCoreAsync(force: true);
            }
            else if (MainTabIndex == 2)
            {
                if (OrdersModeIndex == 0)
                {
                    await LoadOrdersCoreAsync(force: true);
                }
                else
                {
                    await LoadInvoicesCoreAsync(force: true);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SetError(ex, "无法加载钱包，请稍后重试。");
            StatusText = "加载失败";
        }
        finally
        {
            if (version == _loadVersion)
            {
                IsBusy = false;
                RaiseListStateChanged();
                TriggerPendingRealtimeRefreshIfIdle();
            }
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task RetryStatsAsync()
    {
        if (_walletId is null || SelectedPocket?.Currency is not { Length: > 0 } currency)
        {
            return;
        }

        await LoadStatsForCurrencyAsync(_walletId.Value, currency, _loadVersion);
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadMoreAsync()
    {
        if (_walletId is null || IsLoadingMore || IsBusy || !_hasMore)
        {
            return;
        }

        var version = _loadVersion;
        var walletId = _walletId.Value;
        var offset = _offset;
        var direction = _direction;
        try
        {
            IsLoadingMore = true;
            ErrorMessage = null;
            var page = await _api.GetTransactionsAsync(walletId, offset, PageSize, direction);
            if (!ViewModelRaceOwnership.OwnsWalletPage(
                    version,
                    _loadVersion,
                    walletId,
                    _walletId,
                    offset,
                    _offset,
                    direction,
                    _direction))
            {
                return;
            }

            AppendTransactions(page, walletId);
            _offset += page.Count;
            _hasMore = page.Count >= PageSize && _rawTransactions.Count < MaxListItems;
            UpdateStatus();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ViewModelRaceOwnership.OwnsWalletPage(
                    version,
                    _loadVersion,
                    walletId,
                    _walletId,
                    offset,
                    _offset,
                    direction,
                    _direction))
            {
                SetError(ex, "无法加载更多交易记录。");
            }
        }
        finally
        {
            IsLoadingMore = false;
            RaiseListStateChanged();
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadMoreFundsAsync()
    {
        if (IsLoadingMoreFunds || IsLoadingFunds || !_hasMoreFunds)
        {
            return;
        }

        var version = _fundsVersion;
        var offset = _fundsOffset;
        try
        {
            IsLoadingMoreFunds = true;
            ErrorMessage = null;
            var page = await _api.GetWalletFundsAsync(offset, PageSize);
            if (!ViewModelRaceOwnership.OwnsWalletCursorPage(version, _fundsVersion, offset, _fundsOffset))
            {
                return;
            }

            foreach (var fund in page.Take(Math.Max(0, MaxListItems - Funds.Count)))
            {
                Funds.Add(new WalletFundItemViewModel(fund));
            }

            _fundsOffset += page.Count;
            _hasMoreFunds = page.Count >= PageSize && Funds.Count < MaxListItems;
            UpdateStatus();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ViewModelRaceOwnership.OwnsWalletCursorPage(version, _fundsVersion, offset, _fundsOffset))
            {
                SetError(ex, "无法加载更多支票。");
            }
        }
        finally
        {
            IsLoadingMoreFunds = false;
            RaiseListStateChanged();
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadMoreOrdersAsync()
    {
        if (IsLoadingMoreOrders || IsLoadingOrders || !_hasMoreOrders)
        {
            return;
        }

        var version = _ordersVersion;
        var offset = _ordersOffset;
        try
        {
            IsLoadingMoreOrders = true;
            ErrorMessage = null;
            var page = await _api.GetMyWalletOrdersAsync(offset, PageSize);
            if (!ViewModelRaceOwnership.OwnsWalletCursorPage(version, _ordersVersion, offset, _ordersOffset))
            {
                return;
            }

            foreach (var order in page.Take(Math.Max(0, MaxListItems - Orders.Count)))
            {
                Orders.Add(new WalletOrderItemViewModel(order));
            }

            _ordersOffset += page.Count;
            _hasMoreOrders = page.Count >= PageSize && Orders.Count < MaxListItems;
            UpdateStatus();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ViewModelRaceOwnership.OwnsWalletCursorPage(version, _ordersVersion, offset, _ordersOffset))
            {
                SetError(ex, "无法加载更多订单。");
            }
        }
        finally
        {
            IsLoadingMoreOrders = false;
            RaiseListStateChanged();
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadMoreInvoicesAsync()
    {
        if (IsLoadingMoreInvoices || IsLoadingInvoices || !_hasMoreInvoices)
        {
            return;
        }

        var version = _invoicesVersion;
        var offset = _invoicesOffset;
        var filter = _invoiceStatusFilter;
        try
        {
            IsLoadingMoreInvoices = true;
            ErrorMessage = null;
            var page = await _api.GetMyWalletInvoicesAsync(offset, PageSize, filter);
            if (!ViewModelRaceOwnership.OwnsWalletCursorPage(
                    version,
                    _invoicesVersion,
                    offset,
                    _invoicesOffset,
                    filter,
                    _invoiceStatusFilter))
            {
                return;
            }

            foreach (var invoice in page.Take(Math.Max(0, MaxListItems - Invoices.Count)))
            {
                Invoices.Add(new WalletInvoiceItemViewModel(invoice));
            }

            _invoicesOffset += page.Count;
            _hasMoreInvoices = page.Count >= PageSize && Invoices.Count < MaxListItems;
            UpdateStatus();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ViewModelRaceOwnership.OwnsWalletCursorPage(
                    version,
                    _invoicesVersion,
                    offset,
                    _invoicesOffset,
                    filter,
                    _invoiceStatusFilter))
            {
                SetError(ex, "无法加载更多账单。");
            }
        }
        finally
        {
            IsLoadingMoreInvoices = false;
            RaiseListStateChanged();
        }
    }

    public async Task SetMainTabAsync(int tabIndex)
    {
        tabIndex = Math.Clamp(tabIndex, 0, 2);
        MainTabIndex = tabIndex;
        if (tabIndex == 1 && !_fundsLoaded)
        {
            await LoadFundsCoreAsync(force: true);
        }
        else if (tabIndex == 2)
        {
            if (OrdersModeIndex == 0 && !_ordersLoaded)
            {
                await LoadOrdersCoreAsync(force: true);
            }
            else if (OrdersModeIndex == 1 && !_invoicesLoaded)
            {
                await LoadInvoicesCoreAsync(force: true);
            }
        }

        UpdateStatus();
        RaiseListStateChanged();
    }

    public async Task SetOrdersModeAsync(int modeIndex)
    {
        modeIndex = Math.Clamp(modeIndex, 0, 1);
        OrdersModeIndex = modeIndex;
        if (modeIndex == 0 && !_ordersLoaded)
        {
            await LoadOrdersCoreAsync(force: true);
        }
        else if (modeIndex == 1 && !_invoicesLoaded)
        {
            await LoadInvoicesCoreAsync(force: true);
        }

        UpdateStatus();
        RaiseListStateChanged();
    }

    public async Task SetInvoiceStatusFilterAsync(string? status)
    {
        var normalized = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToLowerInvariant();
        if (string.Equals(_invoiceStatusFilter, normalized, StringComparison.Ordinal) && _invoicesLoaded)
        {
            return;
        }

        _invoiceStatusFilter = normalized;
        OnPropertyChanged(nameof(InvoiceStatusFilter));
        await LoadInvoicesCoreAsync(force: true);
    }

    public async Task SelectWalletAsync(SnWallet wallet)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        if (_walletId == wallet.Id && SelectedWallet?.Id == wallet.Id)
        {
            return;
        }

        var version = ++_loadVersion;
        try
        {
            IsBusy = true;
            ErrorMessage = null;
            ApplyWallet(wallet, keepPocketCurrency: true);
            await LoadSelectedWalletDataAsync(version);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SetError(ex, "无法切换钱包。");
            StatusText = "加载失败";
        }
        finally
        {
            if (version == _loadVersion)
            {
                IsBusy = false;
                RaiseListStateChanged();
                TriggerPendingRealtimeRefreshIfIdle();
            }
        }
    }

    public async Task SelectPocketAsync(SnWalletPocket pocket)
    {
        ArgumentNullException.ThrowIfNull(pocket);
        if (string.Equals(SelectedPocket?.Currency, pocket.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _selectedCurrencyCode = string.IsNullOrWhiteSpace(pocket.Currency) ? "points" : pocket.Currency.Trim();
        SelectedPocket = pocket;
        ApplyPocket(pocket);
        if (_walletId is null)
        {
            return;
        }

        await LoadStatsForCurrencyAsync(_walletId.Value, _selectedCurrencyCode, _loadVersion);
    }

    public async Task SetTransactionFilterAsync(int filterIndex)
    {
        filterIndex = Math.Clamp(filterIndex, 0, 2);
        if (TransactionFilterIndex == filterIndex && Transactions.Count > 0)
        {
            return;
        }

        TransactionFilterIndex = filterIndex;
        _direction = ResolveDirectionForFilter(filterIndex);

        if (_walletId is null)
        {
            return;
        }

        var version = ++_loadVersion;
        try
        {
            IsBusy = true;
            ErrorMessage = null;
            await LoadTransactionsAsync(_walletId.Value, version);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SetError(ex, "无法筛选交易记录。");
        }
        finally
        {
            if (version == _loadVersion)
            {
                IsBusy = false;
                RaiseListStateChanged();
                TriggerPendingRealtimeRefreshIfIdle();
            }
        }
    }

    public async Task<List<SnRealm>> GetJoinedRealmsAsync()
    {
        try
        {
            return await _api.GetMyRealmsAsync();
        }
        catch
        {
            return [];
        }
    }

    public async Task<WalletPinStatusResponse> GetPinStatusAsync()
    {
        try
        {
            return await _api.GetWalletPinStatusAsync();
        }
        catch
        {
            // Fail closed on network/status lookup failure so PIN protection is preserved.
            return new WalletPinStatusResponse { HasPin = true, ValidationRequired = true };
        }
    }

    public async Task<List<SnAccount>> SearchAccountsForPickerAsync(string? query)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(query))
            {
                return await _api.SearchAccountsAsync(query.Trim().TrimStart('@'), 15);
            }

            var closeFriends = await _api.GetCloseFriendsAsync();
            if (closeFriends.Count > 0)
            {
                return closeFriends;
            }

            var rels = await _api.GetRelationshipsAsync(0, 20);
            var myId = CurrentAccountId;
            return rels
                .Select(r => r.Related is not null && r.Related.Id != myId ? r.Related : r.Account)
                .Where(a => a is not null && a.Id != myId)
                .Cast<SnAccount>()
                .DistinctBy(static a => a.Id)
                .Take(20)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public async Task<bool> CreateWalletAsync(string? name, Guid? realmId = null)
    {
        try
        {
            IsMutating = true;
            ErrorMessage = null;
            var created = await _api.CreateWalletAsync(new CreateWalletRequest
            {
                Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
                RealmId = realmId,
            });
            SelectedWallet = created;
            _walletId = created.Id;
            var msg = realmId.HasValue ? "领域钱包创建成功。" : "钱包已创建。";
            await LoadAsync();
            ActionMessage = msg;
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            SetError(ex, "创建钱包失败。");
            return false;
        }
        finally
        {
            IsMutating = false;
            TriggerPendingRealtimeRefreshIfIdle();
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task SetDefaultAsync()
    {
        if (_walletId is null || SelectedWallet is null || SelectedWallet.IsPrimary || SelectedWallet.RealmId is not null)
        {
            return;
        }

        await SetDefaultWalletByIdAsync(_walletId.Value);
    }

    public async Task SetDefaultWalletByIdAsync(Guid walletId)
    {
        try
        {
            IsMutating = true;
            ErrorMessage = null;
            await _api.SetDefaultWalletAsync(walletId);
            await LoadAsync();
            ActionMessage = "已设为默认钱包。";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SetError(ex, "设置默认钱包失败。");
        }
        finally
        {
            IsMutating = false;
            TriggerPendingRealtimeRefreshIfIdle();
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task TogglePublicIdAsync()
    {
        if (_walletId is null || SelectedWallet is null)
        {
            return;
        }

        var enable = string.IsNullOrWhiteSpace(SelectedWallet.PublicId);
        await SetPublicIdForWalletAsync(_walletId.Value, enable);
    }

    public async Task SetPublicIdForWalletAsync(Guid walletId, bool enable)
    {
        try
        {
            IsMutating = true;
            ErrorMessage = null;
            var updated = await _api.SetWalletPublicIdEnabledAsync(walletId, enable);
            ReplaceWallet(updated);
            if (_walletId == walletId)
            {
                ApplyWallet(updated, keepPocketCurrency: true);
            }

            ActionMessage = enable ? "钱包 ID 已启用。" : "钱包 ID 已禁用。";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SetError(ex, enable ? "启用钱包 ID 失败。" : "禁用钱包 ID 失败。");
        }
        finally
        {
            IsMutating = false;
            TriggerPendingRealtimeRefreshIfIdle();
        }
    }

    public async Task<bool> TransferAsync(
        decimal amount,
        string currency,
        string recipient,
        bool usePublicId,
        string? pinCode,
        string? remark,
        bool freeze,
        bool requireConfirmation,
        Guid? resolvedPayeeAccountId = null,
        Guid? transferRequestId = null)
    {
        if (_walletId is null)
        {
            ErrorMessage = "请先选择付款钱包。";
            return false;
        }

        try
        {
            IsMutating = true;
            ErrorMessage = null;

            Guid? payeeAccountId = resolvedPayeeAccountId;
            string? payeePublicId = null;
            if (usePublicId)
            {
                payeePublicId = recipient.Trim().ToUpperInvariant();
                payeeAccountId = null;
            }
            else if (payeeAccountId is null)
            {
                var accountName = recipient.Trim().TrimStart('@');
                var account = await _api.GetAccountByNameAsync(accountName);
                payeeAccountId = account.Id;
            }

            await _api.TransferWalletAsync(new WalletTransferRequest
            {
                Amount = amount,
                Currency = currency,
                PinCode = string.IsNullOrWhiteSpace(pinCode) ? null : pinCode.Trim(),
                TransferRequestId = transferRequestId,
                PayerWalletId = _walletId,
                PayeeAccountId = payeeAccountId,
                PayeePublicId = payeePublicId,
                Remark = string.IsNullOrWhiteSpace(remark) ? null : remark.Trim(),
                Freeze = freeze,
                RequireConfirmation = requireConfirmation,
            });

            await LoadAsync();
            ActionMessage = requireConfirmation
                ? "转账已创建，正在等待收款方确认。"
                : freeze
                    ? "转账已创建，资金将在冻结期（24 小时）结束后到账。"
                    : "转账成功创建！";
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            SetError(ex, "转账失败，请检查收款方、余额与 PIN 码。");
            return false;
        }
        finally
        {
            IsMutating = false;
            TriggerPendingRealtimeRefreshIfIdle();
        }
    }

    public Task<WalletTransferRequestData> CreateTransferRequestAsync(
        decimal amount,
        string currency,
        string? remark,
        int expirationHours = 24,
        bool freeze = false,
        bool requireConfirmation = false)
        => _api.CreateWalletTransferRequestAsync(new CreateWalletTransferRequestBody
        {
            Amount = amount,
            Currency = currency,
            WalletId = _walletId,
            Remark = string.IsNullOrWhiteSpace(remark) ? null : remark.Trim(),
            ExpirationHours = Math.Clamp(expirationHours, 1, 720),
            Freeze = freeze,
            RequireConfirmation = requireConfirmation,
        });

    public Task<WalletTransferRequestData> GetTransferRequestAsync(Guid requestId)
        => _api.GetWalletTransferRequestAsync(requestId);

    public async Task<List<SnWalletExchangeOption>> GetExchangeOptionsAsync()
        => await _api.GetWalletExchangeOptionsAsync();

    public async Task<bool> ExchangeCurrencyAsync(decimal amount, SnWalletExchangeOption option)
    {
        ArgumentNullException.ThrowIfNull(option);
        if (_walletId is null)
        {
            ErrorMessage = "请先选择钱包。";
            return false;
        }

        try
        {
            IsMutating = true;
            ErrorMessage = null;
            var result = await _api.ExchangeWalletCurrencyAsync(new WalletExchangeRequest
            {
                Amount = amount,
                Currency = option.SourceCurrency,
                WalletId = _walletId,
            });

            var srcShort = WalletFormatting.CurrencyShortName(result.SourceCurrency);
            var dstShort = WalletFormatting.CurrencyShortName(result.TargetCurrency);
            var msg = $"已将 {WalletFormatting.FormatExchangeAmount(result.SourceAmount)} {srcShort} 兑换为 {WalletFormatting.FormatExchangeAmount(result.TargetAmount)} {dstShort}。";
            await LoadAsync();
            ActionMessage = msg;
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            SetError(ex, "兑换失败，请检查可用余额后重试。");
            return false;
        }
        finally
        {
            IsMutating = false;
            TriggerPendingRealtimeRefreshIfIdle();
        }
    }

    public async Task<bool> CreateFundAsync(
        CreateWalletFundRequest request,
        Func<SnWalletOrder, Task<string?>>? resolveOrderPinAsync = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_walletId is null)
        {
            ErrorMessage = "请先选择付款钱包。";
            return false;
        }

        request.PayerWalletId ??= _walletId;
        var createdOnServer = false;
        try
        {
            IsMutating = true;
            ErrorMessage = null;
            var fund = await _api.CreateWalletFundAsync(request);
            createdOnServer = true;

            // Original Solian flow: if fund.status != 0, create order and pay via Solarpay.
            if (fund.Status != 0)
            {
                var order = await _api.CreateWalletFundOrderAsync(fund.Id);
                var pinToPay = request.PinCode;
                if (resolveOrderPinAsync is not null && string.IsNullOrWhiteSpace(pinToPay))
                {
                    pinToPay = await resolveOrderPinAsync(order);
                    if (pinToPay == "__CANCEL__")
                    {
                        _fundsLoaded = false;
                        _ordersLoaded = false;
                        await LoadAsync();
                        ActionMessage = "支票订单已生成，可在“订单”页继续完成支付。";
                        return false;
                    }
                }

                await _api.PayWalletOrderAsync(order.Id, new PayWalletOrderRequest
                {
                    PinCode = string.IsNullOrWhiteSpace(pinToPay) ? null : pinToPay,
                    PayerWalletId = order.PayerWalletId ?? _walletId,
                });
            }

            _fundsLoaded = false;
            _ordersLoaded = false;
            await LoadAsync();
            ActionMessage = "支票创建成功！";
            return true;
        }
        catch (Exception ex)
        {
            if (createdOnServer)
            {
                _fundsLoaded = false;
                _ordersLoaded = false;
                try
                {
                    await LoadAsync();
                }
                catch
                {
                    // Best-effort refresh so held funds and the created order/cheque are visible.
                }

                SetError(ex, "支票已创建，但自动完成支付未成功；请在“我的支票”或“订单与账单”中查看并继续支付，请勿重复创建。");
            }
            else if (ex is not OperationCanceledException)
            {
                SetError(ex, "创建支票失败。");
            }

            return false;
        }
        finally
        {
            IsMutating = false;
            TriggerPendingRealtimeRefreshIfIdle();
        }
    }

    public Task<SnWalletFund> GetFundDetailAsync(Guid fundId)
        => _api.GetWalletFundAsync(fundId);

    public async Task<bool> ClaimFundAsync(Guid fundId)
    {
        try
        {
            IsMutating = true;
            ErrorMessage = null;
            await _api.ReceiveWalletFundAsync(fundId);
            _fundsLoaded = false;
            await LoadAsync();
            ActionMessage = "支票领取成功！";
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            SetError(ex, "领取支票失败。");
            return false;
        }
        finally
        {
            IsMutating = false;
            TriggerPendingRealtimeRefreshIfIdle();
        }
    }

    public async Task<bool> ContributeToFundAsync(Guid fundId, decimal amount)
    {
        try
        {
            IsMutating = true;
            ErrorMessage = null;
            await _api.ContributeWalletFundAsync(fundId, amount);
            _fundsLoaded = false;
            await LoadAsync();
            ActionMessage = "支票捐款成功！";
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            SetError(ex, "支票捐款失败。");
            return false;
        }
        finally
        {
            IsMutating = false;
            TriggerPendingRealtimeRefreshIfIdle();
        }
    }

    public async Task<bool> DeleteFundAsync(Guid fundId)
    {
        try
        {
            IsMutating = true;
            ErrorMessage = null;
            await _api.DeleteWalletFundAsync(fundId);
            _fundsLoaded = false;
            await LoadAsync();
            ActionMessage = "支票已删除。";
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            SetError(ex, "删除支票失败。");
            return false;
        }
        finally
        {
            IsMutating = false;
            TriggerPendingRealtimeRefreshIfIdle();
        }
    }

    public Task<SnWalletOrder> GetOrderDetailAsync(Guid orderId)
        => _api.GetMyWalletOrderAsync(orderId);

    public async Task<bool> PayOrderAsync(Guid orderId, Guid? payerWalletId, string? pinCode)
    {
        try
        {
            IsMutating = true;
            ErrorMessage = null;
            await _api.PayWalletOrderAsync(orderId, new PayWalletOrderRequest
            {
                PayerWalletId = payerWalletId ?? _walletId,
                PinCode = string.IsNullOrWhiteSpace(pinCode) ? null : pinCode.Trim(),
            });
            _ordersLoaded = false;
            _fundsLoaded = false;
            await LoadAsync();
            ActionMessage = "付款成功！";
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            SetError(ex, "订单支付失败，请检查余额与 PIN 码。");
            return false;
        }
        finally
        {
            IsMutating = false;
            TriggerPendingRealtimeRefreshIfIdle();
        }
    }

    public Task<SnWalletInvoice> GetInvoiceDetailAsync(Guid invoiceId)
        => _api.GetMyWalletInvoiceAsync(invoiceId);

    public async Task<bool> PayInvoiceAsync(Guid invoiceId)
    {
        try
        {
            IsMutating = true;
            ErrorMessage = null;
            await _api.PayMyWalletInvoiceAsync(invoiceId);
            _invoicesLoaded = false;
            await LoadAsync();
            ActionMessage = "账单支付成功！";
            return true;
        }
        catch (SolarApiException ex) when (ex.StatusCode == HttpStatusCode.PaymentRequired)
        {
            ErrorMessage = "钱包余额不足，无法支付此账单。";
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            SetError(ex, "账单支付失败。");
            return false;
        }
        finally
        {
            IsMutating = false;
            TriggerPendingRealtimeRefreshIfIdle();
        }
    }

    public async Task<bool> RespondToTransactionAsync(Guid transactionId, bool accept)
    {
        try
        {
            IsMutating = true;
            ErrorMessage = null;
            if (accept)
            {
                await _api.ConfirmWalletTransactionAsync(transactionId);
            }
            else
            {
                await _api.RejectWalletTransactionAsync(transactionId);
            }

            await LoadAsync();
            ActionMessage = accept ? "交易已确认！" : "交易已拒绝并退款。";
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            SetError(ex, accept ? "确认交易失败。" : "拒绝交易失败。");
            return false;
        }
        finally
        {
            IsMutating = false;
            TriggerPendingRealtimeRefreshIfIdle();
        }
    }

    public IReadOnlyList<WalletSwitcherEntryViewModel> BuildWalletSwitcherEntries()
        => Wallets
            .Select(w => new WalletSwitcherEntryViewModel(
                w,
                _selectedCurrencyCode,
                IsBalanceVisible,
                w.Id == _walletId))
            .ToList();

    private async Task LoadSelectedWalletDataAsync(int version)
    {
        if (_walletId is null)
        {
            return;
        }

        await LoadTransactionsAsync(_walletId.Value, version);
        if (version != _loadVersion || SelectedPocket?.Currency is not { Length: > 0 } currency)
        {
            ResetStats();
            return;
        }

        await LoadStatsForCurrencyAsync(_walletId.Value, currency, version);
    }

    private async Task LoadStatsForCurrencyAsync(Guid walletId, string currency, int version)
    {
        var statsVersion = ++_statsVersion;
        bool OwnsStats() =>
            version == _loadVersion
            && statsVersion == _statsVersion
            && _walletId == walletId
            && string.Equals(_selectedCurrencyCode, currency, StringComparison.OrdinalIgnoreCase);

        try
        {
            HasStatsError = false;
            var stats = await _api.GetWalletStatsAsync(walletId, currency, StatsPeriodDays);
            if (OwnsStats())
            {
                ApplyStats(stats, currency);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (OwnsStats())
            {
                HasStatsError = true;
                ResetStats("统计暂不可用", currency);
            }
        }
    }

    private async Task LoadTransactionsAsync(Guid walletId, int version)
    {
        _rawTransactions.Clear();
        Transactions.Clear();
        _offset = 0;
        _hasMore = true;
        _direction = ResolveDirectionForFilter(TransactionFilterIndex);
        var requestedDirection = _direction;

        var page = await _api.GetTransactionsAsync(walletId, 0, PageSize, requestedDirection);
        if (version != _loadVersion
            || _walletId != walletId
            || !string.Equals(requestedDirection, _direction, StringComparison.Ordinal))
        {
            return;
        }

        AppendTransactions(page, walletId);
        _offset = page.Count;
        _hasMore = page.Count >= PageSize && _rawTransactions.Count < MaxListItems;
        UpdateStatus();
    }

    private async Task LoadFundsCoreAsync(bool force)
    {
        if (!force && _fundsLoaded)
        {
            return;
        }

        var version = ++_fundsVersion;
        try
        {
            IsLoadingFunds = true;
            Funds.Clear();
            _fundsOffset = 0;
            _hasMoreFunds = false;

            var page = await _api.GetWalletFundsAsync(0, PageSize);
            if (version != _fundsVersion)
            {
                return;
            }

            foreach (var fund in page.Take(MaxListItems))
            {
                Funds.Add(new WalletFundItemViewModel(fund));
            }

            _fundsOffset = page.Count;
            _hasMoreFunds = page.Count >= PageSize && Funds.Count < MaxListItems;
            _fundsLoaded = true;
            UpdateStatus();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (version == _fundsVersion)
            {
                SetError(ex, "无法加载我的支票。");
            }
        }
        finally
        {
            if (version == _fundsVersion)
            {
                IsLoadingFunds = false;
                RaiseListStateChanged();
            }
        }
    }

    private async Task LoadOrdersCoreAsync(bool force)
    {
        if (!force && _ordersLoaded)
        {
            return;
        }

        var version = ++_ordersVersion;
        try
        {
            IsLoadingOrders = true;
            Orders.Clear();
            _ordersOffset = 0;
            _hasMoreOrders = false;

            var page = await _api.GetMyWalletOrdersAsync(0, PageSize);
            if (version != _ordersVersion)
            {
                return;
            }

            foreach (var order in page.Take(MaxListItems))
            {
                Orders.Add(new WalletOrderItemViewModel(order));
            }

            _ordersOffset = page.Count;
            _hasMoreOrders = page.Count >= PageSize && Orders.Count < MaxListItems;
            _ordersLoaded = true;
            UpdateStatus();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (version == _ordersVersion)
            {
                SetError(ex, "无法加载订单列表。");
            }
        }
        finally
        {
            if (version == _ordersVersion)
            {
                IsLoadingOrders = false;
                RaiseListStateChanged();
            }
        }
    }

    private async Task LoadInvoicesCoreAsync(bool force)
    {
        if (!force && _invoicesLoaded)
        {
            return;
        }

        var version = ++_invoicesVersion;
        var filter = _invoiceStatusFilter;
        try
        {
            IsLoadingInvoices = true;
            Invoices.Clear();
            _invoicesOffset = 0;
            _hasMoreInvoices = false;

            var page = await _api.GetMyWalletInvoicesAsync(0, PageSize, filter);
            if (version != _invoicesVersion || !string.Equals(filter, _invoiceStatusFilter, StringComparison.Ordinal))
            {
                return;
            }

            foreach (var invoice in page.Take(MaxListItems))
            {
                Invoices.Add(new WalletInvoiceItemViewModel(invoice));
            }

            _invoicesOffset = page.Count;
            _hasMoreInvoices = page.Count >= PageSize && Invoices.Count < MaxListItems;
            _invoicesLoaded = true;
            UpdateStatus();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (version == _invoicesVersion)
            {
                SetError(ex, "无法加载账单列表。");
            }
        }
        finally
        {
            if (version == _invoicesVersion)
            {
                IsLoadingInvoices = false;
                RaiseListStateChanged();
            }
        }
    }

    private void ApplyWallet(SnWallet wallet, bool keepPocketCurrency = false)
    {
        var preferredCurrency = keepPocketCurrency && !string.IsNullOrWhiteSpace(_selectedCurrencyCode)
            ? _selectedCurrencyCode
            : "points";

        _walletId = wallet.Id;
        SelectedWallet = wallet;
        TitleText = wallet.PillTitle;
        WalletPillGlyph = wallet.RealmId is not null
            ? "\uE902"
            : wallet.IsPrimary
                ? "\uE734"
                : "\uE8C7";
        WalletKindText = wallet.RealmId is not null
            ? "领域钱包"
            : wallet.IsPrimary
                ? "默认钱包"
                : "个人钱包";
        PublicIdText = wallet.PublicId ?? string.Empty;
        PublicIdButtonText = string.IsNullOrWhiteSpace(wallet.PublicId) ? "启用钱包 ID" : "禁用钱包 ID";

        var mergedCurrencies = new List<string>();
        foreach (var def in WalletFormatting.DefaultCurrencies)
        {
            mergedCurrencies.Add(def);
        }

        foreach (var pocket in wallet.Pockets)
        {
            if (!string.IsNullOrWhiteSpace(pocket.Currency)
                && !mergedCurrencies.Any(c => string.Equals(c, pocket.Currency, StringComparison.OrdinalIgnoreCase)))
            {
                mergedCurrencies.Add(pocket.Currency.Trim());
            }
        }

        Pockets.Clear();
        foreach (var currency in mergedCurrencies)
        {
            var existing = wallet.Pockets.FirstOrDefault(
                p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
            Pockets.Add(existing ?? new SnWalletPocket
            {
                Id = Guid.Empty,
                WalletId = wallet.Id,
                Currency = currency,
                Amount = 0m,
                HeldAmount = 0m,
            });
        }

        var pocketToSelect = Pockets.FirstOrDefault(
                p => string.Equals(p.Currency, preferredCurrency, StringComparison.OrdinalIgnoreCase))
            ?? Pockets.FirstOrDefault();

        if (pocketToSelect?.Currency is { Length: > 0 } selectedCode)
        {
            _selectedCurrencyCode = selectedCode;
        }

        SelectedPocket = pocketToSelect;
        ApplyPocket(pocketToSelect);
        OnPropertyChanged(nameof(SetDefaultVisibility));
        OnPropertyChanged(nameof(CopyPublicIdVisibility));
        OnPropertyChanged(nameof(PublicIdPillVisibility));
        OnPropertyChanged(nameof(WalletFooterChipsVisibility));
    }

    private void ApplyPocket(SnWalletPocket? pocket)
    {
        if (pocket is null)
        {
            BalanceText = IsBalanceVisible ? "0.00" : "••••••";
            CurrencyText = "Bits";
            CurrencyGlyph = "\uE74E";
            TotalBalanceText = "0.00";
            HeldBalanceText = "0.00";
            HeldBadgeText = string.Empty;
            OnPropertyChanged(nameof(HeldBadgeVisibility));
            OnPropertyChanged(nameof(WalletFooterChipsVisibility));
            return;
        }

        // Match original WalletScreen: hero displays pocket.amount (or available), with held pill below when held > 0.
        BalanceText = WalletFormatting.FormatDisplayBalance(pocket.AvailableAmount, IsBalanceVisible, IsFullAmountVisible);
        CurrencyText = pocket.CurrencyShort;
        CurrencyGlyph = pocket.CurrencyGlyph;
        TotalBalanceText = $"{WalletFormatting.FormatFullAmount(pocket.Amount)} {pocket.CurrencyShort}";
        HeldBalanceText = $"{WalletFormatting.FormatFullAmount(pocket.HeldAmount)} {pocket.CurrencyShort}";
        HeldBadgeText = pocket.HeldAmount > 0
            ? $"冻结中: {WalletFormatting.FormatAmountWithSuffix(pocket.HeldAmount)} {pocket.CurrencyShort}"
            : string.Empty;
        OnPropertyChanged(nameof(HeldBadgeVisibility));
        OnPropertyChanged(nameof(WalletFooterChipsVisibility));
    }

    private void ApplyStats(SnWalletStats stats, string? currency)
    {
        var shortName = WalletFormatting.CurrencyShortName(currency);
        IncomeText = $"{WalletFormatting.FormatAmountWithSuffix(stats.TotalIncome)} {shortName}";
        OutgoingText = $"{WalletFormatting.FormatAmountWithSuffix(Math.Abs(stats.TotalOutgoing))} {shortName}";
        StatsCountText = $"{stats.TotalTransactions:N0} 笔交易";
        StatsPeriodText = stats.PeriodBegin is { } begin && stats.PeriodEnd is { } end
            ? $"{begin.ToLocalTime():MM-dd} 至 {end.ToLocalTime():MM-dd}"
            : $"近 {StatsPeriodDays} 天";
    }

    private void ResetStats(string? periodText = null, string? currency = null)
    {
        var shortName = WalletFormatting.CurrencyShortName(currency ?? _selectedCurrencyCode);
        IncomeText = $"0.00 {shortName}";
        OutgoingText = $"0.00 {shortName}";
        StatsCountText = "—";
        StatsPeriodText = periodText ?? $"近 {StatsPeriodDays} 天";
    }

    private void ResetWalletState()
    {
        _walletId = null;
        SelectedWallet = null;
        SelectedPocket = null;
        Wallets.Clear();
        Pockets.Clear();
        _rawTransactions.Clear();
        Transactions.Clear();
        Funds.Clear();
        Orders.Clear();
        Invoices.Clear();
        _fundsLoaded = false;
        _ordersLoaded = false;
        _invoicesLoaded = false;
        TitleText = "钱包";
        WalletPillGlyph = "\uE8C7";
        WalletKindText = string.Empty;
        PublicIdText = string.Empty;
        BalanceText = "0.00";
        CurrencyText = "Bits";
        CurrencyGlyph = "\uE74E";
        TotalBalanceText = "0.00";
        HeldBalanceText = "0.00";
        HeldBadgeText = string.Empty;
        StatusText = "尚未创建钱包";
        _hasMore = false;
        _hasMoreFunds = false;
        _hasMoreOrders = false;
        _hasMoreInvoices = false;
        HasStatsError = false;
        ResetStats();
        RaiseListStateChanged();
    }

    private void ReplaceWallet(SnWallet wallet)
    {
        var index = Wallets.ToList().FindIndex(existing => existing.Id == wallet.Id);
        if (index >= 0)
        {
            Wallets[index] = wallet;
        }
    }

    private void AppendTransactions(IEnumerable<SnWalletTransaction> page, Guid walletId)
    {
        var startIndex = _rawTransactions.Count;
        var remaining = MaxListItems - startIndex;
        if (remaining <= 0)
        {
            return;
        }

        foreach (var tx in page.Take(remaining))
        {
            _rawTransactions.Add(tx);
        }

        var endIndex = _rawTransactions.Count;
        if (endIndex <= startIndex)
        {
            return;
        }

        if (startIndex == 0 || Transactions.Count != startIndex)
        {
            RebuildTransactionItems(walletId);
            return;
        }

        // Incremental page append: avoid Transactions.Clear() and avoid recreating existing items.
        // Map any date already present in [0..startIndex) to its first index so we update at most
        // that single existing day-header row if the newly loaded page straddles the same day.
        var existingDayHeaderIndex = new Dictionary<DateOnly, int>();
        for (var i = 0; i < startIndex; i++)
        {
            var date = GetTransactionLocalDate(_rawTransactions[i]);
            existingDayHeaderIndex.TryAdd(date, i);
        }

        var newSlice = new SnWalletTransaction[endIndex - startIndex];
        var touchedExistingDates = new HashSet<DateOnly>();
        for (var i = startIndex; i < endIndex; i++)
        {
            var tx = _rawTransactions[i];
            newSlice[i - startIndex] = tx;
            var date = GetTransactionLocalDate(tx);
            if (existingDayHeaderIndex.ContainsKey(date))
            {
                touchedExistingDates.Add(date);
            }
        }

        foreach (var touchedDate in touchedExistingDates)
        {
            var headerIdx = existingDayHeaderIndex[touchedDate];
            var allForDate = new List<SnWalletTransaction>();
            for (var i = 0; i < endIndex; i++)
            {
                if (GetTransactionLocalDate(_rawTransactions[i]) == touchedDate)
                {
                    allForDate.Add(_rawTransactions[i]);
                }
            }

            var updatedGroups = WalletFormatting.GroupTransactionsByDay(allForDate, walletId);
            updatedGroups.TryGetValue(0, out var updatedHeaderGroup);
            Transactions[headerIdx] = new WalletTransactionItemViewModel(
                _rawTransactions[headerIdx],
                walletId,
                updatedHeaderGroup);
        }

        var sliceDayGroups = WalletFormatting.GroupTransactionsByDay(newSlice, walletId);
        for (var i = 0; i < newSlice.Length; i++)
        {
            var tx = newSlice[i];
            var date = GetTransactionLocalDate(tx);
            TransactionDayGroup? dayGroup = null;
            if (!existingDayHeaderIndex.ContainsKey(date))
            {
                sliceDayGroups.TryGetValue(i, out dayGroup);
            }

            Transactions.Add(new WalletTransactionItemViewModel(tx, walletId, dayGroup));
        }
    }

    private static DateOnly GetTransactionLocalDate(SnWalletTransaction transaction)
    {
        var local = (transaction.CreatedAt ?? DateTimeOffset.MinValue).ToLocalTime();
        return DateOnly.FromDateTime(local.DateTime);
    }

    private void RebuildTransactionItems(Guid walletId)
    {
        var dayGroups = WalletFormatting.GroupTransactionsByDay(_rawTransactions, walletId);
        Transactions.Clear();
        for (var i = 0; i < _rawTransactions.Count; i++)
        {
            dayGroups.TryGetValue(i, out var dayGroup);
            Transactions.Add(new WalletTransactionItemViewModel(_rawTransactions[i], walletId, dayGroup));
        }
    }

    private void UpdateStatus()
    {
        if (MainTabIndex == 1)
        {
            StatusText = Funds.Count == 0 ? "暂无已创建支票" : $"已加载 {Funds.Count} 张支票";
            return;
        }

        if (MainTabIndex == 2)
        {
            StatusText = OrdersModeIndex == 0
                ? (Orders.Count == 0 ? "暂无订单" : $"已加载 {Orders.Count} 笔订单")
                : (Invoices.Count == 0 ? "暂无账单" : $"已加载 {Invoices.Count} 份账单");
            return;
        }

        var pendingCount = Transactions.Count(static transaction => transaction.CanRespond);
        var loaded = Transactions.Count >= MaxListItems
            ? $"最近 {MaxListItems} 笔 · 已达显示上限"
            : $"已加载 {Transactions.Count} 笔交易";
        StatusText = pendingCount > 0 ? $"{loaded} · {pendingCount} 笔待确认" : loaded;
    }

    private void OnWebSocketPacketReceived(object? sender, ChatWsPacket packet)
    {
        if (string.IsNullOrWhiteSpace(packet.Type)
            || !packet.Type.StartsWith("wallet.", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? notice = null;
        if (packet.Data is { ValueKind: JsonValueKind.Object } data)
        {
            var amount = data.TryGetProperty("amount", out var amtProp) && amtProp.TryGetDecimal(out var d) ? d : 0m;
            var currency = data.TryGetProperty("currency", out var curProp) && curProp.ValueKind == JsonValueKind.String
                ? WalletFormatting.CurrencyShortName(curProp.GetString())
                : CurrencyText;

            notice = packet.Type switch
            {
                "wallet.transaction.confirmed" when amount > 0
                    => $"交易已确认：{WalletFormatting.FormatAmountWithSuffix(amount)} {currency}",
                "wallet.transaction.refunded" when amount > 0
                    => $"收到退款：{WalletFormatting.FormatAmountWithSuffix(amount)} {currency}",
                "wallet.fund.contributed" when amount > 0
                    => $"收到 {WalletFormatting.FormatAmountWithSuffix(amount)} {currency} 的支票捐款！",
                "wallet.fund.completed"
                    => "筹款目标已达成！",
                _ => null,
            };
        }

        var dispatcher = App.DispatcherQueue;
        if (dispatcher is null)
        {
            return;
        }

        dispatcher.TryEnqueue(async () =>
        {
            if (!_isRealtimeAttached)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(notice))
            {
                ActionMessage = notice;
            }

            _fundsLoaded = false;
            _ordersLoaded = false;
            _invoicesLoaded = false;
            if (!IsBusy && !IsMutating)
            {
                await LoadAsync();
            }
            else
            {
                _pendingRealtimeRefresh = true;
            }
        });
    }

    private void SetError(Exception exception, string fallback)
    {
        ErrorMessage = exception is SolarApiException apiException && !string.IsNullOrWhiteSpace(apiException.Message)
            ? apiException.Message
            : fallback;
    }

    private void RaiseListStateChanged()
    {
        OnPropertyChanged(nameof(IsTransactionsEmpty));
        OnPropertyChanged(nameof(TransactionsEmptyVisibility));
        OnPropertyChanged(nameof(LoadMoreVisibility));
        OnPropertyChanged(nameof(IsFundsEmpty));
        OnPropertyChanged(nameof(FundsEmptyVisibility));
        OnPropertyChanged(nameof(LoadMoreFundsVisibility));
        OnPropertyChanged(nameof(IsOrdersEmpty));
        OnPropertyChanged(nameof(OrdersEmptyVisibility));
        OnPropertyChanged(nameof(LoadMoreOrdersVisibility));
        OnPropertyChanged(nameof(IsInvoicesEmpty));
        OnPropertyChanged(nameof(InvoicesEmptyVisibility));
        OnPropertyChanged(nameof(LoadMoreInvoicesVisibility));
        OnPropertyChanged(nameof(WalletContentVisibility));
        OnPropertyChanged(nameof(NoWalletVisibility));
    }
}
