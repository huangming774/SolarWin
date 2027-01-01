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
        // Retry once only if local calendar date rolled over across midnight during the call.
        for (var attempt = 0; ; attempt++)
        {
            var before = DateTimeOffset.Now;
            var anchor = new DateTimeOffset(before.Year, before.Month, before.Day, 12, 0, 0, before.Offset);
            var otherDayInSameMonth = anchor.Day > 1 ? anchor.AddDays(-1) : anchor.AddDays(1);
            Uri? observedUri = null;

            using var transport = new Transport(uri =>
            {
                observedUri = uri;
                return Json(JsonSerializer.Serialize(new[]
                {
                    new { date = otherDayInSameMonth, notable_days = new[] { new { local_name = "OtherDay" } } },
                    new { date = anchor, notable_days = new[] { new { local_name = "Today" } } },
                }));
            });

            var day = await CreateClient(transport).GetMyCalendarDayAsync();
            var after = DateTimeOffset.Now;
            if (before.Date != after.Date && attempt == 0)
            {
                continue;
            }

            Assert.NotNull(observedUri);
            Assert.Equal(
                $"/passport/accounts/me/calendar?year={anchor.Year}&month={anchor.Month}&includeNotableDays=true",
                observedUri!.PathAndQuery);
            Assert.Equal("Today", Assert.Single(Assert.IsType<SolarWin.Models.DailyEventResponse>(day).NotableDays!).LocalName);
            break;
        }
    }

    [Fact]
    public async Task RequestsUseTheHomepageFiltersAndPagination()
    {
        var paths = new List<string>();
        using var transport = new Transport(uri =>
        {
            paths.Add(uri.PathAndQuery);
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
            "/passport/pins/nearby?locationWkt=POINT%2810%2020%29",
            "/passport/meets/nearby?locationWkt=POINT%2810%2020%29",
            "/passport/nfc/lookup?uid=demo%26uid",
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
