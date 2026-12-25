using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.ViewModels;

internal static class WalletStatusBrushes
{
    public static readonly Brush GreenForeground = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(255, 24, 154, 88));
    public static readonly Brush GreenBackground = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(34, 34, 197, 94));
    public static readonly Brush RedForeground = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(255, 224, 72, 82));
    public static readonly Brush RedBackground = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(34, 239, 68, 68));
    public static readonly Brush AmberForeground = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(255, 219, 132, 16));
    public static readonly Brush AmberBackground = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(34, 245, 158, 11));
    public static readonly Brush BlueForeground = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(255, 59, 124, 245));
    public static readonly Brush BlueBackground = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(34, 59, 130, 246));
    public static readonly Brush GreyForeground = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(255, 132, 138, 152));
    public static readonly Brush GreyBackground = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(30, 140, 145, 160));
}

public sealed class WalletFundItemViewModel
{
    public WalletFundItemViewModel(SnWalletFund fund)
    {
        Fund = fund;
        Id = fund.Id;
        CurrencyShort = WalletFormatting.CurrencyShortName(fund.Currency);

        if (fund.IsRaising)
        {
            var goal = fund.TargetAmount > 0
                ? $"{WalletFormatting.FormatAmountWithSuffix(fund.TargetAmount)} {CurrencyShort}"
                : $"无上限 ({CurrencyShort})";
            TitleText = $"募捐 · {goal}";
            ModeText = fund.ContributionType == 1
                ? $"固定捐款 {WalletFormatting.FormatAmountWithSuffix(fund.ContributionAmount)} {CurrencyShort}"
                : "自由金额捐款";
        }
        else
        {
            TitleText = $"{WalletFormatting.FormatAmountWithSuffix(fund.TotalAmount)} {CurrencyShort}";
            ModeText = fund.SplitType == 0 ? "平均分配" : "随机分配";
        }

        OpenBadgeText = fund.IsOpen ? "公开" : "指定对象";
        CreatedTimeText = fund.CreatedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? string.Empty;
        StatusText = fund.Status switch
        {
            0 => "已创建",
            1 => "部分领取",
            2 => "已领完",
            3 => "已过期",
            4 => "已退款",
            _ => "未知",
        };
        (StatusForeground, StatusBackground) = fund.Status switch
        {
            0 => (WalletStatusBrushes.BlueForeground, WalletStatusBrushes.BlueBackground),
            1 => (WalletStatusBrushes.AmberForeground, WalletStatusBrushes.AmberBackground),
            2 => (WalletStatusBrushes.GreenForeground, WalletStatusBrushes.GreenBackground),
            3 => (WalletStatusBrushes.RedForeground, WalletStatusBrushes.RedBackground),
            _ => (WalletStatusBrushes.GreyForeground, WalletStatusBrushes.GreyBackground),
        };

        var recipients = fund.Recipients ?? [];
        var claimedCount = recipients.Count(static r => r.IsReceived);
        var totalSlots = fund.IsOpen && fund.AmountOfSplits > 0
            ? fund.AmountOfSplits
            : Math.Max(recipients.Count, Math.Max(1, fund.AmountOfSplits));

        if (fund.IsRaising)
        {
            var raised = fund.RaisedAmount;
            var targetLabel = fund.TargetAmount > 0
                ? WalletFormatting.FormatAmountWithSuffix(fund.TargetAmount)
                : "∞";
            ProgressSummaryText = $"已筹集：{WalletFormatting.FormatAmountWithSuffix(raised)} / {targetLabel} {CurrencyShort}";
            HasProgressBar = fund.TargetAmount > 0;
            ProgressPercent = fund.TargetAmount > 0
                ? (double)Math.Clamp(raised / fund.TargetAmount * 100m, 0m, 100m)
                : 0d;
            var deadlineText = fund.DeadlineAt is { Year: > 1 } deadline
                ? $" · 截止 {deadline.ToLocalTime():yyyy-MM-dd HH:mm}"
                : string.Empty;
            ParticipantsSummaryText = $"捐款人：{claimedCount}/{totalSlots}{deadlineText}";
            IsDeadlineExpired = fund.DeadlineAt is { Year: > 1 } dl && dl < DateTimeOffset.UtcNow;
        }
        else
        {
            ProgressSummaryText = $"收款人：{claimedCount}/{totalSlots} 已领取 · 剩余 {WalletFormatting.FormatAmountWithSuffix(fund.RemainingAmount)} {CurrencyShort}";
            HasProgressBar = totalSlots > 0;
            ProgressPercent = totalSlots > 0
                ? Math.Clamp((double)claimedCount / totalSlots * 100d, 0d, 100d)
                : 0d;
            var expText = fund.ExpiredAt is { Year: > 1 } exp
                ? $"到期：{exp.ToLocalTime():yyyy-MM-dd HH:mm}"
                : string.Empty;
            ParticipantsSummaryText = $"{ModeText} · {OpenBadgeText}{(string.IsNullOrEmpty(expText) ? string.Empty : $" · {expText}")}";
            IsDeadlineExpired = fund.ExpiredAt is { Year: > 1 } ex && ex < DateTimeOffset.UtcNow;
        }

        MessageText = fund.Message?.Trim() ?? string.Empty;
    }

