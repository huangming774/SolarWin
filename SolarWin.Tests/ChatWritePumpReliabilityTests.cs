using Xunit.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SolarWin.Data;
using SolarWin.Data.Entities;
using SolarWin.Models;

namespace SolarWin.Tests;

public sealed class ChatWritePumpReliabilityTests
{
    private readonly ITestOutputHelper _output;

    public ChatWritePumpReliabilityTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task RetractionRemovesPayloadAndSurvivesHistoryBackfill()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var account = Guid.NewGuid();
        var room = Guid.NewGuid();
        var id = Guid.NewGuid();
        await fixture.PrepareAsync(account);
        await using var pump = new ChatWritePump(fixture);
        var live = Message(room, id, "private body", sequence: 9);
        live.Attachments = [new SnCloudFile { Id = "private-file" }];
        await pump.EnqueueAsync(new UpsertMessageOp(room, live, ChatMessageSource.Ws));
        await pump.EnqueueAsync(new UpsertMessageOp(room, new SnChatMessage
        {
            Id = id,
            ChatRoomId = room,
            DeletedAt = DateTimeOffset.UtcNow,
        }, ChatMessageSource.Ws));
        await pump.CompleteAndDrainAsync();

        pump.EnsureRunning();
        await pump.EnqueueAsync(new UpsertMessagesBatchOp(room, [live], ChatMessageSource.Api));
        await pump.CompleteAndDrainAsync();

