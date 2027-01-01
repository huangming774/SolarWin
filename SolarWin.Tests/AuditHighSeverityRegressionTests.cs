using System.Globalization;
using System.Text.Json;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.Tests;

/// <summary>
/// Focused regression tests for High &amp; Medium severity audit fixes:
/// - High #4: <see cref="ApiErrorParser.TryGetMessage"/> non-object JSON roots
/// - High #11: <see cref="DeepLinkParser"/> host boundary &amp; scheme validation
/// - High #19 &amp; Medium Int32 overflow: <see cref="FlexibleStringConverter"/> &amp; <see cref="FlexibleInt32Converter"/>
/// - <see cref="ChatComposerRules"/> NaN/Infinity &amp; non-invariant culture safety
/// - <see cref="CloudFileUrlHelper.IsLikelyVideo"/> video attachment detection
/// - <see cref="ImageDecodePolicy"/> max-side &amp; pixel budget enforcement
/// - <see cref="ChatRoomNotifyLevelStore"/> integer SetNotify &amp; epoch-guarded TrySetFetchedDefault
/// </summary>
public sealed class AuditHighSeverityRegressionTests
{
    // ----- High #4: ApiErrorParser non-object JSON roots -----

    [Theory]
    [InlineData("[1,2,3]", "[1,2,3]")]
    [InlineData("\"plain error\"", "plain error")]
    [InlineData("123", "123")]
    [InlineData("{}", "{}")]
    public void ApiErrorParser_NonObjectAndEmptyObjectJson_NeverThrowsAndExtractsGracefully(
        string payload,
        string expected)
    {
        var exception = Record.Exception(() =>
        {
            var result = ApiErrorParser.TryGetMessage(payload);
            Assert.Equal(expected, result);
        });

        Assert.Null(exception);
    }

    [Fact]
    public void ApiErrorParser_JsonNullLiteral_ReturnsNullWithoutThrowing()
    {
        var result = ApiErrorParser.TryGetMessage("null");
        Assert.Null(result);
    }

    // ----- High #11: DeepLinkParser host boundary & scheme validation -----

    [Theory]
    [InlineData("https://evilsolian.app/@alice")]
    [InlineData("https://solian.app.evil.com/@alice")]
    [InlineData("file://solian.app/login")]
    [InlineData("javascript://solian.app/settings")]
    public void DeepLinkParser_RejectsLookalikeHostsAndUnsafeSchemes(string untrustedUri)
    {
        Assert.False(DeepLinkParser.IsSolarUri(untrustedUri));

        var parsed = DeepLinkParser.Parse(untrustedUri);
        Assert.Equal(DeepLinkKind.Unknown, parsed.Kind);
        Assert.Null(parsed.Value);
    }

    [Theory]
    [InlineData("https://solian.app/@alice", DeepLinkKind.UserProfile, "alice")]
    [InlineData("https://sub.solian.app/posts/123", DeepLinkKind.Post, "123")]
    [InlineData("solian://settings", DeepLinkKind.Settings, null)]
    public void DeepLinkParser_AcceptsTrustedHostsSubdomainsAndProtocolUris(
        string trustedUri,
        DeepLinkKind expectedKind,
        string? expectedValue)
    {
        Assert.True(DeepLinkParser.IsSolarUri(trustedUri));

        var parsed = DeepLinkParser.Parse(trustedUri);
        Assert.Equal(expectedKind, parsed.Kind);
        Assert.Equal(expectedValue, parsed.Value);
    }

    // ----- High #19: Flexible string/enum type fields across session, app & calendar DTOs -----

