using Microsoft.EntityFrameworkCore;
using SolarWin.Data;
using SolarWin.Data.Entities;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Tests;

public sealed class Wave1PerformanceRegressionTests
{
    private sealed class RecordingProgress : IProgress<double>
    {
        public List<double> Values { get; } = [];
        public void Report(double value) => Values.Add(value);
    }

    [Fact]
    public void ProgressStreamThrottlesRapidChunkReadsAndAlwaysReportsCompletion()
    {
        var data = new byte[1024 * 512]; // 512 KiB
        using var inner = new MemoryStream(data);
        var progress = new RecordingProgress();
        using var stream = new ProgressStream(inner, data.Length, progress);

        var chunk = new byte[1024]; // 512 rapid synchronous reads
        var total = 0;
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += read;
        }

        Assert.Equal(data.Length, total);
        Assert.InRange(progress.Values.Count, 2, 20);
        Assert.Equal(1.0, progress.Values[^1]);
    }

    [Fact]
    public async Task ChatWritePumpPersistsMixedRoomAndMessageBatchWithAutoDetectChangesDisabled()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);

        var roomKeep = Guid.NewGuid();
        var roomDelete = Guid.NewGuid();
        var msg1 = new SnChatMessage
        {
            Id = Guid.NewGuid(),
            ChatRoomId = roomKeep,
            RoomSequence = 10,
            Content = "hello batch",
            CreatedAt = DateTimeOffset.UtcNow,
        };

        await using var pump = new ChatWritePump(fixture);
        var writer = pump.OpenWriter();

        await writer.EnqueueAsync(new UpsertRoomsBatchOp(
            [
                (new SnChatRoom { Id = roomKeep, Name = "Keep Room" }, new ChatSummaryResponse { UnreadCount = 3 }),
                (new SnChatRoom { Id = roomDelete, Name = "Drop Room" }, new ChatSummaryResponse { UnreadCount = 1 }),
            ],
            ChatMessageSource.Api,
            RemoveMissing: true));
        await writer.EnqueueAsync(new UpsertMessageOp(roomKeep, msg1, ChatMessageSource.Ws));
        await writer.EnqueueAsync(new UpdateRoomReadOp(roomKeep, UnreadCount: 0, LastReadSequence: 10));
        await writer.EnqueueAsync(new DeleteRoomListOp(roomDelete));
        await pump.CompleteAndDrainAsync();

        await using var db = fixture.CreateDbContext(accountId);
        var rooms = await db.Rooms.AsNoTracking().ToListAsync();
        var storedRoom = Assert.Single(rooms);
        Assert.Equal(roomKeep, storedRoom.RoomId);
        Assert.Equal(0, storedRoom.UnreadCount);
        Assert.Equal(10, storedRoom.LastReadSequence);
        Assert.Equal(msg1.Id, storedRoom.LastMessageId);

        var storedMsg = Assert.Single(await db.Messages.AsNoTracking().ToListAsync());
        Assert.Equal(msg1.Id, storedMsg.MessageId);
        Assert.Equal("hello batch", storedMsg.Content);
    }
}