    public SnWalletFund Fund { get; }

    public Guid Id { get; }

    public string CurrencyShort { get; }

    public string TitleText { get; }

    public string ModeText { get; }

    public string OpenBadgeText { get; }

    public string CreatedTimeText { get; }

    public string StatusText { get; }

    public Brush StatusForeground { get; }

    public Brush StatusBackground { get; }

    public string ProgressSummaryText { get; }

    public bool HasProgressBar { get; }

    public Visibility ProgressBarVisibility => HasProgressBar ? Visibility.Visible : Visibility.Collapsed;

    public double ProgressPercent { get; }

    public string ParticipantsSummaryText { get; }

    public bool IsDeadlineExpired { get; }

    public string MessageText { get; }

    public Visibility MessageVisibility => string.IsNullOrWhiteSpace(MessageText) ? Visibility.Collapsed : Visibility.Visible;

    public bool CanClaimForAccount(Guid? currentAccountId)
    {
        if (Fund.IsRaising)
        {
            return false;
        }

        if (Fund.Status is 2 or 3 or 4 || Fund.RemainingAmount <= 0)
        {
            return false;
        }

        if (Fund.ExpiredAt is { Year: > 1 } exp && exp <= DateTimeOffset.UtcNow)
        {
            return false;
        }

        if (currentAccountId is { } accountId)
        {
            var recipients = Fund.Recipients ?? [];
            var alreadyClaimed = recipients.Any(r => r.RecipientAccountId == accountId && r.IsReceived);
            if (alreadyClaimed)
            {
                return false;
            }

            if (!Fund.IsOpen && recipients.Count > 0
                && !recipients.Any(r => r.RecipientAccountId == accountId))
            {
                return false;
            }
        }

        return true;
    }

    public bool CanContribute
    {
        get
        {
            if (!Fund.IsRaising || Fund.Status is 2 or 3 or 4)
            {
                return false;
            }

            if (Fund.DeadlineAt is { Year: > 1 } dl && dl <= DateTimeOffset.UtcNow)
            {
                return false;
            }

            if (Fund.ExpiredAt is { Year: > 1 } exp && exp <= DateTimeOffset.UtcNow)
            {
                return false;
            }

            return true;
        }
    }
}

public sealed class WalletOrderItemViewModel
{
    public WalletOrderItemViewModel(SnWalletOrder order)
    {
        Order = order;
        Id = order.Id;
        CurrencyShort = WalletFormatting.CurrencyShortName(order.Currency);

        var appName = order.App?.Name?.Trim();
        var appId = order.AppIdentifier?.Trim();
        var productId = ResolveProductIdentifier(order);

        var titleParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(appName))
        {
            titleParts.Add(appName);
        }
        else if (!string.IsNullOrWhiteSpace(appId))
        {
            titleParts.Add(string.Equals(appId, "internal", StringComparison.OrdinalIgnoreCase)
                ? "Solar Network"
                : appId);
        }

        if (!string.IsNullOrWhiteSpace(productId))
        {
            titleParts.Add(productId);
        }

        Title = titleParts.Count > 0
            ? string.Join(" · ", titleParts)
            : !string.IsNullOrWhiteSpace(order.Remarks)
                ? order.Remarks.Trim()
                : "订单";

        var datePart = order.CreatedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? string.Empty;
        SubtitleText = string.IsNullOrWhiteSpace(datePart)
            ? order.Id.ToString("D")
            : $"{datePart} · {order.Id.ToString("N")[..8]}";

        AmountText = $"{WalletFormatting.FormatAmountWithSuffix(order.Amount)} {CurrencyShort}";
        FullAmountText = $"{WalletFormatting.FormatFullAmount(order.Amount)} {CurrencyShort}";
        IsPayable = order.IsPayable;

        StatusText = order.Status switch
        {
            0 => IsPayable ? "待支付" : "已过期",
            1 => "付款成功",
            2 => "已取消",
            3 => "完成",
            4 => "已过期",
            _ => "订单",
        };

        (StatusForeground, StatusBackground) = order.Status switch
        {
            0 when IsPayable => (WalletStatusBrushes.AmberForeground, WalletStatusBrushes.AmberBackground),
            0 => (WalletStatusBrushes.RedForeground, WalletStatusBrushes.RedBackground),
            1 => (WalletStatusBrushes.GreenForeground, WalletStatusBrushes.GreenBackground),
            2 => (WalletStatusBrushes.GreyForeground, WalletStatusBrushes.GreyBackground),
            3 => (WalletStatusBrushes.BlueForeground, WalletStatusBrushes.BlueBackground),
            4 => (WalletStatusBrushes.RedForeground, WalletStatusBrushes.RedBackground),
            _ => (WalletStatusBrushes.GreyForeground, WalletStatusBrushes.GreyBackground),
        };
    }

    public SnWalletOrder Order { get; }

    public Guid Id { get; }

    public string CurrencyShort { get; }

    public string Title { get; }

    public string SubtitleText { get; }

    public string AmountText { get; }

    public string FullAmountText { get; }

    public string StatusText { get; }

    public Brush StatusForeground { get; }

    public Brush StatusBackground { get; }

    public bool IsPayable { get; }

    public Visibility PayBadgeVisibility => IsPayable ? Visibility.Visible : Visibility.Collapsed;

    private static string? ResolveProductIdentifier(SnWalletOrder order)
    {
        if (!string.IsNullOrWhiteSpace(order.ProductIdentifier))
        {
            return order.ProductIdentifier.Trim();
        }

        if (order.Meta is not null)
        {
            if (order.Meta.TryGetValue("product_identifier", out var snake)
                && snake.ValueKind == JsonValueKind.String)
            {
                return snake.GetString();
            }

            if (order.Meta.TryGetValue("productIdentifier", out var camel)
                && camel.ValueKind == JsonValueKind.String)
            {
                return camel.GetString();
            }
        }

        return null;
    }
}

