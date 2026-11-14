using System.Net;
using System.Text.Json;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class WalletApiRouteTests
{
    private static readonly Guid Id = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Theory]
    [InlineData("default", "GET", "/stargate/wallets")]
    [InlineData("list", "GET", "/stargate/wallets/all")]
    [InlineData("create", "POST", "/stargate/wallets")]
    [InlineData("set-default", "POST", "/stargate/wallets/{id}/default")]
    [InlineData("public-enable", "POST", "/stargate/wallets/{id}/public-id/enable")]
    [InlineData("public-disable", "POST", "/stargate/wallets/{id}/public-id/disable")]
    [InlineData("stats", "GET", "/stargate/wallets/stats?period=30&wallets={id}&currencies=USD")]
    [InlineData("transactions", "GET", "/stargate/wallets/transactions?wallet={id}&offset=20&take=10&direction=income&type=0")]
    [InlineData("transfer", "POST", "/stargate/wallets/transfer")]
    [InlineData("transaction", "GET", "/stargate/wallets/transactions/{id}")]
    [InlineData("confirm", "POST", "/stargate/wallets/transactions/{id}/confirm")]
    [InlineData("reject", "POST", "/stargate/wallets/transactions/{id}/reject")]
    [InlineData("stellar", "GET", "/stargate/subscriptions/groups/solian.stellar")]
    [InlineData("cancel", "POST", "/stargate/subscriptions/solian.stellar%2Ftest/cancel")]
    public async Task ExistingOperationsUseStargateAndPreserveRequests(
        string operation, string method, string path)
    {
        var calls = 0;
        using var handler = new Handler(async request =>
        {
            calls++;
            Assert.Equal(method, request.Method.Method);
            Assert.Equal(path.Replace("{id}", Id.ToString("D")), request.RequestUri!.PathAndQuery);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("old", request.Headers.Authorization?.Parameter);
            if (operation is "create" or "transfer")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                if (operation == "create")
                    Assert.Equal("Test wallet", body.RootElement.GetProperty("name").GetString());
                else
                {
                    Assert.Equal(12.50m, body.RootElement.GetProperty("amount").GetDecimal());
                    Assert.Equal("USD", body.RootElement.GetProperty("currency").GetString());
                    Assert.Equal("test-pin", body.RootElement.GetProperty("pin_code").GetString());
                    Assert.Equal(Id, body.RootElement.GetProperty("payer_wallet_id").GetGuid());
                    Assert.Equal("recipient", body.RootElement.GetProperty("payee_public_id").GetString());
                    Assert.True(body.RootElement.GetProperty("require_confirmation").GetBoolean());
                }
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(operation is "list" or "transactions" ? "[]" : "{}"),
            };
        });
        var api = CreateClient(handler);
        switch (operation)
        {
            case "default": await api.GetWalletAsync(); break;
            case "list": await api.GetWalletsAsync(); break;
            case "create": await api.CreateWalletAsync(new CreateWalletRequest { Name = "Test wallet" }); break;
            case "set-default": await api.SetDefaultWalletAsync(Id); break;
            case "public-enable": await api.SetWalletPublicIdEnabledAsync(Id, true); break;
            case "public-disable": await api.SetWalletPublicIdEnabledAsync(Id, false); break;
            case "stats": await api.GetWalletStatsAsync(Id, " USD "); break;
            case "transactions": await api.GetTransactionsAsync(Id, 20, 10, " income ", "0"); break;
            case "transfer":
                await api.TransferWalletAsync(new WalletTransferRequest
                {
                    Amount = 12.50m, Currency = "USD", PinCode = "test-pin",
                    PayerWalletId = Id, PayeePublicId = "recipient", RequireConfirmation = true,
                });
                break;
            case "transaction": await api.GetWalletTransactionAsync(Id); break;
            case "confirm": await api.ConfirmWalletTransactionAsync(Id); break;
            case "reject": await api.RejectWalletTransactionAsync(Id); break;
            case "stellar": await api.GetStellarSubscriptionGroupAsync(); break;
            case "cancel": await api.CancelStellarSubscriptionAsync(" solian.stellar/test "); break;
            default: throw new ArgumentOutOfRangeException(nameof(operation));
        }
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task MissingDefaultWalletStillReturnsNull()
    {
        using var handler = new Handler(request =>
        {
            Assert.Equal("/stargate/wallets", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        Assert.Null(await CreateClient(handler).GetWalletAsync());
    }

    private static SolarApiClient CreateClient(HttpMessageHandler handler)
        => new(new Factory(handler), new AuthRefreshRegressionTests.Tokens(), new Device(), new AuthSessionGate());

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request);
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
            => new(handler, false) { BaseAddress = new Uri(SolarApiClient.BaseUrl) };
    }

    private sealed class Device : IMlsDeviceIdProvider
    {
        public ValueTask<string> GetDeviceIdAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult("test-device");
    }
}
