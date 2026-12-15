using SolarWin.Data;
using SolarWin.Data.Entities;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Tests;

public sealed class ChatDraftAndHistoryTests
{
    private static SnChatMessage Msg(long seq, Guid? id = null, DateTimeOffset? createdAt = null, string? content = null)
        => new()
        {
            Id = id ?? Guid.NewGuid(),
            RoomSequence = seq,
            CreatedAt = createdAt ?? DateTimeOffset.UnixEpoch.AddSeconds(seq),
            Content = content ?? $"msg-{seq}",
        };

    [Theory]
    [InlineData("@alice", "@alice")]
    [InlineData("hello @alice_1-2.3+4", "@alice_1-2.3+4")]
    [InlineData("/help", "/help")]
    [InlineData("   /cmd-name", "/cmd-name")]
    [InlineData(":smile", ":smile")]
    [InlineData("nice :cat_01", ":cat_01")]
    [InlineData("@", "@")]
    [InlineData("/", "/")]
    [InlineData(":", ":")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("plain sentence without trigger", null)]
    [InlineData("hello @alice ", null)]
    [InlineData("mail test@example.com", null)]
    [InlineData("https://example.com/:sticker", null)]
    [InlineData("https://example.com/@user", null)]
    [InlineData("/help secret-argument", null)]
    [InlineData("say /help", null)]
    [InlineData("hello @alice?token=secret", null)]
    [InlineData("hello :a:b", null)]
    public void ActiveTokenExtractsOnlyActiveTriggerAndRejectsProseUrlsAndArgs(string? draft, string? expected)
    {
        Assert.Equal(expected, ChatDraftCompletion.ActiveToken(draft));
    }

    [Fact]
    public void ActiveTokenEnforces64CharLimit()
    {
        var exact = "@" + new string('a', 63);
        var tooLong = "@" + new string('a', 64);

        Assert.Equal(exact, ChatDraftCompletion.ActiveToken("prefix " + exact));
        Assert.Null(ChatDraftCompletion.ActiveToken("prefix " + tooLong));
    }

    [Theory]
    [InlineData(true, ChatRoomEncryptionMode.None, true)]
    [InlineData(false, ChatRoomEncryptionMode.None, false)]
    [InlineData(true, ChatRoomEncryptionMode.Mls, false)]
    [InlineData(false, ChatRoomEncryptionMode.Mls, false)]
    [InlineData(true, null, false)]
    [InlineData(false, null, false)]
    public void AllowsRemoteOnlyWhenEncryptionStateIsConfirmedPlaintext(
        bool encryptionKnown, ChatRoomEncryptionMode? mode, bool expected)
    {
        Assert.Equal(expected, ChatDraftCompletion.AllowsRemote(encryptionKnown, mode));
    }

    [Fact]
    public void OlderExcludesDisplayedEmptyIdsAndNewerRowsFromStaleRestOffset()
    {
        var boundary = Msg(100);
        var displayedAlready = Msg(95);
        var displayed = new HashSet<Guid> { boundary.Id, displayedAlready.Id };

        // Simulate a trimmed visible window where newer messages (seq=250) are no longer in displayed,
        // and a stale REST offset returns newer rows alongside valid older rows in newest-first order.
        var newerTrimmed = Msg(250);
        var localEcho = Msg(0, id: Guid.Empty);
        var older90 = Msg(90);
        var older80 = Msg(80);

        var result = ChatHistoryPage.Older(
            [newerTrimmed, boundary, displayedAlready, older90, localEcho, older80],
            boundary,
            displayed);

        Assert.Equal([older80.Id, older90.Id], result.Select(static m => m.Id));
    }

    [Fact]
    public void OlderDeduplicatesSqliteAndRestOverlapAndPrefersRestCopy()
    {
        var boundary = Msg(30);
        var displayed = new HashSet<Guid> { boundary.Id };

        var id20 = Guid.NewGuid();
        var sqlite10 = Msg(10, content: "sqlite-10");
        var sqlite20 = Msg(20, id: id20, content: "sqlite-20-stale");
        var rest25 = Msg(25, content: "rest-25");
        var rest20 = Msg(20, id: id20, content: "rest-20-updated");
        var rest15 = Msg(15, content: "rest-15");

        // SQLite short page concatenated with newest-first overlapping REST page.
        var result = ChatHistoryPage.Older(
            [sqlite10, sqlite20, rest25, rest20, rest15],
            boundary,
            displayed);

        Assert.Equal([10L, 15L, 20L, 25L], result.Select(static m => m.RoomSequence));
        Assert.Equal("rest-20-updated", result.Single(m => m.Id == id20).Content);
    }

