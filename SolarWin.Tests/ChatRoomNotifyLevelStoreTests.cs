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
    public void SetNotifyKeepsExistingMemberIdUpsertsUnseededRoomAndIgnoresEmptyRoomId()
    {
        var store = new ChatRoomNotifyLevelStore();
        store.Set(RoomId, new ChatRoomMembership(ChatMemberNotify.All, MemberId));

        store.SetNotify(RoomId, ChatMemberNotify.None);

        Assert.True(store.TryGet(RoomId, out var updated));
        Assert.Equal(ChatMemberNotify.None, updated.Notify);
        Assert.Equal(MemberId, updated.MemberId);

        var unseeded = Guid.NewGuid();
        store.SetNotify(unseeded, ChatMemberNotify.Mentions);
        Assert.True(store.TryGet(unseeded, out var upserted));
        Assert.Equal(ChatMemberNotify.Mentions, upserted.Notify);
        Assert.Equal(Guid.Empty, upserted.MemberId);

        store.SetNotify(Guid.Empty, ChatMemberNotify.None);
        Assert.False(store.TryGet(Guid.Empty, out _));
    }

    [Fact]
    public void ClearDropsEverythingAndEmptyRoomIdIsIgnoredBeforeClear()
    {
        var store = new ChatRoomNotifyLevelStore();
        store.Set(RoomId, new ChatRoomMembership(ChatMemberNotify.All, MemberId));
        store.Set(Guid.Empty, new ChatRoomMembership(ChatMemberNotify.None, MemberId));
        store.SetNotify(Guid.Empty, ChatMemberNotify.Mentions);

        Assert.True(store.TryGet(RoomId, out var beforeClear));
        Assert.Equal(ChatMemberNotify.All, beforeClear.Notify);
        Assert.Equal(MemberId, beforeClear.MemberId);
        Assert.False(store.TryGet(Guid.Empty, out _));

        store.Clear();

        Assert.False(store.TryGet(RoomId, out _));
        Assert.False(store.TryGet(Guid.Empty, out _));
    }

    [Fact]
    public void ConcurrentWritesAndReadsPreserveSeededAndUpsertedRoomsUntilCleared()
    {
        var store = new ChatRoomNotifyLevelStore();
        var seededRooms = Enumerable.Range(0, 250).Select(_ => Guid.NewGuid()).ToArray();
        var unseededRooms = Enumerable.Range(0, 250).Select(_ => Guid.NewGuid()).ToArray();

        Parallel.For(0, seededRooms.Length, i =>
        {
            var seededId = seededRooms[i];
            store.Set(seededId, new ChatRoomMembership(ChatMemberNotify.Mentions, MemberId));
            Assert.True(store.TryGet(seededId, out _));
            store.SetNotify(seededId, ChatMemberNotify.None);

            var unseededId = unseededRooms[i];
            store.SetNotify(unseededId, ChatMemberNotify.Mentions);

            store.Set(Guid.Empty, new ChatRoomMembership(ChatMemberNotify.All, MemberId));
            store.SetNotify(Guid.Empty, ChatMemberNotify.None);
        });

        Assert.False(store.TryGet(Guid.Empty, out _));
        foreach (var seededId in seededRooms)
        {
            Assert.True(store.TryGet(seededId, out var membership));
            Assert.Equal(ChatMemberNotify.None, membership.Notify);
            Assert.Equal(MemberId, membership.MemberId);
        }

        foreach (var unseededId in unseededRooms)
        {
            Assert.True(store.TryGet(unseededId, out var membership));
            Assert.Equal(ChatMemberNotify.Mentions, membership.Notify);
            Assert.Equal(Guid.Empty, membership.MemberId);
        }

        store.Clear();

        Assert.All(seededRooms, id => Assert.False(store.TryGet(id, out _)));
        Assert.All(unseededRooms, id => Assert.False(store.TryGet(id, out _)));
    }
}
