using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.ViewModels;

public sealed class WalletTransactionItemViewModel
{
    private static readonly Brush IncomingForeground = WalletStatusBrushes.GreenForeground;
    private static readonly Brush IncomingBackground = WalletStatusBrushes.GreenBackground;
    private static readonly Brush OutgoingForeground = WalletStatusBrushes.RedForeground;
    private static readonly Brush OutgoingBackground = WalletStatusBrushes.RedBackground;
    private static readonly Brush PendingForeground = WalletStatusBrushes.AmberForeground;
    private static readonly Brush PendingBackground = WalletStatusBrushes.AmberBackground;
    private static readonly Brush FrozenForeground = WalletStatusBrushes.BlueForeground;
    private static readonly Brush FrozenBackground = WalletStatusBrushes.BlueBackground;
    private static readonly Brush NeutralForeground = WalletStatusBrushes.GreyForeground;
    private static readonly Brush NeutralBackground = WalletStatusBrushes.GreyBackground;

    public WalletTransactionItemViewModel(
        SnWalletTransaction transaction,
        Guid walletId,
        TransactionDayGroup? dayGroup = null)
    {
        Transaction = transaction;
        Id = transaction.Id;
        IsIncome = transaction.PayeeWalletId == walletId;

        var sign = IsIncome ? "+" : "-";
        var amount = Math.Abs(transaction.Amount);
        var counterparty = IsIncome
            ? DisplayWallet(transaction.PayerWallet, "中央统筹")
            : DisplayWallet(transaction.PayeeWallet, "中央统筹");

        CurrencyShort = WalletFormatting.CurrencyShortName(transaction.Currency);
        DirectionText = IsIncome ? "收入" : "支出";
        IconGlyph = IsIncome ? "\uE74B" : "\uE74A";
        AmountForeground = IsIncome ? IncomingForeground : OutgoingForeground;
        IconForeground = AmountForeground;
        IconBackground = IsIncome ? IncomingBackground : OutgoingBackground;

        Title = counterparty;
        TypeLabel = TypeText(transaction.Type);
        var description = string.IsNullOrWhiteSpace(transaction.Remarks)
            ? TypeLabel
            : transaction.Remarks!.Trim();
        TimeText = FormatTime(transaction.CreatedAt);
        ClockTimeText = FormatClockTime(transaction.CreatedAt);
        FullTimeText = FormatFullTime(transaction.CreatedAt);
        SubtitleText = string.IsNullOrWhiteSpace(ClockTimeText)
            ? description
            : $"{description} · {ClockTimeText}";

        SignedCompactAmountText = $"{sign}{WalletFormatting.FormatAmountWithSuffix(amount)}";
        AmountText = $"{SignedCompactAmountText} {CurrencyShort}";
        FullAmountText = $"{sign}{WalletFormatting.FormatFullAmount(amount)} {CurrencyShort}";

        StatusText = StatusLabel(transaction.Status);
        HasStatusBadge = transaction.Status != 2;
        (StatusForeground, StatusBackground) = GetStatusBrushes(transaction.Status);

        FromText = DisplayWallet(transaction.PayerWallet, "中央统筹");
        ToText = DisplayWallet(transaction.PayeeWallet, "中央统筹");
        PayerWalletIdText = transaction.PayerWalletId?.ToString("D") ?? "-";
        PayeeWalletIdText = transaction.PayeeWalletId?.ToString("D") ?? "-";
        RemarksText = string.IsNullOrWhiteSpace(transaction.Remarks) ? "无" : transaction.Remarks!.Trim();
        LifecycleText = BuildLifecycleText(transaction);
        CanRespond = IsIncome && transaction.Status is 0 or 1;

        if (dayGroup is not null)
        {
            HasDayHeader = true;
            DayHeaderDateText = dayGroup.HeaderDateText;
            var inParts = dayGroup.ByCurrency
                .Where(static n => n.InAmount > 0)
                .Select(static n => $"+{WalletFormatting.FormatAmountWithSuffix(n.InAmount)} {n.CurrencyShort}")
                .ToList();
            var outParts = dayGroup.ByCurrency
                .Where(static n => n.OutAmount > 0)
                .Select(static n => $"-{WalletFormatting.FormatAmountWithSuffix(n.OutAmount)} {n.CurrencyShort}")
                .ToList();
            DayNetInText = string.Join("   ", inParts);
            DayNetOutText = string.Join("   ", outParts);
        }
        else
        {
            DayHeaderDateText = string.Empty;
            DayNetInText = string.Empty;
            DayNetOutText = string.Empty;
        }
    }

    public SnWalletTransaction Transaction { get; }

    public Guid Id { get; }

    public bool IsIncome { get; }

    public bool CanRespond { get; }

    public string Title { get; }

