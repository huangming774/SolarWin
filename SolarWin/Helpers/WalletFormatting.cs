using System.Globalization;
using SolarWin.Models;

namespace SolarWin.Helpers;

public sealed record WalletTransferQrPayload(
    string PublicId,
    string? DisplayName,
    string? Currency,
    decimal? Amount,
    string? Remark);

public sealed record TransactionDayCurrencyNet(
    string Currency,
    decimal InAmount,
    decimal OutAmount)
{
    public string CurrencyShort => WalletFormatting.CurrencyShortName(Currency);
}

public sealed record TransactionDayGroup(
    DateOnly Date,
    IReadOnlyList<TransactionDayCurrencyNet> ByCurrency)
{
    public string HeaderDateText => $"{Date.Month}月{Date.Day}日";
}

/// <summary>
/// Pure formatting, currency naming, exchange math, QR URI parsing, and day-ledger grouping
/// matching the original Solian wallet implementation.
/// </summary>
public static class WalletFormatting
{
    public static IReadOnlyList<string> DefaultCurrencies { get; } = (string[])["points", "golds"];

    public static string CurrencyShortName(string? currency)
    {
        if (string.IsNullOrWhiteSpace(currency))
        {
            return "未知币种";
        }

        var normalized = currency.Trim();
        if (string.Equals(normalized, "points", StringComparison.OrdinalIgnoreCase))
        {
            return "Bits";
        }

        if (string.Equals(normalized, "golds", StringComparison.OrdinalIgnoreCase))
        {
            return "Golds";
        }

        return normalized;
    }

    public static string CurrencyGlyph(string? currency)
    {
        if (string.Equals(currency?.Trim(), "points", StringComparison.OrdinalIgnoreCase))
        {
            return "\uE74E"; // Save / floppy disk (Bits)
        }

        if (string.Equals(currency?.Trim(), "golds", StringComparison.OrdinalIgnoreCase))
        {
            return "\uE825"; // Bank / landmark (Golds)
        }

        return "\uE8C7";
    }

    public static string FormatAmountWithSuffix(decimal amount)
    {
        var sign = amount < 0 ? "-" : string.Empty;
        var abs = Math.Abs(amount);
        if (abs >= 1_000_000m)
        {
            return sign + (abs / 1_000_000m).ToString("0.00", CultureInfo.InvariantCulture) + "m";
        }

        if (abs >= 1_000m)
        {
            return sign + (abs / 1_000m).ToString("0.00", CultureInfo.InvariantCulture) + "k";
        }

        return sign + abs.ToString("0.00", CultureInfo.InvariantCulture);
    }

    public static string FormatFullAmount(decimal amount)
        => amount.ToString("0.00", CultureInfo.InvariantCulture);

    public static string FormatDisplayBalance(decimal amount, bool isBalanceVisible, bool isFullAmountVisible)
    {
        if (!isBalanceVisible)
        {
            return "••••••";
        }

        return isFullAmountVisible
            ? FormatFullAmount(amount)
            : FormatAmountWithSuffix(amount);
    }

    public static decimal CalculateExchangeTargetAmount(
        decimal amount,
        decimal optionSourceAmount,
        decimal optionTargetAmount)
    {
        if (amount <= 0 || optionSourceAmount <= 0 || optionTargetAmount <= 0)
        {
            return 0m;
        }

        var raw = amount * optionTargetAmount / optionSourceAmount;
        return decimal.Truncate(raw * 1000m) / 1000m;
    }

    public static string FormatExchangeAmount(decimal amount)
        => amount.ToString("0.000", CultureInfo.InvariantCulture);

