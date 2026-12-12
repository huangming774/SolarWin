using System.Net;
using System.Text;
using System.Text.Json;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class HomeApiContractTests
{
    [Fact]
    public async Task CalendarRequestsNotableDaysAndSelectsTodayFromMonth()
    {
        var today = DateTimeOffset.Now;
        using var transport = new Transport(uri =>
        {
            Assert.Equal($"/passport/accounts/me/calendar?year={today.Year}&month={today.Month}&includeNotableDays=true",
                uri.PathAndQuery);
            return Json(JsonSerializer.Serialize(new[]
            {
                new { date = today.AddDays(-1), notable_days = new[] { new { local_name = "Yesterday" } } },
                new { date = today, notable_days = new[] { new { local_name = "Today" } } },
            }));
        });

        var day = await CreateClient(transport).GetMyCalendarDayAsync();

        Assert.Equal("Today", Assert.Single(Assert.IsType<SolarWin.Models.DailyEventResponse>(day).NotableDays!).LocalName);
    }

    [Fact]
    public async Task RequestsUseTheHomepageFiltersAndPagination()
    {
        var paths = new List<string>();
        using var transport = new Transport(uri =>
        {
            paths.Add(Uri.UnescapeDataString(uri.PathAndQuery));
            return Json(uri.AbsolutePath.EndsWith("/lookup", StringComparison.Ordinal) ? "{}" : "[]");
        });
        var client = CreateClient(transport);

        await client.GetFriendsOverviewAsync(includeOffline: true);
        await client.GetFriendsOverviewAsync();
        await client.GetMyBoardAsync();
        await client.GetAccountBoardAsync("alice");
        await client.GetPublicRealmsAsync(offset: 20, take: 20);
        await client.GetMyTicketsAsync(offset: 40, take: 20);
        await client.GetNearbyPinsAsync(locationWkt: "POINT(10 20)");
        await client.GetNearbyMeetsAsync(locationWkt: "POINT(10 20)");
        await client.LookupNfcAsync("demo&uid");

        Assert.Equal(new[]
        {
            "/stargate/friends/overview?includeOffline=true",
            "/stargate/friends/overview",
            "/stargate/accounts/me/board",
            "/stargate/accounts/alice/board",
            "/passport/realms/public?offset=20&take=20",
            "/passport/tickets/me?offset=40&take=20",
            "/passport/pins/nearby?locationWkt=POINT(10 20)",
            "/passport/meets/nearby?locationWkt=POINT(10 20)",
            "/passport/nfc/lookup?uid=demo&uid",
        }, paths);
    }

    [Fact]
    public async Task UnavailableTicketCountIsReportedAsAnError()
    {
        var creator = Guid.NewGuid();
        using var transport = new Transport(uri =>
        {
            Assert.Equal($"/passport/tickets/count?creatorId={creator:D}", uri.PathAndQuery);
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        });

        var error = await Assert.ThrowsAsync<SolarApiException>(() => CreateClient(transport).GetTicketCountAsync(creatorId: creator));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json"),
    };

    private static SolarApiClient CreateClient(Transport transport) =>
        new(transport, new AuthRefreshRegressionTests.Tokens(), new Device(), new AuthSessionGate());

    private sealed class Transport(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false)
        {
            BaseAddress = new Uri(SolarApiClient.BaseUrl),
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request.RequestUri!));
    }

    private sealed class Device : IMlsDeviceIdProvider
    {
        public ValueTask<string> GetDeviceIdAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult("test-device");
    }
}
