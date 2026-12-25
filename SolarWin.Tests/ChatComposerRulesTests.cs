using System.Text.Json;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Tests;

public sealed class ChatComposerRulesTests
{
    [Fact]
    public void ResolveDirectMessageStatusBanner_CustomSchoolLabel_FormatsAmberSentence()
    {
        var status = new SnAccountStatus
        {
            IsOnline = true,
            IsCustomized = true,
            Label = "上学",
        };

        var banner = ChatComposerRules.ResolveDirectMessageStatusBanner(status);

        Assert.True(banner.ShouldShow);
        Assert.Equal("对方上学。", banner.Text);
        Assert.Equal((byte)0xF5, banner.ColorR);
        Assert.Equal((byte)0x9E, banner.ColorG);
        Assert.Equal((byte)0x0B, banner.ColorB);
    }

    [Fact]
    public void ResolveDirectMessageStatusBanner_AlreadyPrefixedAndPunctuated_DoesNotDuplicate()
    {
        var status = new SnAccountStatus
        {
            IsCustomized = true,
            Label = "对方正在上课！",
        };

        var banner = ChatComposerRules.ResolveDirectMessageStatusBanner(status);

        Assert.True(banner.ShouldShow);
        Assert.Equal("对方正在上课！", banner.Text);
    }

    [Fact]
    public void ResolveDirectMessageStatusBanner_DoNotDisturb_ShowsRedDot()
    {
        var status = new SnAccountStatus
        {
            IsOnline = true,
            Attitude = StatusAttitude.DoNotDisturb,
        };

        var banner = ChatComposerRules.ResolveDirectMessageStatusBanner(status);

        Assert.True(banner.ShouldShow);
        Assert.Equal("对方请勿打扰。", banner.Text);
        Assert.Equal((byte)0xEF, banner.ColorR);
        Assert.Equal((byte)0x44, banner.ColorG);
        Assert.Equal((byte)0x44, banner.ColorB);
    }

    [Fact]
    public void ResolveDirectMessageStatusBanner_ExpiredPrimary_FallsBackToActiveMemberStatus()
    {
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var expiredDirect = new SnAccountStatus
        {
            IsCustomized = true,
            Label = "已过期状态",
            ClearedAt = now.AddMinutes(-5),
        };
        var fallback = new SnAccountStatus
        {
            IsCustomized = true,
            Label = "自习中",
            ClearedAt = now.AddHours(1),
        };

        var banner = ChatComposerRules.ResolveDirectMessageStatusBanner(expiredDirect, fallback, now);

        Assert.True(banner.ShouldShow);
        Assert.Equal("对方自习中。", banner.Text);
    }

    [Fact]
    public void ResolveDirectMessageStatusBanner_PlainOnlineWithoutStatus_IsHidden()
    {
        var status = new SnAccountStatus
        {
            IsOnline = true,
            Attitude = StatusAttitude.Online,
            Type = StatusType.None,
            IsCustomized = false,
        };

        var banner = ChatComposerRules.ResolveDirectMessageStatusBanner(status);

        Assert.False(banner.ShouldShow);
    }

    [Fact]
    public void PointWkt_FormatAndParse_RoundTripsAccurately()
    {
        var wkt = ChatComposerRules.FormatPointWkt(35.658581, 139.745433);
        Assert.Equal("POINT (139.745433 35.658581)", wkt);

        var ok = ChatComposerRules.TryParsePointWkt(wkt, out var lat, out var lon);
        Assert.True(ok);
        Assert.Equal(35.658581, lat, 5);
        Assert.Equal(139.745433, lon, 5);

        var url = ChatComposerRules.BuildMapUrl(wkt, "东京塔", null);
        Assert.NotNull(url);
        Assert.Contains("mlat=35.658581", url);
        Assert.Contains("mlon=139.745433", url);
    }

    [Theory]
    [InlineData("POINT (200 35)")]
    [InlineData("POINT (120 95)")]
    [InlineData("LINESTRING (0 0, 1 1)")]
    [InlineData("")]
    public void TryParsePointWkt_InvalidInput_ReturnsFalse(string wkt)
    {
        Assert.False(ChatComposerRules.TryParsePointWkt(wkt, out _, out _));
    }

