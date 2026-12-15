using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Tests;

public sealed class ChatSendTrackerTests
{
    private static readonly RoomSendQueue.Key Room = new(Guid.NewGuid(), 1, Guid.NewGuid());
    private static ChatSendTracker.Entry Echo(string id, bool encrypted = false) =>
        new(Room, new SnChatMessage { ChatRoomId = Room.Room, ClientMessageId = id, Content = "test" }, null, encrypted);

    [Fact]
    public void ReopenedRoomSeesFailureAndLateAcknowledgementWinsOverRetry()
    {
        var tracker = new ChatSendTracker();
        var first = Echo("one");
        Assert.True(tracker.TryReserve(first, out _));
        Assert.Empty(tracker.Snapshot(Room));
        Assert.True(tracker.Publish(first, ChatSendTracker.Status.Sending));
        Assert.Same(first, Assert.Single(tracker.Snapshot(Room)));

        var updates = new List<ChatSendTracker.Status>();
        tracker.Changed += row => updates.Add(row.State);
        Assert.True(tracker.Publish(first, ChatSendTracker.Status.Failed));
        Assert.Equal(ChatSendTracker.Status.Failed, Assert.Single(tracker.Snapshot(Room)).State);
        var retry = Echo("one");
        Assert.True(tracker.TryReserve(retry, out var previous));
        Assert.Same(first, previous);
        Assert.False(tracker.Publish(first, ChatSendTracker.Status.Accepted));
        Assert.True(tracker.Publish(retry, ChatSendTracker.Status.Sending));
        tracker.Confirm(Room, "one");
        Assert.False(tracker.Publish(retry, ChatSendTracker.Status.Failed));
        Assert.Empty(tracker.Snapshot(Room));
        Assert.Equal([ChatSendTracker.Status.Failed, ChatSendTracker.Status.Sending], updates);
    }

    [Fact]
    public void EncryptedFailureCannotBeRetriedAsPlaintextAndRejectedQueueRestoresIt()
    {
        var tracker = new ChatSendTracker();
        var first = Echo("secret", true);
        Assert.True(tracker.TryReserve(first, out _));
        Assert.True(tracker.Publish(first, ChatSendTracker.Status.Failed));
        Assert.False(tracker.TryReserve(Echo("secret"), out _));
        var retry = Echo("secret", true);
        Assert.True(tracker.TryReserve(retry, out var previous));
        tracker.UndoReserve(retry, previous);
        Assert.Same(first, Assert.Single(tracker.Snapshot(Room)));
    }

    [Fact]
    public void AccountSessionRoomAndClearingIsolatePendingSends()
    {
        var tracker = new ChatSendTracker();
        var first = Echo("one");
        Assert.True(tracker.TryReserve(first, out _));
        tracker.Publish(first, ChatSendTracker.Status.Sending);
        Assert.Empty(tracker.Snapshot(Room with { Account = Guid.NewGuid() }));
        Assert.Empty(tracker.Snapshot(Room with { Room = Guid.NewGuid() }));
        Assert.Empty(tracker.Snapshot(Room with { Session = 2 }));
        tracker.Clear(Guid.NewGuid());
        Assert.Single(tracker.Snapshot(Room));
        tracker.Clear();
        Assert.False(tracker.Publish(first, ChatSendTracker.Status.Failed));
        Assert.Empty(tracker.Snapshot(Room));
    }

    [Fact]
    public void RecentlyReopenedRoomSurvivesEvictionAndAccountClearDropsAllRooms()
    {
        var cache = new RoomWindowCache<object>(4);
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        for (var i = 0; i < 4; i++) cache.GetOrAdd(ids[i], _ => new object());
        Assert.True(cache.TryGetValue(ids[0], out var first));
        cache.GetOrAdd(ids[4], _ => new object());
        Assert.False(cache.TryGetValue(ids[1], out _));
        Assert.Same(first, cache.GetOrAdd(ids[0], _ => throw new Exception()));
        cache.Clear();
        foreach (var id in ids) Assert.False(cache.TryGetValue(id, out _));
    }

    [Fact]
    public void FullOutboxEvictsAcceptedEntriesButNeverDiscardsUnsentOrFailedMessages()
    {
        var tracker = new ChatSendTracker();
        var accepted = Echo("accepted-0");
        Assert.True(tracker.TryReserve(accepted, out _));
        Assert.True(tracker.Publish(accepted, ChatSendTracker.Status.Accepted));

        for (var i = 1; i < 199; i++)
        {
            var failed = Echo($"failed-{i}");
            Assert.True(tracker.TryReserve(failed, out _));
            Assert.True(tracker.Publish(failed, ChatSendTracker.Status.Failed));
        }

        // At capacity with 1 Accepted + 198 Failed: admitting a new send evicts only the Accepted row.
        var replacement = Echo("failed-199");
        Assert.True(tracker.TryReserve(replacement, out _));
        Assert.True(tracker.Publish(replacement, ChatSendTracker.Status.Failed));
        Assert.Null(tracker.Find(Room, "accepted-0"));

        // Now all 199 rows are Failed: a new send is rejected instead of discarding any failed message.
        Assert.False(tracker.TryReserve(Echo("overflow"), out _));
        Assert.Equal(199, tracker.Snapshot(Room).Length);
    }
}