    [Fact]
    public void OlderFallsBackToCreatedAtAndIdWhenSequenceIsZero()
    {
        var t0 = DateTimeOffset.UnixEpoch.AddMinutes(10);
        var lowId = new Guid("00000000-0000-0000-0000-000000000001");
        var highId = new Guid("00000000-0000-0000-0000-000000000002");

        var boundary = Msg(0, createdAt: t0);
        var equalTimeHigherId = Msg(0, id: Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), createdAt: t0);
        var newer = Msg(0, createdAt: t0.AddSeconds(5));
        var olderSameTimeHigh = Msg(0, id: highId, createdAt: t0.AddSeconds(-10));
        var olderSameTimeLow = Msg(0, id: lowId, createdAt: t0.AddSeconds(-10));
        var oldest = Msg(0, createdAt: t0.AddSeconds(-20));

        var result = ChatHistoryPage.Older(
            [newer, equalTimeHigherId, olderSameTimeHigh, oldest, olderSameTimeLow],
            boundary,
            new HashSet<Guid> { boundary.Id });

        Assert.Equal([oldest.Id, lowId, highId], result.Select(static m => m.Id));

        // Null boundary still deduplicates, drops empty IDs, and sorts ascending.
        var withoutBoundary = ChatHistoryPage.Older(
            [Msg(0, id: Guid.Empty), olderSameTimeHigh, oldest, olderSameTimeHigh],
            boundary: null,
            new HashSet<Guid>());
        Assert.Equal([oldest.Id, highId], withoutBoundary.Select(static m => m.Id));
    }

    [Fact]
    public async Task OfflineSqliteKeysetMergedWithStaleRestOverlapPreservesStrictHistoryOrder()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);

        var messages = Enumerable.Range(1, 15)
            .Select(seq =>
            {
                var dto = Msg(seq, content: $"body-{seq}");
                dto.ChatRoomId = roomId;
                return dto;
            })
            .ToList();

        // Persist messages 1..15 into SQLite.
        await using (var db = fixture.CreateDbContext(accountId))
        {
            foreach (var dto in messages)
                db.Messages.Add(ChatMessageMapper.ToEntity(dto, roomId, ChatMessageSource.Api));
            await db.SaveChangesAsync();
        }

        // Suppose the user scrolled up to seq 10..12, trimmed 13..15 off the tail,
        // and now loads older messages offline from SQLite (short page 8..9), then
        // backfills from a stale REST offset that returns 14..15 (already trimmed!) + 6..9.
        var store = new ChatLocalStore(fixture);
        var boundary = messages[9]; // seq=10
        var displayed = new HashSet<Guid> { messages[9].Id, messages[10].Id, messages[11].Id };
        var cursor = new MessageKeysetCursor(boundary.RoomSequence, boundary.Id);

        var offlineLocal = await store.GetOlderMessagesAsync(roomId, cursor, take: 2);
        Assert.Equal([8L, 9L], offlineLocal.Select(static m => m.RoomSequence));

        var offlineOrdered = ChatHistoryPage.Older(offlineLocal, boundary, displayed);
        Assert.Equal([8L, 9L], offlineOrdered.Select(static m => m.RoomSequence));

        // When online, stale REST page returns newest-first [15, 14, 9, 8, 7, 6].
        var staleRestBatch = new[] { messages[14], messages[13], messages[8], messages[7], messages[6], messages[5] };
        var merged = ChatHistoryPage.Older(offlineOrdered.Concat(staleRestBatch), boundary, displayed);

        Assert.Equal([6L, 7L, 8L, 9L], merged.Select(static m => m.RoomSequence));
        Assert.DoesNotContain(merged, m => m.RoomSequence >= boundary.RoomSequence);
    }
}