    [Theory]
    [InlineData("f8a9c12b", "f8a9c12b")]
    [InlineData("https://api.solian.app/drive/files/f8a9c12b", "f8a9c12b")]
    [InlineData("https://fs.solian.app/drive/files/f8a9c12b/download?inline=true", "f8a9c12b")]
    [InlineData("/drive/files/my-file-01?token=abc", "my-file-01")]
    public void ExtractDysonFileId_ExtractsCleanIdentifier(string raw, string expected)
    {
        Assert.Equal(expected, ChatComposerRules.ExtractDysonFileId(raw));
    }

    [Fact]
    public void AllFiveFeatureEmbeds_RoundTripThroughMessageMeta_AndSuppressEmptyFallbackText()
    {
        var surveyId = Guid.NewGuid();
        var fundId = Guid.NewGuid();
        var eventId = Guid.NewGuid();

        var embeds = new List<ChatComposeEmbed>
        {
            ChatComposerRules.BuildSurveyEmbed(new SnSurvey
            {
                Id = surveyId,
                Title = "周末聚餐投票",
                PublishedAt = DateTimeOffset.UtcNow,
            }),
            ChatComposerRules.BuildFundEmbed(new SnWalletFund
            {
                Id = fundId,
                Currency = "golds",
                TotalAmount = 88.5m,
                SplitType = 1,
                Message = "大吉大利",
            }),
            ChatComposerRules.BuildLocationEmbed(
                "秋叶原站",
                "东京都千代田区",
                ChatComposerRules.FormatPointWkt(35.698353, 139.773114)),
            ChatComposerRules.BuildCalendarEventEmbed(new SnUserCalendarEvent
            {
                Id = eventId,
                Title = "开发周会",
                Location = "语音频道",
                StartTime = new DateTimeOffset(2026, 12, 26, 14, 0, 0, TimeSpan.FromHours(8)),
            }),
            ChatComposerRules.BuildWorkStatusEmbed(
                title: "葬送的芙莉莲",
                domain: "anime",
                status: "watching",
                rating: 10,
                progress: 28,
                subtitle: "山田钟人 / 阿部司",
                note: "年度最喜欢奇幻番"),
        };

        var jsonPayloads = embeds.Select(static e => e.WirePayload).ToList();
        var msg = new SnChatMessage
        {
            Id = Guid.NewGuid(),
            Type = "text",
            Content = string.Empty,
            Meta = new Dictionary<string, JsonElement>
            {
                ["embeds"] = JsonSerializer.SerializeToElement(jsonPayloads, JsonDefaults.Options),
            },
        };

        var prepared = MessagePrepPipeline.PrepareSingle(msg);
        Assert.False(prepared.HasText);
        Assert.Equal(string.Empty, prepared.DisplayContent);

        var extracted = ChatComposerRules.ExtractMessageEmbeds(msg);
        Assert.Equal(5, extracted.Count);

        Assert.Equal("survey", extracted[0].Type);
        Assert.Equal(surveyId, extracted[0].EntityId);
        Assert.Equal("周末聚餐投票", extracted[0].Title);

        Assert.Equal("fund", extracted[1].Type);
        Assert.Equal(fundId, extracted[1].EntityId);
        Assert.Contains("88.5", extracted[1].Title);
        Assert.Contains("大吉大利", extracted[1].Subtitle);

        Assert.Equal("location", extracted[2].Type);
        Assert.Equal("秋叶原站", extracted[2].Title);
        Assert.NotNull(extracted[2].MapUrl);

        Assert.Equal("calendar_event", extracted[3].Type);
        Assert.Equal(eventId, extracted[3].EntityId);
        Assert.Equal("开发周会", extracted[3].Title);

        Assert.Equal("work_status", extracted[4].Type);
        Assert.Equal("葬送的芙莉莲", extracted[4].Title);
        Assert.Equal("作品状态 · 动画", extracted[4].BadgeText);
        Assert.Contains("★ 10/10", extracted[4].Subtitle);
        Assert.Contains("进度 28", extracted[4].Subtitle);
        Assert.Equal("年度最喜欢奇幻番", extracted[4].ExtraLine);
    }
}
