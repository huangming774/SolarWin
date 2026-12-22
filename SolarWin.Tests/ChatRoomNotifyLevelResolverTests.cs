using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Tests;

public sealed class ChatRoomNotifyLevelResolverTests
{
    private static readonly Guid Me = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid MyMemberId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid OtherMemberId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static ChatMemberTransmissionObject Projection(Guid accountId, Guid memberId, ChatMemberNotify notify)
        => new() { AccountId = accountId, Id = memberId, Notify = notify };

    private static SnChatMember Member(Guid accountId, Guid memberId, ChatMemberNotify notify)
        => new() { AccountId = accountId, Id = memberId, Notify = notify };

    [Fact]
    public void PayloadMembersWinOverCachedSources()
    {
        var resolved = ChatRoomNotifyLevelResolver.Resolve(
            Me,
            new[] { Projection(Me, MyMemberId, ChatMemberNotify.None) },
            new[] { Projection(Me, MyMemberId, ChatMemberNotify.All) },
            new[] { Member(Me, MyMemberId, ChatMemberNotify.Mentions) });

        Assert.NotNull(resolved);
        Assert.Equal(ChatMemberNotify.None, resolved!.Value.Notify);
        Assert.Equal(MyMemberId, resolved.Value.MemberId);
    }

    [Fact]
    public void CachedRoomMembersUsedWhenPayloadHasNoEntry()
    {
        var resolved = ChatRoomNotifyLevelResolver.Resolve(
            Me,
            new[] { Projection(Other, OtherMemberId, ChatMemberNotify.None) },
            new[] { Projection(Other, OtherMemberId, ChatMemberNotify.None), Projection(Me, MyMemberId, ChatMemberNotify.Mentions) },
            null);

        Assert.NotNull(resolved);
        Assert.Equal(ChatMemberNotify.Mentions, resolved!.Value.Notify);
        Assert.Equal(MyMemberId, resolved.Value.MemberId);
    }

    [Fact]
    public void CachedMemberListUsedLastAndCarriesMemberId()
    {
        var resolved = ChatRoomNotifyLevelResolver.Resolve(
            Me,
            null,
            null,
            new[] { Member(Other, OtherMemberId, ChatMemberNotify.All), Member(Me, MyMemberId, ChatMemberNotify.None) });

        Assert.NotNull(resolved);
        Assert.Equal(ChatMemberNotify.None, resolved!.Value.Notify);
        Assert.Equal(MyMemberId, resolved.Value.MemberId);
    }

    [Fact]
    public void ReturnsNullWhenMyRecordIsMissing()
    {
        Assert.Null(ChatRoomNotifyLevelResolver.Resolve(
            Me,
            null,
            new[] { Projection(Other, OtherMemberId, ChatMemberNotify.All) },
            new[] { Member(Other, OtherMemberId, ChatMemberNotify.All) }));
    }

    [Fact]
    public void ReturnsNullWhenAccountIdIsEmpty()
    {
        Assert.Null(ChatRoomNotifyLevelResolver.Resolve(
            Guid.Empty,
            new[] { Projection(Me, MyMemberId, ChatMemberNotify.All) },
            null,
            null));
    }
}