        await using var db = fixture.CreateDbContext(account);
        var row = Assert.Single(await db.Messages.AsNoTracking().ToListAsync());
        Assert.NotNull(row.DeletedAt);
        Assert.Equal(9, row.RoomSequence);
        Assert.Equal("（已删除）", row.Content);
        Assert.Null(ChatMessageMapper.ToDto(row).Attachments);
    }

    [Fact]
    public async Task SyncRepairClearsOnlyAfterReplayCommits()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var account = Guid.NewGuid();
        var room = Guid.NewGuid();
        await fixture.PrepareAsync(account);
        await using var pump = new ChatWritePump(fixture);
        var operation = new UpsertMessagesBatchOp(room,
            [Message(room, Guid.NewGuid(), "recover me")], ChatMessageSource.Api);
        fixture.FailReady();
        await pump.EnqueueAsync(operation);
        await pump.CompleteAndDrainAsync();
        var target = Assert.Single(pump.PendingSyncRepairs);
        Assert.Equal(room, target.RoomId);

        fixture.Bind(account);
        pump.EnsureRunning();
        await pump.EnqueueAsync(operation with { CompletesRepair = target });
        await pump.CompleteAndDrainAsync();

        Assert.Empty(pump.PendingSyncRepairs);
        await using var db = fixture.CreateDbContext(account);
        Assert.Equal("recover me", Assert.Single(await db.Messages.AsNoTracking().ToListAsync()).Content);
    }

    [Fact]
    public async Task FullQueue_DeleteWaitsAndStillLands()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);
        await using (var db = fixture.CreateDbContext(accountId))
        {
            db.Messages.Add(NewRow(roomId, messageId, "doomed"));
            await db.SaveChangesAsync();
        }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BlockReady(entered);
        await using var pump = new ChatWritePump(fixture);
        pump.EnsureRunning();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        for (var i = 0; i < ChatWritePump.QueueCapacity; i++)
        {
            await pump.EnqueueAsync(new UpdateRoomReadOp(Guid.NewGuid(), i, UnreadCount: 1));
        }

        Assert.Equal(ChatWritePump.QueueCapacity, pump.QueueDepth);
        var delete = pump.EnqueueAsync(new DeleteMessageOp(roomId, messageId));
        Assert.False(delete.IsCompleted);

        fixture.ReleaseReady();
        await delete.AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        await pump.CompleteAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(30));

        await using var after = fixture.CreateDbContext(accountId);
        Assert.Empty(await after.Messages.AsNoTracking().ToListAsync());
        var full = pump.GetLoadSnapshot();
        Report("queue-full delete", full);
        Assert.True(full.BackpressureSamples > 0);
        Assert.Equal(0, pump.DroppedTotal);
    }

    [Fact]
    public async Task ClosedWriterCannotWriteIntoTheNextAccount()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        await fixture.PrepareAsync(first);
        await fixture.PrepareAsync(second);
        fixture.Bind(first);

        await using var pump = new ChatWritePump(fixture);
        var writer = pump.OpenWriter();
        Assert.Equal(first, writer.AccountId);
        await writer.EnqueueAsync(new UpsertMessageOp(
            roomId,
            Message(roomId, Guid.NewGuid(), "secret"),
            ChatMessageSource.Api));
        await pump.CompleteAndDrainAsync();
        Assert.True(writer.IsClosed);

        fixture.Bind(second);
        pump.EnsureRunning();
        var current = pump.CurrentWriter;
        Assert.NotNull(current);
        Assert.Equal(second, current!.AccountId);
        Assert.NotEqual(writer.Generation, current.Generation);

        await writer.EnqueueAsync(new UpsertMessageOp(
            roomId,
            Message(roomId, Guid.NewGuid(), "late"),
            ChatMessageSource.Api));
        await pump.EnqueueAsync(new UpsertMessageOp(
            roomId,
            Message(roomId, Guid.NewGuid(), "belongs-to-second"),
            ChatMessageSource.Api));
        await pump.CompleteAndDrainAsync();

        await using (var secondDb = fixture.CreateDbContext(second))
        {
            var texts = await secondDb.Messages.AsNoTracking().Select(row => row.Content).ToListAsync();
            Assert.Equal(new[] { "belongs-to-second" }, texts);
        }

        fixture.Bind(first);
        await using var firstDb = fixture.CreateDbContext(first);
        Assert.Equal("secret", Assert.Single(await firstDb.Messages.AsNoTracking().ToListAsync()).Content);
    }

    [Fact]
    public async Task DrainingCannotOpenAnotherWriterEvenIfTheCallerCancels()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BlockReady(entered);
        await using var pump = new ChatWritePump(fixture);
        var oldWriter = pump.OpenWriter();
        try
        {
            await oldWriter.EnqueueAsync(new UpsertMessageOp(
                roomId, Message(roomId, Guid.NewGuid(), "accepted"), ChatMessageSource.Ws));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            using var canceledWait = new CancellationTokenSource();
            var drain = pump.CompleteAndDrainAsync(canceledWait.Token);
            Assert.True(oldWriter.IsClosed);
            await canceledWait.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drain);

            pump.EnsureRunning();
            Assert.Null(pump.CurrentWriter);
            Assert.Throws<InvalidOperationException>(() => pump.OpenWriter());
            await oldWriter.EnqueueAsync(new UpsertMessageOp(
                roomId, Message(roomId, Guid.NewGuid(), "late"), ChatMessageSource.Ws));
        }
        finally
        {
            fixture.ReleaseReady();
        }

        await pump.CompleteAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Throws<InvalidOperationException>(() => pump.OpenWriter());
        pump.EnsureRunning();
        Assert.NotEqual(oldWriter.Generation, pump.OpenWriter().Generation);
        await using var db = fixture.CreateDbContext(accountId);
        Assert.Equal("accepted", Assert.Single(await db.Messages.AsNoTracking().ToListAsync()).Content);
    }

    [Fact]
    public async Task BusyRetryStaysInPlaceSoANewerUpsertIsNotOverwritten()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);
        var busy = new BusySaveInterceptor { FailuresRemaining = 1 };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        busy.FirstEntered = entered;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        busy.ReleaseFirst = release;
        var factory = new PumpFactory(fixture, busy);

        await using var pump = new ChatWritePump(factory);
        var firstWrite = pump.EnqueueAsync(new UpsertMessageOp(
            roomId,
            Message(roomId, messageId, "old"),
            ChatMessageSource.Api));
        await firstWrite;
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await pump.EnqueueAsync(new UpsertMessageOp(
            roomId,
            Message(roomId, messageId, "new"),
            ChatMessageSource.Api));
        release.TrySetResult();
        await pump.CompleteAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(10));

        await using var db = fixture.CreateDbContext(accountId);
        Assert.Equal("new", Assert.Single(await db.Messages.AsNoTracking().ToListAsync()).Content);
        Assert.True(busy.Attempts >= 2);
        Assert.Equal(0, pump.BatchesFailed);
    }

    [Fact]
    public async Task BusyRetriesExhausted_RecordRepairAndDoNotCommit()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);
        await using (var db = fixture.CreateDbContext(accountId))
        {
            db.Messages.Add(NewRow(roomId, messageId, "seeded"));
            await db.SaveChangesAsync();
        }

        var busy = new BusySaveInterceptor { FailuresRemaining = 20 };
        var factory = new PumpFactory(fixture, busy);
        await using var pump = new ChatWritePump(factory);
        await pump.EnqueueAsync(new UpsertMessageOp(
            roomId,
            Message(roomId, messageId, "should-roll-back"),
            ChatMessageSource.Api));
        await pump.CompleteAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(10));

        await using var after = fixture.CreateDbContext(accountId);
        Assert.Equal("seeded", Assert.Single(await after.Messages.AsNoTracking().ToListAsync()).Content);
        Assert.Equal(1, pump.BatchesFailed);
        Assert.Equal(0, pump.BatchesSucceeded);
        Assert.Equal(ChatWritePump.BusyRetryLimit + 1, busy.Attempts);
        var repair = Assert.Single(pump.DrainPendingSyncRepairs());
        Assert.Equal(accountId, repair.AccountId);
        Assert.Equal(roomId, repair.RoomId);
        Assert.Empty(pump.DrainPendingSyncRepairs());
    }

    [Fact]
    public async Task CleanupFailureDoesNotReplayTheCommittedBatch()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);
        var enqueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new PumpFactory(fixture)
        {
            WaitBeforeReady = enqueued.Task,
            FailCreatesAfterFirstSave = true,
        };

        await using var pump = new ChatWritePump(factory);
        await pump.EnqueueAsync(new UpsertMessageOp(
            roomId,
            Message(roomId, messageId, "kept"),
            ChatMessageSource.Api)
        {
            CommitResult = committed,
        });
        enqueued.TrySetResult();

        Assert.True(await committed.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        await pump.WaitForCleanupAsync().WaitAsync(TimeSpan.FromSeconds(15));
        await pump.CompleteAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(10));

        await using var db = fixture.CreateDbContext(accountId);
        Assert.Equal("kept", Assert.Single(await db.Messages.AsNoTracking().ToListAsync()).Content);
        Assert.Equal(1, pump.BatchesSucceeded);
        Assert.Equal(0, pump.BatchesFailed);
        Assert.Equal(1, pump.CleanupFailed);
        Assert.Contains(pump.PendingSyncRepairs, target => target.AccountId == accountId && target.RoomId == Guid.Empty);
    }

    [Fact]
    public async Task RejectedEnqueueOnClosedWriter_CompletesCommitResultWithFalse()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);

        await using var pump = new ChatWritePump(fixture);
        var writer = pump.OpenWriter();
        await pump.CompleteAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(writer.IsClosed);

        var writerReceipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await writer.EnqueueAsync(new UpdateRoomReadOp(roomId, 10, 0) { CommitResult = writerReceipt });
        Assert.False(await writerReceipt.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        var stoppedPumpReceipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await pump.EnqueueAsync(new UpdateRoomReadOp(roomId, 11, 0) { CommitResult = stoppedPumpReceipt });
        if (stoppedPumpReceipt.Task.IsCompleted)
        {
            Assert.False(await stoppedPumpReceipt.Task);
        }
    }

    [Fact]
    public void ReadCursorDoesNotCrossDeleteAndRebuild()
    {
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var merged = ChatWritePump.CoalesceBatch(
        [
            new UpdateRoomReadOp(roomId, 50, 4) { AccountId = accountId },
            new DeleteRoomListOp(roomId) { AccountId = accountId },
            new UpsertRoomOp(new SnChatRoom { Id = roomId, Name = "rebuilt" }, null, ChatMessageSource.Api)
            {
                AccountId = accountId,
            },
            new UpdateRoomReadOp(roomId, 2, 0) { AccountId = accountId },
        ]);

        var reads = merged.OfType<UpdateRoomReadOp>().ToList();
        Assert.Equal(2, reads.Count);
        Assert.Equal(50, reads[0].LastReadSequence);
        Assert.Equal(2, reads[1].LastReadSequence);
    }

    [Fact]
    public async Task NewerUnreadSurvivesWhenChangeTimeEqualsMessageTime()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var when = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        await fixture.PrepareAsync(accountId);
        await using (var db = fixture.CreateDbContext(accountId))
        {
            db.Rooms.Add(new ChatRoomEntity
            {
                RoomId = roomId,
                Name = "read through 41",
                LastActivity = when,
                LastMessageAt = when,
                LastMessageSequence = 41,
                LastReadSequence = 41,
                UnreadCount = 0,
                SyncedAt = when,
                Source = ChatMessageSource.Api,
            });
            await db.SaveChangesAsync();
        }

        await using var pump = new ChatWritePump(fixture);
        var message = Message(roomId, Guid.NewGuid(), "forty-two", sequence: 42);
        message.CreatedAt = when;
        await pump.EnqueueAsync(new UpdateRoomPreviewOp(roomId, message, UnreadCount: 1, LastActivity: when)
        {
            MessageSequence = 42,
            ChangedAt = when,
        });
        await pump.CompleteAndDrainAsync();

        await using var after = fixture.CreateDbContext(accountId);
        var row = Assert.Single(await after.Rooms.AsNoTracking().ToListAsync());
        Assert.Equal(42, row.LastMessageSequence);
        Assert.Equal(41, row.LastReadSequence);
        Assert.Equal(1, row.UnreadCount);
    }

    [Fact]
    public async Task MarkAllReadRollsBackEveryRoomAndRetainsNewerUnread()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var requestedAt = DateTimeOffset.UtcNow;
        var roomIds = Enumerable.Range(0, 205).Select(_ => Guid.NewGuid()).ToArray();
        var newerRoom = roomIds[0];
        await fixture.PrepareAsync(accountId);
        await using (var db = fixture.CreateDbContext(accountId))
        {
            db.Rooms.AddRange(roomIds.Select(id => new ChatRoomEntity
            {
                RoomId = id,
                Name = id == roomIds[^1] ? "fail-read" : "room",
                LastMessageSequence = id == newerRoom ? 42 : 41,
                LastMessageAt = requestedAt.AddSeconds(-1),
                LastActivity = requestedAt,
                LastReadSequence = 40,
                UnreadCount = 1,
                SyncedAt = requestedAt,
                Source = ChatMessageSource.Api,
            }));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER test_mark_read_failure BEFORE UPDATE ON chat_rooms
                WHEN NEW.Name = 'fail-read' AND NEW.UnreadCount = 0
                BEGIN SELECT RAISE(ABORT, 'mark-all failure'); END;
                """);
        }

        await using var pump = new ChatWritePump(fixture);
        var operation = new MarkRoomsReadOp(roomIds.Select(id => (id, 41L)).ToArray(), requestedAt);
        var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await pump.EnqueueAsync(operation with { CommitResult = failed });
        Assert.False(await failed.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        await pump.CompleteAndDrainAsync();

        await using (var db = fixture.CreateDbContext(accountId))
        {
            Assert.All(await db.Rooms.AsNoTracking().ToListAsync(), room =>
            {
                Assert.Equal(40, room.LastReadSequence);
                Assert.Equal(1, room.UnreadCount);
            });
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER test_mark_read_failure");
        }

        pump.EnsureRunning();
        var succeeded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await pump.EnqueueAsync(operation with { CommitResult = succeeded });
        Assert.True(await succeeded.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        await pump.CompleteAndDrainAsync();

        await using var after = fixture.CreateDbContext(accountId);
        Assert.All(await after.Rooms.AsNoTracking().ToListAsync(), room =>
        {
            Assert.Equal(41, room.LastReadSequence);
            Assert.Equal(room.RoomId == newerRoom ? 1 : 0, room.UnreadCount);
        });
    }

    [Fact]
    public void CoalescingPreservesReadOperationWithCommitReceipt()
    {
        var roomId = Guid.NewGuid();
        var first = new UpdateRoomReadOp(roomId, 41) { CommitResult = new TaskCompletionSource<bool>() };
        var later = new UpdateRoomReadOp(roomId, 42);
        var batch = ChatWritePump.CoalesceBatch([first, later]);
        Assert.Collection(batch, operation => Assert.Same(first, operation), operation => Assert.Same(later, operation));
    }

    [Fact]
    public async Task HistoryPageDoesNotOverwriteNewerRealtime()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);
        await using var pump = new ChatWritePump(fixture);
        var live = Message(roomId, messageId, "live", sequence: 10);
        live.UpdatedAt = DateTimeOffset.UtcNow;
        var stale = Message(roomId, messageId, "stale page", sequence: 4);
        stale.UpdatedAt = live.UpdatedAt.Value.AddMinutes(-5);
        await pump.EnqueueAsync(new UpsertMessageOp(roomId, live, ChatMessageSource.Ws));
        await pump.EnqueueAsync(new UpsertMessagesBatchOp(roomId, [stale], ChatMessageSource.Api));
        await pump.CompleteAndDrainAsync();

        await using var db = fixture.CreateDbContext(accountId);
        Assert.Equal("live", Assert.Single(await db.Messages.AsNoTracking().ToListAsync()).Content);
    }

    [Fact]
    public async Task MessagesWithoutAnIdentityAreIgnoredButOptimisticMessagesSurvive()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);
        await using var pump = new ChatWritePump(fixture);
        await pump.EnqueueAsync(new UpsertMessageOp(
            roomId, new SnChatMessage { ChatRoomId = roomId }, ChatMessageSource.Ws));
        var optimistic = Message(roomId, Guid.Empty, "pending");
        optimistic.ClientMessageId = "pending-id";
        await pump.EnqueueAsync(new UpsertMessageOp(roomId, optimistic, ChatMessageSource.Ws));
        await pump.CompleteAndDrainAsync();

        await using var db = fixture.CreateDbContext(accountId);
        var row = Assert.Single(await db.Messages.AsNoTracking().ToListAsync());
        Assert.Equal("pending-id", row.ClientMessageId);
        Assert.Equal("pending", row.Content);
    }

    [Fact]
    public async Task HistorySnapshotsPreservePersistedEditsAndAttachmentsAtTheSameSequence()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await fixture.PrepareAsync(accountId);
        await using var pump = new ChatWritePump(fixture);
        var live = Message(roomId, messageId, "edited", sequence: 10);
        live.CreatedAt = now.AddMinutes(-1);
        live.EditedAt = now;
        live.Attachments = [new SnCloudFile { Id = "file" }];
        await pump.EnqueueAsync(new UpsertMessageOp(roomId, live, ChatMessageSource.Ws));
        await pump.CompleteAndDrainAsync();

        pump.EnsureRunning();
        var stale = Message(roomId, messageId, "original", sequence: 10);
        stale.CreatedAt = live.CreatedAt;
        var partial = Message(roomId, messageId, "edited", sequence: 10);
        partial.CreatedAt = live.CreatedAt;
        partial.UpdatedAt = now;
        partial.Attachments = [];
        await pump.EnqueueAsync(new UpsertMessagesBatchOp(roomId, [stale, partial], ChatMessageSource.Api));
        await pump.CompleteAndDrainAsync();

        await using var db = fixture.CreateDbContext(accountId);
        var persisted = ChatMessageMapper.ToDto(Assert.Single(await db.Messages.AsNoTracking().ToListAsync()));
        Assert.Equal("edited", persisted.Content);
        Assert.Equal(now, persisted.EditedAt);
        Assert.Equal("file", Assert.Single(persisted.Attachments!).Id);
    }

    [Fact]
    public async Task SameRevisionHistoryKeepsEditAndDoesNotDropOmittedAttachments()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var revision = DateTimeOffset.UtcNow;
        await fixture.PrepareAsync(accountId);
        await using var pump = new ChatWritePump(fixture);
        var live = Message(roomId, messageId, "edited", sequence: 8);
        live.UpdatedAt = revision;
        live.EditedAt = revision;
        live.Attachments = [new SnCloudFile { Id = "file" }];
        await pump.EnqueueAsync(new UpsertMessageOp(roomId, live, ChatMessageSource.Ws));
        await pump.CompleteAndDrainAsync();

        pump.EnsureRunning();
        var history = Message(roomId, messageId, "original", sequence: 8);
        history.UpdatedAt = revision;
        history.CreatedAt = revision.AddMinutes(-2);
        await pump.EnqueueAsync(new UpsertMessagesBatchOp(roomId, [history], ChatMessageSource.Api));
        await pump.CompleteAndDrainAsync();

        await using var db = fixture.CreateDbContext(accountId);
        var persisted = ChatMessageMapper.ToDto(Assert.Single(await db.Messages.AsNoTracking().ToListAsync()));
        Assert.Equal("edited", persisted.Content);
        Assert.Equal(revision, persisted.EditedAt);
        Assert.Equal("file", Assert.Single(persisted.Attachments!).Id);
    }

    [Fact]
    public async Task MessageWithoutIdentityIsNotStored()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);
        await using var pump = new ChatWritePump(fixture);
        var blank = Message(Guid.NewGuid(), Guid.Empty, string.Empty);
        blank.ClientMessageId = null;
        await pump.EnqueueAsync(new UpsertMessageOp(blank.ChatRoomId, blank, ChatMessageSource.Ws));
        await pump.CompleteAndDrainAsync();

        await using var db = fixture.CreateDbContext(accountId);
        Assert.Empty(await db.Messages.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task RemoveMissingSnapshotStaysOneAtomicReplace()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var keptA = Guid.NewGuid();
        var keptB = Guid.NewGuid();
        var dropped = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);
        await using (var db = fixture.CreateDbContext(accountId))
        {
            db.Rooms.Add(new ChatRoomEntity
            {
                RoomId = dropped,
                LastActivity = DateTimeOffset.UtcNow,
                SyncedAt = DateTimeOffset.UtcNow,
                Source = ChatMessageSource.Api,
            });
            await db.SaveChangesAsync();
        }

        await using var pump = new ChatWritePump(fixture);
        await pump.EnqueueAsync(new UpsertRoomsBatchOp(
            [
                (new SnChatRoom { Id = keptA, Name = "a" }, null),
                (new SnChatRoom { Id = keptB, Name = "b" }, null),
            ],
            ChatMessageSource.Api,
            RemoveMissing: true));
        await pump.CompleteAndDrainAsync();

        await using var after = fixture.CreateDbContext(accountId);
        var ids = await after.Rooms.AsNoTracking().Select(room => room.RoomId).ToListAsync();
        Assert.Contains(keptA, ids);
        Assert.Contains(keptB, ids);
        Assert.DoesNotContain(dropped, ids);
    }

    [Fact]
    public async Task LargeHistoryPageIsSplitByRowBudget()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);
        var page = new List<SnChatMessage>(450);
        for (var i = 0; i < 450; i++)
        {
            page.Add(Message(roomId, Guid.NewGuid(), "page-" + i, sequence: i + 1));
        }

        await using var pump = new ChatWritePump(fixture);
        var before = pump.BatchesSucceeded;
        await pump.EnqueueAsync(new UpsertMessagesBatchOp(roomId, page, ChatMessageSource.Api));
        await pump.CompleteAndDrainAsync();

        await using var db = fixture.CreateDbContext(accountId);
        Assert.Equal(450, await db.Messages.CountAsync());
        var commits = pump.BatchesSucceeded - before;
        Assert.InRange(commits, 3, 6);
    }

    [Fact]
    public async Task CleanupSliceYieldsToARealtimeWrite()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var oldId = Guid.NewGuid();
        var liveId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);
        await using (var db = fixture.CreateDbContext(accountId))
        {
            db.Messages.Add(new ChatMessageEntity
            {
                RowId = Guid.NewGuid(),
                RoomId = roomId,
                MessageId = oldId,
                RoomSequence = 1,
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-91),
                SyncedAt = DateTimeOffset.UtcNow.AddDays(-91),
                Type = "text",
                Content = "old",
                SenderId = Guid.NewGuid(),
                Source = ChatMessageSource.Api,
            });
            await db.SaveChangesAsync();
        }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var trace = new List<string>();
        var factory = new PumpFactory(fixture) { Trace = trace };
        factory.OnCreate = created =>
        {
            if (created != 1)
            {
                return;
            }

            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        await using var pump = new ChatWritePump(factory);
        pump.EnsureRunning();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await pump.EnqueueAsync(new UpsertMessageOp(
            roomId,
            Message(roomId, liveId, "live"),
            ChatMessageSource.Ws));
        release.Set();
        await pump.WaitForCleanupAsync().WaitAsync(TimeSpan.FromSeconds(15));
        await pump.CompleteAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(15));

        var saveAt = trace.IndexOf("save");
        Assert.True(saveAt > 0, string.Join(",", trace));
        Assert.Contains("cleanup", trace.Skip(saveAt + 1));
        await using var after = fixture.CreateDbContext(accountId);
        var contents = await after.Messages.AsNoTracking().Select(row => row.Content).ToListAsync();
        Assert.Contains("live", contents);
        Assert.DoesNotContain("old", contents);
    }

    [Fact]
    public async Task ThreeLoads_ReportEnqueueToCommitAndRowRate()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);
        await using var pump = new ChatWritePump(fixture);
        var roomId = Guid.NewGuid();

        for (var i = 0; i < 20; i++)
        {
            await pump.EnqueueAsync(new UpsertMessageOp(
                roomId,
                Message(roomId, Guid.NewGuid(), "sporadic-" + i),
                ChatMessageSource.Ws));
            await Task.Delay(5);
        }

        await pump.CompleteAndDrainAsync();
        var sporadic = pump.GetLoadSnapshot();
        var sporadicCommits = pump.BatchesSucceeded;
        Report("sporadic", sporadic, sporadicCommits);
        pump.ResetLoadSamples();

        pump.EnsureRunning();
        for (var i = 0; i < 200; i++)
        {
            await pump.EnqueueAsync(new UpsertMessageOp(
                roomId,
                Message(roomId, Guid.NewGuid(), "catchup-" + i),
                ChatMessageSource.Api));
        }

        await pump.CompleteAndDrainAsync();
        var catchUp = pump.GetLoadSnapshot();
        var catchUpCommits = pump.BatchesSucceeded - sporadicCommits;
        Report("catch-up", catchUp, catchUpCommits);
        Assert.InRange(catchUpCommits, 1, 40);
        pump.ResetLoadSamples();

        pump.EnsureRunning();
        var page = new List<SnChatMessage>(80);
        for (var i = 0; i < 80; i++)
        {
            page.Add(Message(roomId, Guid.NewGuid(), "page-" + i));
        }

        await pump.EnqueueAsync(new UpsertMessagesBatchOp(roomId, page, ChatMessageSource.Api));
        for (var i = 0; i < 30; i++)
        {
            await pump.EnqueueAsync(new UpsertMessageOp(
                roomId,
                Message(roomId, Guid.NewGuid(), "live-" + i),
                ChatMessageSource.Ws));
        }

        await pump.CompleteAndDrainAsync();
        var mixed = pump.GetLoadSnapshot();
        Report("history+realtime", mixed, pump.BatchesSucceeded - sporadicCommits - catchUpCommits);

        await using var db = fixture.CreateDbContext(accountId);
        Assert.Equal(20 + 200 + 80 + 30, await db.Messages.CountAsync());
        Assert.True(sporadic.EnqueueToCommitSamples > 0);
        Assert.True(catchUp.RowsWritten >= 200);
        Assert.True(mixed.RowsWritten >= 110);
        Assert.Equal(0, pump.BatchesFailed);
    }

    private void Report(string name, ChatWritePumpLoadSnapshot snapshot, long commits = 0)
    {
        _output.WriteLine(
            $"{name}: samples={snapshot.EnqueueToCommitSamples} " +
            $"p95={snapshot.EnqueueToCommitP95.TotalMilliseconds:0.###}ms " +
            $"p99={snapshot.EnqueueToCommitP99.TotalMilliseconds:0.###}ms " +
            $"rows/s={snapshot.RowsPerSecond:0.#} " +
            $"commits={commits} " +
            $"backpressureSamples={snapshot.BackpressureSamples} " +
            $"backpressureP95={snapshot.BackpressureP95.TotalMilliseconds:0.###}ms");
    }

    private static SnChatMessage Message(Guid roomId, Guid messageId, string content, long sequence = 1)
        => new()
        {
            ChatRoomId = roomId,
            Id = messageId,
            RoomSequence = sequence,
            Type = "text",
            Content = content,
            SenderId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
        };

    private static ChatMessageEntity NewRow(Guid roomId, Guid messageId, string content)
        => new()
        {
            RowId = Guid.NewGuid(),
            RoomId = roomId,
            MessageId = messageId,
            RoomSequence = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            SyncedAt = DateTimeOffset.UtcNow,
            Type = "text",
            Content = content,
            SenderId = Guid.NewGuid(),
            Source = ChatMessageSource.Api,
        };

    private sealed class BusySaveInterceptor : SaveChangesInterceptor
    {
        private int _attempts;

        public int FailuresRemaining { get; set; }

        public int Attempts => Volatile.Read(ref _attempts);

        public TaskCompletionSource? FirstEntered { get; set; }

        public TaskCompletionSource? ReleaseFirst { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            if (attempt == 1 && FirstEntered is not null)
            {
                FirstEntered.TrySetResult();
                if (ReleaseFirst is not null)
                {
                    await ReleaseFirst.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new SqliteException("database is locked", 5);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class PumpFactory : IAccountDbContextFactory
    {
        private readonly SolarWinEfSqliteRegressionFixture _inner;
        private readonly BusySaveInterceptor? _busy;
        private readonly int? _failCreatesAfter;
        private int _creates;
        private int _failFutureCreates;

        public Action<int>? OnCreate { get; set; }

        public List<string>? Trace { get; set; }

        public Task? WaitBeforeReady { get; set; }

        public bool FailCreatesAfterFirstSave { get; set; }

        public PumpFactory(SolarWinEfSqliteRegressionFixture inner) => _inner = inner;

        public PumpFactory(SolarWinEfSqliteRegressionFixture inner, BusySaveInterceptor busy)
        {
            _inner = inner;
            _busy = busy;
        }

        public PumpFactory(SolarWinEfSqliteRegressionFixture inner, int failCreatesAfter)
        {
            _inner = inner;
            _failCreatesAfter = failCreatesAfter;
        }

        public Guid? BoundAccountId => _inner.BoundAccountId;

        public AccountDbBinding? CaptureBinding() => _inner.CaptureBinding();

        public void EnsureCurrentBinding(AccountDbBinding binding) => _inner.EnsureCurrentBinding(binding);

        public string? BoundDatabasePath => _inner.BoundDatabasePath;

        public void Bind(Guid accountId) => _inner.Bind(accountId);

        public void Switch(Guid accountId) => _inner.Switch(accountId);

        public void Remove(Guid accountId) => _inner.Remove(accountId);

        public void ResetBoundDatabase() => _inner.ResetBoundDatabase();

        public SolarWinDbContext CreateDbContext()
            => CreateDbContext(_inner.BoundAccountId ?? throw new InvalidOperationException("No test account is bound."));

        public SolarWinDbContext CreateDbContext(Guid accountId)
        {
            if (_inner.BoundAccountId != accountId)
            {
                throw new InvalidOperationException("The requested test account is no longer bound.");
            }

            var created = Interlocked.Increment(ref _creates);
            OnCreate?.Invoke(created);
            Trace?.Add("cleanup");
            if ((_failCreatesAfter is { } limit && created > limit)
                || Volatile.Read(ref _failFutureCreates) != 0)
            {
                throw new SqliteException("database is locked", 5);
            }

            var path = _inner.BoundDatabasePath ?? throw new InvalidOperationException("No test database path.");
            var builder = new DbContextOptionsBuilder<SolarWinDbContext>()
                .UseSqlite($"Data Source={path};Pooling=False");
            if (_busy is not null)
            {
                builder.AddInterceptors(_busy);
            }

            if (Trace is not null)
            {
                builder.AddInterceptors(new SaveTrace(Trace));
            }

            if (FailCreatesAfterFirstSave)
            {
                builder.AddInterceptors(new FailAfterSaveInterceptor(this));
            }

            return new SolarWinDbContext(builder.Options);
        }

        private sealed class FailAfterSaveInterceptor(PumpFactory owner) : SaveChangesInterceptor
        {
            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData,
                InterceptionResult<int> result,
                CancellationToken cancellationToken = default)
            {
                Volatile.Write(ref owner._failFutureCreates, 1);
                return base.SavingChangesAsync(eventData, result, cancellationToken);
            }
        }

        private sealed class SaveTrace : SaveChangesInterceptor
        {
            private readonly List<string> _trace;

            public SaveTrace(List<string> trace) => _trace = trace;

            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData,
                InterceptionResult<int> result,
                CancellationToken cancellationToken = default)
            {
                _trace.Add("save");
                return base.SavingChangesAsync(eventData, result, cancellationToken);
            }
        }

        public Task EnsureMigratedAsync(CancellationToken cancellationToken = default)
            => _inner.EnsureMigratedAsync(cancellationToken);

        public async Task WaitUntilReadyAsync(CancellationToken cancellationToken = default)
        {
            if (WaitBeforeReady is { } gate)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            await _inner.WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