    public static string BuildTransferQrData(
        string publicId,
        string? displayName = null,
        string? currency = null,
        decimal? amount = null,
        string? remark = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicId);
        var query = new List<string>
        {
            $"publicId={Uri.EscapeDataString(publicId.Trim().ToUpperInvariant())}",
        };
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            query.Add($"name={Uri.EscapeDataString(displayName.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(currency))
        {
            query.Add($"currency={Uri.EscapeDataString(currency.Trim())}");
        }

        if (amount is > 0)
        {
            query.Add($"amount={Uri.EscapeDataString(amount.Value.ToString("0.##", CultureInfo.InvariantCulture))}");
        }

        if (!string.IsNullOrWhiteSpace(remark))
        {
            query.Add($"remark={Uri.EscapeDataString(remark.Trim())}");
        }

        return $"solian://wallet/transfer?{string.Join("&", query)}";
    }

    public static string BuildTransferRequestDeepLink(Guid id)
        => $"solian://wallet/transfer/requests/{id:D}";

    public static string BuildTransferRequestShareUrl(Guid id)
        => $"https://solian.app/wallet/transfer/requests/{id:D}";

    public static bool TryParseTransferQrPayload(string? rawValue, out WalletTransferQrPayload? payload)
    {
        payload = null;
        if (string.IsNullOrWhiteSpace(rawValue)
            || !Uri.TryCreate(rawValue.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var isCustomScheme = string.Equals(uri.Scheme, "solian", StringComparison.OrdinalIgnoreCase)
                             && string.Equals(uri.Host, "wallet", StringComparison.OrdinalIgnoreCase)
                             && segments is ["transfer"];
        var isWebScheme = (string.Equals(uri.Host, "solian.app", StringComparison.OrdinalIgnoreCase)
                           || uri.Host.EndsWith(".solian.app", StringComparison.OrdinalIgnoreCase))
                          && segments.Length >= 2
                          && string.Equals(segments[0], "wallet", StringComparison.OrdinalIgnoreCase)
                          && string.Equals(segments[1], "transfer", StringComparison.OrdinalIgnoreCase)
                          && (segments.Length == 2);

        if (!isCustomScheme && !isWebScheme)
        {
            return false;
        }

        var query = ParseQuery(uri.Query);
        if (!query.TryGetValue("publicId", out var rawPublicId) || string.IsNullOrWhiteSpace(rawPublicId))
        {
            return false;
        }

        var publicId = rawPublicId.Trim().ToUpperInvariant();
        query.TryGetValue("name", out var rawName);
        query.TryGetValue("currency", out var rawCurrency);
        query.TryGetValue("remark", out var rawRemark);

        decimal? parsedAmount = null;
        if (query.TryGetValue("amount", out var rawAmount)
            && decimal.TryParse(rawAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var amt)
            && amt > 0)
        {
            parsedAmount = amt;
        }

        payload = new WalletTransferQrPayload(
            publicId,
            string.IsNullOrWhiteSpace(rawName) ? null : rawName.Trim(),
            string.IsNullOrWhiteSpace(rawCurrency) ? null : rawCurrency.Trim(),
            parsedAmount,
            string.IsNullOrWhiteSpace(rawRemark) ? null : rawRemark.Trim());
        return true;
    }

    public static bool TryParseTransferRequestId(string? rawValue, out Guid requestId)
    {
        requestId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

        var trimmed = rawValue.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var isCustom = string.Equals(uri.Scheme, "solian", StringComparison.OrdinalIgnoreCase)
                           && string.Equals(uri.Host, "wallet", StringComparison.OrdinalIgnoreCase)
                           && segments.Length == 3
                           && string.Equals(segments[0], "transfer", StringComparison.OrdinalIgnoreCase)
                           && string.Equals(segments[1], "requests", StringComparison.OrdinalIgnoreCase)
                           && Guid.TryParse(segments[2], out requestId);
            if (isCustom)
            {
                return true;
            }

            var isWeb = (string.Equals(uri.Host, "solian.app", StringComparison.OrdinalIgnoreCase)
                         || uri.Host.EndsWith(".solian.app", StringComparison.OrdinalIgnoreCase))
                        && segments.Length == 4
                        && string.Equals(segments[0], "wallet", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(segments[1], "transfer", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(segments[2], "requests", StringComparison.OrdinalIgnoreCase)
                        && Guid.TryParse(segments[3], out requestId);
            if (isWeb)
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryParseFundId(string? rawValue, out Guid fundId)
    {
        fundId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

        var trimmed = rawValue.Trim();
        if (Guid.TryParse(trimmed, out fundId))
        {
            return true;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = segments.Length - 1; i >= 0; i--)
            {
                if (Guid.TryParse(segments[i], out fundId))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static Dictionary<int, TransactionDayGroup> GroupTransactionsByDay(
        IReadOnlyList<SnWalletTransaction> items,
        Guid? walletId)
    {
        var dayIndices = new Dictionary<DateOnly, List<int>>();
        for (var i = 0; i < items.Count; i++)
        {
            var local = (items[i].CreatedAt ?? DateTimeOffset.MinValue).ToLocalTime();
            var date = DateOnly.FromDateTime(local.DateTime);
            if (!dayIndices.TryGetValue(date, out var list))
            {
                list = [];
                dayIndices[date] = list;
            }

            list.Add(i);
        }

        var result = new Dictionary<int, TransactionDayGroup>(dayIndices.Count);
        foreach (var (date, indices) in dayIndices)
        {
            var currencyOrder = new List<string>();
            var sums = new Dictionary<string, (decimal InAmount, decimal OutAmount)>(StringComparer.OrdinalIgnoreCase);
            foreach (var index in indices)
            {
                var tx = items[index];
                var currency = string.IsNullOrWhiteSpace(tx.Currency) ? "points" : tx.Currency.Trim();
                if (!sums.TryGetValue(currency, out var acc))
                {
                    currencyOrder.Add(currency);
                    acc = (0m, 0m);
                }

                var isIncome = walletId.HasValue && tx.PayeeWalletId == walletId.Value;
                var amount = Math.Abs(tx.Amount);
                sums[currency] = isIncome
                    ? (acc.InAmount + amount, acc.OutAmount)
                    : (acc.InAmount, acc.OutAmount + amount);
            }

            var nets = currencyOrder
                .Select(c => new TransactionDayCurrencyNet(c, sums[c].InAmount, sums[c].OutAmount))
                .ToList();
            result[indices[0]] = new TransactionDayGroup(date, nets);
        }

        return result;
    }

    private static Dictionary<string, string> ParseQuery(string? queryString)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(queryString))
        {
            return dict;
        }

        var raw = queryString.TrimStart('?');
        foreach (var part in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(part[..eq]);
            var val = Uri.UnescapeDataString(part[(eq + 1)..]);
            dict[key] = val;
        }

        return dict;
    }
}
