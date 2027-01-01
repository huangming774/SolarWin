using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Tests;

public sealed class WalletFormattingTests
{
    [Theory]
    [InlineData("points", "Bits")]
    [InlineData("POINTS", "Bits")]
    [InlineData("golds", "Golds")]
    [InlineData("USD", "USD")]
    [InlineData("", "未知币种")]
    public void CurrencyShortNameMatchesOriginalSolianLabels(string? raw, string expected)
    {
        Assert.Equal(expected, WalletFormatting.CurrencyShortName(raw));
    }

    [Theory]
    [InlineData(0, "0.00")]
    [InlineData(175, "175.00")]
    [InlineData(5350, "5.35k")]
    [InlineData(1_500_000, "1.50m")]
    public void FormatAmountWithSuffixMatchesOriginalDisplay(decimal value, string expected)
    {
        Assert.Equal(expected, WalletFormatting.FormatAmountWithSuffix(value));
    }

    [Fact]
    public void FormatDisplayBalanceHandlesPrivacyAndFullPrecision()
    {
        Assert.Equal("••••••", WalletFormatting.FormatDisplayBalance(5350m, isBalanceVisible: false, isFullAmountVisible: false));
        Assert.Equal("5.35k", WalletFormatting.FormatDisplayBalance(5350m, isBalanceVisible: true, isFullAmountVisible: false));
        Assert.Equal("5350.00", WalletFormatting.FormatDisplayBalance(5350m, isBalanceVisible: true, isFullAmountVisible: true));
    }

    [Fact]
    public void CalculateExchangeTargetAmountTruncatesToThreeDecimals()
    {
        // 10 * 1 / 3 = 3.33333... -> truncated to 3.333
        Assert.Equal(3.333m, WalletFormatting.CalculateExchangeTargetAmount(10m, 3m, 1m));
        Assert.Equal(2.500m, WalletFormatting.CalculateExchangeTargetAmount(250m, 100m, 1m));
    }

    [Fact]
    public void TransferQrAndRequestLinksRoundTrip()
    {
        var qrUri = WalletFormatting.BuildTransferQrData("dnw-abcd-1234", "Alice", "points", 88.5m, "Coffee");
        Assert.True(WalletFormatting.TryParseTransferQrPayload(qrUri, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal("DNW-ABCD-1234", parsed!.PublicId);
        Assert.Equal("Alice", parsed.DisplayName);
        Assert.Equal("points", parsed.Currency);
        Assert.Equal(88.5m, parsed.Amount);
        Assert.Equal("Coffee", parsed.Remark);

        var id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        Assert.True(WalletFormatting.TryParseTransferRequestId(WalletFormatting.BuildTransferRequestDeepLink(id), out var parsedDeepId));
        Assert.Equal(id, parsedDeepId);
        Assert.True(WalletFormatting.TryParseTransferRequestId(WalletFormatting.BuildTransferRequestShareUrl(id), out var parsedWebId));
        Assert.Equal(id, parsedWebId);
        Assert.True(WalletFormatting.TryParseFundId($"https://solian.app/wallet/funds/{id:D}", out var fundId));
        Assert.Equal(id, fundId);
    }

    [Fact]
    public void GroupTransactionsByDayComputesPerCurrencyNetAtFirstIndex()
    {
        var myWallet = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var otherWallet = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var day1 = new DateTimeOffset(2026, 12, 25, 14, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 25, 14, 0, 0)));
        var day2 = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 24, 10, 0, 0)));

        var list = new List<SnWalletTransaction>
        {
            new() { Id = Guid.NewGuid(), Currency = "points", Amount = 100m, PayeeWalletId = myWallet, PayerWalletId = otherWallet, CreatedAt = day1 },
            new() { Id = Guid.NewGuid(), Currency = "points", Amount = 40m, PayeeWalletId = otherWallet, PayerWalletId = myWallet, CreatedAt = day1.AddMinutes(-15) },
            new() { Id = Guid.NewGuid(), Currency = "golds", Amount = 5m, PayeeWalletId = myWallet, PayerWalletId = otherWallet, CreatedAt = day2 },
        };

        var groups = WalletFormatting.GroupTransactionsByDay(list, myWallet);
        Assert.Equal(2, groups.Count);
        Assert.True(groups.ContainsKey(0));
        Assert.False(groups.ContainsKey(1));
        Assert.True(groups.ContainsKey(2));
        Assert.Equal(new DateOnly(2026, 12, 25), groups[0].Date);
        Assert.Equal(new DateOnly(2026, 12, 24), groups[2].Date);

        var firstDayNet = Assert.Single(groups[0].ByCurrency);
        Assert.Equal("points", firstDayNet.Currency);
        Assert.Equal(100m, firstDayNet.InAmount);
        Assert.Equal(40m, firstDayNet.OutAmount);

        var secondDayNet = Assert.Single(groups[2].ByCurrency);
        Assert.Equal("golds", secondDayNet.Currency);
        Assert.Equal(5m, secondDayNet.InAmount);
        Assert.Equal(0m, secondDayNet.OutAmount);
    }

    [Fact]
    public void OrderTreatsYearOneExpiredAtAsUnset()
    {
        var order = new SnWalletOrder
        {
            Id = Guid.NewGuid(),
            Status = 0,
            Amount = 10m,
            Currency = "points",
            ExpiredAt = new DateTimeOffset(1, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };

        Assert.Null(order.EffectiveExpiredAt);
        Assert.True(order.IsPayable);
    }
}