    public string SubtitleText { get; }

    public string CurrencyShort { get; }

    public string SignedCompactAmountText { get; }

    public string AmountText { get; }

    public string FullAmountText { get; }

    public string TimeText { get; }

    public string ClockTimeText { get; }

    public string FullTimeText { get; }

    public string StatusText { get; }

    public bool HasStatusBadge { get; }

    public Visibility StatusBadgeVisibility => HasStatusBadge ? Visibility.Visible : Visibility.Collapsed;

    public Brush StatusForeground { get; }

    public Brush StatusBackground { get; }

    public string TypeLabel { get; }

    public string DirectionText { get; }

    public string FromText { get; }

    public string ToText { get; }

    public string PayerWalletIdText { get; }

    public string PayeeWalletIdText { get; }

    public string RemarksText { get; }

    public string LifecycleText { get; }

    public string IconGlyph { get; }

    public Brush AmountForeground { get; }

    public Brush IconForeground { get; }

    public Brush IconBackground { get; }

    public bool HasDayHeader { get; }

    public Visibility DayHeaderVisibility => HasDayHeader ? Visibility.Visible : Visibility.Collapsed;

    public string DayHeaderDateText { get; }

    public string DayNetInText { get; }

    public Visibility DayNetInVisibility => string.IsNullOrWhiteSpace(DayNetInText) ? Visibility.Collapsed : Visibility.Visible;

    public string DayNetOutText { get; }

    public Visibility DayNetOutVisibility => string.IsNullOrWhiteSpace(DayNetOutText) ? Visibility.Collapsed : Visibility.Visible;

    public Brush DayNetInForeground => IncomingForeground;

    public Brush DayNetInBackground => IncomingBackground;

    public Brush DayNetOutForeground => OutgoingForeground;

    public Brush DayNetOutBackground => OutgoingBackground;

    private static (Brush Foreground, Brush Background) GetStatusBrushes(int status)
        => status switch
        {
            0 => (PendingForeground, PendingBackground),
            1 => (FrozenForeground, FrozenBackground),
            2 => (IncomingForeground, IncomingBackground),
            3 => (OutgoingForeground, OutgoingBackground),
            _ => (NeutralForeground, NeutralBackground),
        };

    private static string DisplayWallet(SnWallet? wallet, string fallback)
    {
        var account = wallet?.Account;
        if (!string.IsNullOrWhiteSpace(account?.Nick))
        {
            return account.Nick!;
        }

        if (!string.IsNullOrWhiteSpace(account?.Name))
        {
            return $"@{account.Name}";
        }

        if (!string.IsNullOrWhiteSpace(wallet?.Name))
        {
            return wallet.Name!;
        }

        if (!string.IsNullOrWhiteSpace(wallet?.PublicId))
        {
            return wallet.PublicId!;
        }

        return fallback;
    }

    private static string TypeText(int type)
        => type switch
        {
            0 => "转账",
            1 => "付款",
            _ => $"交易 #{type}",
        };

    private static string StatusLabel(int status)
        => status switch
        {
            0 => "待处理",
            1 => "已冻结",
            2 => "已确认",
            3 => "已退款",
            4 => "已取消",
            _ => "未知状态",
        };

    private static string FormatClockTime(DateTimeOffset? time)
        => time?.ToLocalTime().ToString("HH:mm") ?? string.Empty;

    private static string FormatTime(DateTimeOffset? time)
    {
        if (time is null)
        {
            return string.Empty;
        }

        var local = time.Value.ToLocalTime();
        var now = DateTimeOffset.Now;
        if (local.Date == now.Date)
        {
            return local.ToString("HH:mm");
        }

        return local.Year == now.Year
            ? local.ToString("MM-dd HH:mm")
            : local.ToString("yyyy-MM-dd");
    }

    private static string FormatFullTime(DateTimeOffset? time)
        => time?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "未知";

    private static string BuildLifecycleText(SnWalletTransaction transaction)
    {
        var parts = new List<string>();
        if (transaction.IsFrozen)
        {
            parts.Add("冻结转账");
        }

        if (transaction.RequireConfirmation)
        {
            parts.Add("需要对方确认");
        }

        if (transaction.FrozenAt is { } frozenAt)
        {
            parts.Add($"{frozenAt.ToLocalTime():MM-dd HH:mm} 冻结");
        }

        if (transaction.ExpiresAt is { } expiresAt)
        {
            parts.Add($"{expiresAt.ToLocalTime():MM-dd HH:mm} 到期");
        }

        if (transaction.ConfirmedAt is { } confirmedAt)
        {
            parts.Add($"{confirmedAt.ToLocalTime():MM-dd HH:mm} 确认");
        }

        return parts.Count == 0 ? "标准交易" : string.Join(" · ", parts);
    }
}
