using System.Collections.Specialized;
using Microsoft.EntityFrameworkCore;
using SolarWin.Data;
using SolarWin.Data.Entities;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Repositories;

namespace SolarWin.Tests;

public sealed class Wave2PerformanceRegressionTests
{
    [Fact]
    public async Task ChatWritePumpSkipsNoOpUpdatesForUnchangedMessagesButPersistsRealChanges()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);

        var messageId = Guid.NewGuid();
        var created = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var original = new SnChatMessage
        {
            Id = messageId,
            ChatRoomId = roomId,
            RoomSequence = 7,
            Type = "text",
            Content = "hello unchanged",
            CreatedAt = created,
            UpdatedAt = created,
        };

        await using (var pump = new ChatWritePump(fixture))
        {
            var writer = pump.OpenWriter();
            await writer.EnqueueAsync(new UpsertMessagesBatchOp(roomId, [original], ChatMessageSource.Api));
            await pump.CompleteAndDrainAsync();
        }

        DateTimeOffset initialSyncedAt;
        await using (var db = fixture.CreateDbContext(accountId))
        {
            var row = await db.Messages.AsNoTracking().SingleAsync(m => m.MessageId == messageId);
            initialSyncedAt = row.SyncedAt;
        }

        await Task.Delay(30);

        // Re-upserting an identical message must be a no-op (SyncedAt stays untouched).
        await using (var pump = new ChatWritePump(fixture))
        {
            var writer = pump.OpenWriter();
            await writer.EnqueueAsync(new UpsertMessagesBatchOp(roomId, [original.ShallowCopy()], ChatMessageSource.Api));
            await pump.CompleteAndDrainAsync();
        }

        await using (var db = fixture.CreateDbContext(accountId))
        {
            var row = await db.Messages.AsNoTracking().SingleAsync(m => m.MessageId == messageId);
            Assert.Equal(initialSyncedAt, row.SyncedAt);
        }

        // Updating reactions (even with same UpdatedAt) must still persist.
        var reacted = original.ShallowCopy();
        reacted.ReactionsCount = new Dictionary<string, int> { ["thumbs_up"] = 2 };
        await using (var pump = new ChatWritePump(fixture))
        {
            var writer = pump.OpenWriter();
            await writer.EnqueueAsync(new UpsertMessagesBatchOp(roomId, [reacted], ChatMessageSource.Api));
            await pump.CompleteAndDrainAsync();
        }

        await using (var db = fixture.CreateDbContext(accountId))
        {
            var row = await db.Messages.AsNoTracking().SingleAsync(m => m.MessageId == messageId);
            Assert.True(row.SyncedAt > initialSyncedAt);
            var dto = ChatMessageMapper.ToDto(row);
            Assert.Equal(2, dto.ReactionsCount?["thumbs_up"]);
        }
    }

    [Fact]
    public async Task EncodedImageBudgetGrowsPooledChunkedBufferAndReleasesUnusedCapacity()
    {
        const int fileLimit = 256 * 1024;
        const int capacity = 512 * 1024;
        var budget = new EncodedImageBudget(capacity, fileLimit);
        var sourceBytes = new byte[150 * 1024]; // Exceeds 64 KiB and 128 KiB to exercise ArrayPool growth.
        for (var i = 0; i < sourceBytes.Length; i++) sourceBytes[i] = (byte)(i * 31);

        using var high = new ImageLoadRegistry.Operation("visible", WorkPriority.High);
        using var payload = await budget.ReadAsync(new MemoryStream(sourceBytes), null, high, default);

        Assert.NotNull(payload);
        Assert.Equal(sourceBytes.Length, payload.Length);
        Assert.True(payload.Memory.Span.SequenceEqual(sourceBytes));

        // Unused (256 KiB - 150 KiB) was returned immediately, so another 256 KiB high-priority read fits.
        using var second = await budget.ReadAsync(new MemoryStream(new byte[fileLimit]), fileLimit, high, default)
            .WaitAsync(TimeSpan.FromSeconds(4));
        Assert.NotNull(second);

        // Double-dispose is safe and returns the full budget.
        payload.Dispose();
        payload.Dispose();
        second.Dispose();

        using var third = await budget.ReadAsync(new MemoryStream(new byte[fileLimit]), fileLimit, high, default)
            .WaitAsync(TimeSpan.FromSeconds(4));
        Assert.NotNull(third);
    }

    private readonly record struct Row(int Id, string Text);

    [Fact]
    public void ListReconciliationUsesSingleResetWhenEmptyAndPreservesContainersOnUpdate()
    {
        var rows = new RangeObservableCollection<Row>();
        var actions = new List<NotifyCollectionChangedAction>();
        rows.CollectionChanged += (_, e) => actions.Add(e.Action);

        ListReconciliation.Apply(
            rows,
            [new Row(1, "a"), new Row(2, "b"), new Row(3, "c")],
            static x => x.Id,
            static (a, b) => a.Text == b.Text);

        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
        Assert.Equal([new Row(1, "a"), new Row(2, "b"), new Row(3, "c")], rows);

        actions.Clear();
        ListReconciliation.Apply(
            rows,
            [new Row(3, "c"), new Row(2, "b2"), new Row(4, "d")],
            static x => x.Id,
            static (a, b) => a.Text == b.Text);

        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
        Assert.Equal([new Row(3, "c"), new Row(2, "b2"), new Row(4, "d")], rows);
    }

    [Fact]
    public async Task ChatAnalyticsGroupContributionAggregatesBeforeExtractingDisplayName()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var senderA = Guid.NewGuid();
        var senderB = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);

        var t0 = new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
        await using (var db = fixture.CreateDbContext(accountId))
        {
            db.Rooms.Add(ChatRoomMapper.ToEntity(
                new SnChatRoom { Id = roomId, Name = "Perf Group", Type = ChatRoomType.Group },
                summary: null,
                ChatMessageSource.Api));

            for (var i = 1; i <= 5; i++)
            {
                db.Messages.Add(ChatMessageMapper.ToEntity(new SnChatMessage
                {
                    Id = Guid.NewGuid(),
                    ChatRoomId = roomId,
                    RoomSequence = i,
                    Type = "text",
                    Content = $"a-{i}",
                    SenderId = senderA,
                    Sender = new SnChatMember { Id = senderA, Nick = i == 5 ? "AliceLatest" : "AliceOld" },
                    CreatedAt = t0.AddMinutes(i),
                }, roomId, ChatMessageSource.Api));
            }

            db.Messages.Add(ChatMessageMapper.ToEntity(new SnChatMessage
            {
                Id = Guid.NewGuid(),
                ChatRoomId = roomId,
                RoomSequence = 6,
                Type = "text",
                Content = "b-1",
                SenderId = senderB,
                Sender = new SnChatMember { Id = senderB, Nick = "Bob" },
                CreatedAt = t0.AddMinutes(10),
            }, roomId, ChatMessageSource.Api));

            await db.SaveChangesAsync();
        }

        var factory = new SqliteConnectionFactory(fixture);
        var repo = new ChatAnalyticsRepository(factory);
        var contributions = await repo.GetGroupContributionAsync(
            roomId.ToString("D"),
            t0.AddHours(-1),
            t0.AddHours(1),
            topN: 10,
            CancellationToken.None);

        Assert.Equal(2, contributions.Count);
        Assert.Equal(5, contributions[0].MessageCount);
        Assert.Equal("AliceLatest", contributions[0].DisplayName);
        Assert.Equal(1, contributions[1].MessageCount);
        Assert.Equal("Bob", contributions[1].DisplayName);
    }
}