public sealed class WalletInvoiceItemViewModel
{
    public WalletInvoiceItemViewModel(SnWalletInvoice invoice)
    {
        Invoice = invoice;
        Id = invoice.Id;
        CurrencyShort = WalletFormatting.CurrencyShortName(invoice.Currency);
        Title = invoice.DisplayTitle;
        AmountText = $"{WalletFormatting.FormatAmountWithSuffix(invoice.Amount)} {CurrencyShort}";
        FullAmountText = $"{WalletFormatting.FormatFullAmount(invoice.Amount)} {CurrencyShort}";

        var subParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(invoice.Description) && !string.IsNullOrWhiteSpace(invoice.Reference))
        {
            subParts.Add(invoice.Reference.Trim());
        }

        if (invoice.CreatedAt is { Year: > 1 } created)
        {
            subParts.Add(created.ToLocalTime().ToString("yyyy-MM-dd"));
        }

        if (invoice.DueAt is { Year: > 1 } due)
        {
            subParts.Add($"到期 {due.ToLocalTime():MM-dd HH:mm}");
        }

        SubtitleText = subParts.Count > 0 ? string.Join(" · ", subParts) : invoice.Id.ToString("N")[..8];
        IsOpen = invoice.IsOpen;
        IsOverdue = invoice.IsOverdue;

        var normalized = invoice.Status.Trim().ToLowerInvariant();
        StatusText = normalized switch
        {
            "open" => IsOverdue ? "已逾期" : "待支付",
            "paid" => "已支付",
            "void" => "已作废",
            "refunded" => "已退款",
            _ => invoice.Status,
        };
        (StatusForeground, StatusBackground) = normalized switch
        {
            "open" when IsOverdue => (WalletStatusBrushes.RedForeground, WalletStatusBrushes.RedBackground),
            "open" => (WalletStatusBrushes.AmberForeground, WalletStatusBrushes.AmberBackground),
            "paid" => (WalletStatusBrushes.GreenForeground, WalletStatusBrushes.GreenBackground),
            "refunded" => (WalletStatusBrushes.RedForeground, WalletStatusBrushes.RedBackground),
            _ => (WalletStatusBrushes.GreyForeground, WalletStatusBrushes.GreyBackground),
        };
    }

    public SnWalletInvoice Invoice { get; }

    public Guid Id { get; }

    public string CurrencyShort { get; }

    public string Title { get; }

    public string SubtitleText { get; }

    public string AmountText { get; }

    public string FullAmountText { get; }

    public string StatusText { get; }

    public Brush StatusForeground { get; }

    public Brush StatusBackground { get; }

    public bool IsOpen { get; }

    public bool IsOverdue { get; }

    public string IconGlyph => "\uE9F9";
}

public sealed class WalletSwitcherEntryViewModel
{
    public WalletSwitcherEntryViewModel(
        SnWallet wallet,
        string selectedCurrency,
        bool isBalanceVisible,
        bool isSelected)
    {
        Wallet = wallet;
        IsSelected = isSelected;
        Title = wallet.PillTitle;
        IconGlyph = wallet.RealmId is not null
            ? "\uE902"
            : wallet.IsPrimary
                ? "\uE734"
                : "\uE8C7";
        HasBadge = wallet.IsPrimary || wallet.RealmId is not null;
        BadgeText = wallet.RealmId is not null ? "领域" : "默认";

        var pocket = wallet.Pockets.FirstOrDefault(
            p => string.Equals(p.Currency, selectedCurrency, StringComparison.OrdinalIgnoreCase));
        var amount = pocket?.AvailableAmount ?? 0m;
        var currencyShort = WalletFormatting.CurrencyShortName(selectedCurrency);
        BalanceSummary = isBalanceVisible
            ? $"{WalletFormatting.FormatAmountWithSuffix(amount)} {currencyShort}"
            : "••••••";
    }

    public SnWallet Wallet { get; }

    public bool IsSelected { get; }

    public string Title { get; }

    public string IconGlyph { get; }

    public bool HasBadge { get; }

    public Visibility BadgeVisibility => HasBadge ? Visibility.Visible : Visibility.Collapsed;

    public string BadgeText { get; }

    public string BalanceSummary { get; }
}
