using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Tests;

public sealed class ChatNotificationPolicyTests
{
    private static readonly IReadOnlyList<string> NoKeywords = [];
    private static readonly ChatQuietHours NoQuietHours = new(false, new TimeSpan(23, 0, 0), new TimeSpan(8, 0, 0));
    private static readonly TimeSpan Noon = new(12, 0, 0);

    private static ChatNotificationRequest Request(
        bool globalEnabled = true,
        bool isViewingRoom = false,
        ChatMemberNotify? roomNotify = ChatMemberNotify.All,
        bool isMentioningMe = false,
        bool isEncrypted = false,
        string? plainText = "普通消息",
        IReadOnlyList<string>? keywords = null,
        ChatQuietHours? quietHours = null,
        TimeSpan? localTimeOfDay = null)
        => new(
            globalEnabled,
            isViewingRoom,
            roomNotify,
            isMentioningMe,
            isEncrypted,
            plainText,
            keywords ?? NoKeywords,
            quietHours ?? NoQuietHours,
            localTimeOfDay ?? Noon);

    [Fact]
    public void GlobalSwitchOffSuppressesEverythingIncludingKeywords()
    {
        var decision = ChatNotificationPolicy.Evaluate(Request(
            globalEnabled: false,
            keywords: new[] { "紧急" },
            plainText: "紧急情况"));

        Assert.False(decision.ShouldShow);
        Assert.Equal(ChatNotificationSuppressReason.GlobalOff, decision.Reason);
        Assert.Null(decision.MatchedKeyword);
    }

    [Fact]
    public void ViewingRoomSuppressesEvenOnKeywordHit()
    {
        var decision = ChatNotificationPolicy.Evaluate(Request(
            isViewingRoom: true,
            keywords: new[] { "紧急" },
            plainText: "紧急情况"));

        Assert.False(decision.ShouldShow);
        Assert.Equal(ChatNotificationSuppressReason.ViewingRoom, decision.Reason);
    }

    [Fact]
    public void KeywordHitBeatsQuietHoursAndMutedRoom()
    {
        var decision = ChatNotificationPolicy.Evaluate(Request(
            roomNotify: ChatMemberNotify.None,
            keywords: new[] { "紧急" },
            plainText: "这里有个紧急问题",
            quietHours: new ChatQuietHours(true, new TimeSpan(9, 0, 0), new TimeSpan(18, 0, 0)),
            localTimeOfDay: new TimeSpan(12, 0, 0)));

        Assert.True(decision.ShouldShow);
        Assert.Null(decision.Reason);
        Assert.Equal("紧急", decision.MatchedKeyword);
    }

    [Fact]
    public void KeywordMatchIsCaseInsensitiveAndEncryptedMessagesNeverMatch()
    {
        var hit = ChatNotificationPolicy.Evaluate(Request(
            roomNotify: ChatMemberNotify.None,
            keywords: new[] { "Deploy" },
            plainText: "please deploy now"));

        Assert.True(hit.ShouldShow);
        Assert.Equal("Deploy", hit.MatchedKeyword);

        var encrypted = ChatNotificationPolicy.Evaluate(Request(
            roomNotify: ChatMemberNotify.None,
            keywords: new[] { "Deploy" },
            isEncrypted: true,
            plainText: "please deploy now"));

        Assert.False(encrypted.ShouldShow);
        Assert.Equal(ChatNotificationSuppressReason.RoomMuted, encrypted.Reason);
        Assert.Null(encrypted.MatchedKeyword);
    }

    [Fact]
    public void QuietHoursSuppressWhenNoKeywordHit()
    {
        var decision = ChatNotificationPolicy.Evaluate(Request(
            quietHours: new ChatQuietHours(true, new TimeSpan(23, 0, 0), new TimeSpan(8, 0, 0)),
            localTimeOfDay: new TimeSpan(2, 0, 0)));

        Assert.False(decision.ShouldShow);
        Assert.Equal(ChatNotificationSuppressReason.QuietHours, decision.Reason);
    }

    [Fact]
    public void MutedRoomSuppressesWhenNoKeywordHit()
    {
        var decision = ChatNotificationPolicy.Evaluate(Request(roomNotify: ChatMemberNotify.None));

        Assert.False(decision.ShouldShow);
        Assert.Equal(ChatNotificationSuppressReason.RoomMuted, decision.Reason);
    }

    [Fact]
    public void MentionsOnlyRoomShowsOnlyWhenMentioningMe()
    {
        var mentioned = ChatNotificationPolicy.Evaluate(Request(
            roomNotify: ChatMemberNotify.Mentions,
            isMentioningMe: true));

        Assert.True(mentioned.ShouldShow);
        Assert.Null(mentioned.MatchedKeyword);

        var notMentioned = ChatNotificationPolicy.Evaluate(Request(
            roomNotify: ChatMemberNotify.Mentions,
            isMentioningMe: false));

        Assert.False(notMentioned.ShouldShow);
        Assert.Equal(ChatNotificationSuppressReason.MentionsOnly, notMentioned.Reason);
    }

    [Fact]
    public void AllAndUnknownRoomLevelsShow()
    {
        var all = ChatNotificationPolicy.Evaluate(Request(roomNotify: ChatMemberNotify.All));
        Assert.True(all.ShouldShow);
        Assert.Null(all.Reason);

        var unknown = ChatNotificationPolicy.Evaluate(Request(roomNotify: null));
        Assert.True(unknown.ShouldShow);
        Assert.Null(unknown.Reason);
    }
}