    [Fact]
    public void FlexibleStringTypeFields_DeserializeBothNumericCodesAndStrings()
    {
        var sessionId = Guid.NewGuid();
        var sessionNumeric = JsonSerializer.Deserialize<SnAuthSession>(
            $$"""{"id":"{{sessionId:D}}","type":0,"children_count":2}""",
            JsonDefaults.Options);
        var sessionString = JsonSerializer.Deserialize<SnAuthSession>(
            $$"""{"id":"{{sessionId:D}}","type":"web","children_count":2}""",
            JsonDefaults.Options);

        Assert.NotNull(sessionNumeric);
        Assert.Equal("0", sessionNumeric!.Type);
        Assert.NotNull(sessionString);
        Assert.Equal("web", sessionString!.Type);

        var appId = Guid.NewGuid();
        var appNumeric = JsonSerializer.Deserialize<AuthorizedAppResponse>(
            $$"""{"id":"{{appId:D}}","type":0,"app_name":"Solar Web"}""",
            JsonDefaults.Options);
        var appString = JsonSerializer.Deserialize<AuthorizedAppResponse>(
            $$"""{"id":"{{appId:D}}","type":"web","app_name":"Solar Web"}""",
            JsonDefaults.Options);

        Assert.NotNull(appNumeric);
        Assert.Equal("0", appNumeric!.Type);
        Assert.NotNull(appString);
        Assert.Equal("web", appString!.Type);

        var eventId = Guid.NewGuid();
        var countdownNumeric = JsonSerializer.Deserialize<EventCountdownItem>(
            $$"""{"event_id":"{{eventId:D}}","event_type":0,"title":"Launch"}""",
            JsonDefaults.Options);
        var countdownString = JsonSerializer.Deserialize<EventCountdownItem>(
            $$"""{"event_id":"{{eventId:D}}","event_type":"web","title":"Launch"}""",
            JsonDefaults.Options);

        Assert.NotNull(countdownNumeric);
        Assert.Equal("0", countdownNumeric!.EventType);
        Assert.NotNull(countdownString);
        Assert.Equal("web", countdownString!.EventType);

        var userEventNumeric = JsonSerializer.Deserialize<SnUserCalendarEvent>(
            $$"""{"id":"{{eventId:D}}","type":0,"title":"Sync","visibility":1}""",
            JsonDefaults.Options);
        var userEventString = JsonSerializer.Deserialize<SnUserCalendarEvent>(
            $$"""{"id":"{{eventId:D}}","type":"web","title":"Sync","visibility":1}""",
            JsonDefaults.Options);

        Assert.NotNull(userEventNumeric);
        Assert.Equal("Sync", userEventNumeric!.Title);
        Assert.NotNull(userEventString);
        Assert.Equal("Sync", userEventString!.Title);
    }

    // ----- Medium: FlexibleInt32Converter overflow clamping -----

    [Fact]
    public void FlexibleInt32Converter_ClampsLargeNumbersAndStringsWithoutNegativeWrap()
    {
        var fromHugeString = JsonSerializer.Deserialize<SnAuthSession>(
            """{"children_count":"9999999999999"}""",
            JsonDefaults.Options);
        var fromHugeNumber = JsonSerializer.Deserialize<SnAuthSession>(
            """{"children_count":9999999999999}""",
            JsonDefaults.Options);
        var fromHugeFloat = JsonSerializer.Deserialize<SnAuthSession>(
            """{"children_count":1e30}""",
            JsonDefaults.Options);
        var fromHugeFloatString = JsonSerializer.Deserialize<SnAuthSession>(
            """{"children_count":"1e30"}""",
            JsonDefaults.Options);

        Assert.Equal(int.MaxValue, fromHugeString!.ChildrenCount);
        Assert.Equal(int.MaxValue, fromHugeNumber!.ChildrenCount);
        Assert.Equal(int.MaxValue, fromHugeFloat!.ChildrenCount);
        Assert.Equal(int.MaxValue, fromHugeFloatString!.ChildrenCount);
        Assert.True(fromHugeFloat.ChildrenCount > 0);

        var fromNegativeString = JsonSerializer.Deserialize<SnAuthSession>(
            """{"children_count":"-9999999999999"}""",
            JsonDefaults.Options);
        var fromNegativeFloat = JsonSerializer.Deserialize<SnAuthSession>(
            """{"children_count":-1e30}""",
            JsonDefaults.Options);

        Assert.Equal(int.MinValue, fromNegativeString!.ChildrenCount);
        Assert.Equal(int.MinValue, fromNegativeFloat!.ChildrenCount);
    }

    // ----- ChatComposerRules: NaN/Infinity rejection & comma-decimal culture invariance -----

