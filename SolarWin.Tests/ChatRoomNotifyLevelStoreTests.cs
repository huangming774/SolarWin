using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class ChatRoomNotifyLevelStoreTests
{
    private static readonly Guid RoomId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid MemberId = Guid.Parse("66666666-6666-6666-6666-666666666666");

    [Fact]
    public void SetThenTryGetReturnsStoredMembership()
    {
        var store = new ChatRoomNotifyLevelStore();
        store.Set(RoomId, new ChatRoomMembership(ChatMemberNotify.Mentions, MemberId));

        Assert.True(store.TryGet(RoomId, out var membership));
        Assert.Equal(ChatMemberNotify.Mentions, membership.Notify);
        Assert.Equal(MemberId, membership.MemberId);
    }

    [Fact]
    public void UnknownRoomReturnsFalse()
    {
        var store = new ChatRoomNotifyLevelStore();

        Assert.False(store.TryGet(RoomId, out _));
    }

    [Fact]
    public void SetNotifyKeepsMemberIdAndIgnoresUnknownRoom()
    {
        var store = new ChatRoomNotifyLevelStore();
        store.Set(RoomId, new ChatRoomMembership(ChatMemberNotify.All, MemberId));

        store.SetNotify(RoomId, ChatMemberNotify.None);

        Assert.True(store.TryGet(RoomId, out var updated));
        Assert.Equal(ChatMemberNotify.None, updated.Notify);
        Assert.Equal(MemberId, updated.MemberId);

        var unknown = Guid.NewGuid();
        store.SetNotify(unknown, ChatMemberNotify.None);
        Assert.False(store.TryGet(unknown, out _));
    }

    [Fact]
    public void ClearDropsEverythingAndEmptyRoomIdIsIgnored()
    {
        var store = new ChatRoomNotifyLevelStore();
        store.Set(RoomId, new ChatRoomMembership(ChatMemberNotify.All, MemberId));
        store.Set(Guid.Empty, new ChatRoomMembership(ChatMemberNotify.None, MemberId));

        store.Clear();

        Assert.False(store.TryGet(RoomId, out _));
        Assert.False(store.TryGet(Guid.Empty, out _));
    }

    [Fact]
    public void ConcurrentWritesAndReadsDoNotThrow()
    {
        var store = new ChatRoomNotifyLevelStore();

        Parallel.For(0, 500, i =>
        {
            var roomId = Guid.NewGuid();
            store.Set(roomId, new ChatRoomMembership(ChatMemberNotify.Mentions, MemberId));
            store.TryGet(roomId, out _);
            store.SetNotify(roomId, ChatMemberNotify.None);
        });

        store.Clear();
        Assert.False(store.TryGet(RoomId, out _));
    }
}