    [Fact]
    public void ChatComposerRules_RejectsNonFiniteCoordinatesAndFormatsInvariantUnderCommaDecimalCulture()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ChatComposerRules.FormatPointWkt(double.NaN, 121.47));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChatComposerRules.FormatPointWkt(31.23, double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChatComposerRules.FormatPointWkt(91.0, 0.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChatComposerRules.FormatPointWkt(0.0, -181.0));

        Assert.False(ChatComposerRules.TryParsePointWkt("POINT (NaN 31.23)", out _, out _));
        Assert.False(ChatComposerRules.TryParsePointWkt("POINT (121.47 Infinity)", out _, out _));

        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            var wkt = ChatComposerRules.FormatPointWkt(31.2304, 121.4737);
            Assert.Equal("POINT (121.4737 31.2304)", wkt);
            Assert.True(ChatComposerRules.TryParsePointWkt(wkt, out var lat, out var lon));
            Assert.Equal(31.2304, lat, precision: 4);
            Assert.Equal(121.4737, lon, precision: 4);

            var mapUrl = ChatComposerRules.BuildMapUrl(wkt, null, null);
            Assert.Equal("https://www.openstreetmap.org/?mlat=31.2304&mlon=121.4737#map=15/31.2304/121.4737", mapUrl);

            var fundEmbed = ChatComposerRules.BuildFundEmbed(new SnWalletFund
            {
                Id = Guid.NewGuid(),
                TotalAmount = 12.5m,
                Currency = "golds",
            });
            Assert.StartsWith("12.5 ", fundEmbed.DisplayTitle, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    // ----- CloudFileUrlHelper: Video attachment detection -----

    [Fact]
    public void CloudFileUrlHelper_DetectsVideoByMimeTypeAndCaseInsensitiveExtension()
    {
        Assert.False(CloudFileUrlHelper.IsLikelyVideo(null));
        Assert.False(CloudFileUrlHelper.IsLikelyVideo(new SnCloudFile { MimeType = "image/png", Name = "photo.png" }));
        Assert.False(CloudFileUrlHelper.IsLikelyVideo(new SnCloudFile { MimeType = "application/pdf", Name = "report.pdf" }));

        Assert.True(CloudFileUrlHelper.IsLikelyVideo(new SnCloudFile { MimeType = "video/mp4" }));
        Assert.True(CloudFileUrlHelper.IsLikelyVideo(new SnCloudFile { MimeType = "VIDEO/WEBM" }));
        Assert.True(CloudFileUrlHelper.IsLikelyVideo(new SnCloudFile { Name = "CLIP.MOV" }));
        Assert.True(CloudFileUrlHelper.IsLikelyVideo(new SnCloudFile { Name = "recording.mkv" }));
        Assert.True(CloudFileUrlHelper.IsLikelyVideo(new SnCloudFile { Name = "capture.m4v" }));
    }

    // ----- ImageDecodePolicy: Max-side & pixel budget caps -----

    [Fact]
    public void ImageDecodePolicy_CapsDimensionsToMaxSideAndPixelBudget()
    {
        Assert.Equal(0, ImageDecodePolicy.ResolveDecodeWidth(0, 400, 2.0));
        Assert.Equal(640, ImageDecodePolicy.ResolveDecodeWidth(640, double.NaN, 2.0));
        Assert.Equal(640, ImageDecodePolicy.ResolveDecodeWidth(640, 300, double.NaN));

        var (fitW, fitH) = ImageDecodePolicy.Fit(16_000, 12_000, requestedWidth: 16_000);
        Assert.True(fitW <= ImageDecodePolicy.MaxSide);
        Assert.True(fitH <= ImageDecodePolicy.MaxSide);
        Assert.True((long)fitW * fitH <= ImageDecodePolicy.MaxPixels);

        var (tallW, tallH) = ImageDecodePolicy.Fit(1_200, 20_000, requestedWidth: 1_200);
        Assert.True(tallH <= ImageDecodePolicy.MaxSide);
        Assert.True((long)tallW * tallH <= ImageDecodePolicy.MaxPixels);
    }

    // ----- ChatRoomNotifyLevelStore: Integer SetNotify & epoch-guarded TrySetFetchedDefault -----

    [Fact]
    public void ChatRoomNotifyLevelStore_SupportsRawIntSetNotifyAndRejectsStaleEpochDefaults()
    {
        var store = new ChatRoomNotifyLevelStore();
        var roomId = Guid.NewGuid();
        var memberId = Guid.NewGuid();
        var initialEpoch = store.Epoch;

        // Raw wire integer upsert before member id is fetched.
        store.SetNotify(roomId, (int)ChatMemberNotify.None);
        Assert.True(store.TryGet(roomId, out var afterWireOverride));
        Assert.Equal(ChatMemberNotify.None, afterWireOverride.Notify);
        Assert.Equal(Guid.Empty, afterWireOverride.MemberId);

        // Late-arriving default fetch must NOT overwrite explicit Notify override, only backfill MemberId.
        Assert.False(store.TrySetFetchedDefault(
            roomId,
            new ChatRoomMembership(ChatMemberNotify.All, memberId),
            initialEpoch));
        Assert.True(store.TryGet(roomId, out var afterBackfill));
        Assert.Equal(ChatMemberNotify.None, afterBackfill.Notify);
        Assert.Equal(memberId, afterBackfill.MemberId);

        // Clear advances Epoch, rejecting in-flight fetches from the previous account session.
        store.Clear();
        Assert.True(store.Epoch > initialEpoch);
        var otherRoom = Guid.NewGuid();
        Assert.False(store.TrySetFetchedDefault(
            otherRoom,
            new ChatRoomMembership(ChatMemberNotify.All, memberId),
            initialEpoch));
        Assert.False(store.TryGet(otherRoom, out _));
    }
}
