using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using SolarWin.Data;
using SolarWin.Models;

namespace SolarWin.Repositories;

/// <summary>
/// SQLite-backed chat search. Follows <c>ChatAnalyticsRepository</c> conventions: opens a
/// <see cref="IDbConnectionFactory"/> read-only connection, builds a parameterised command,
/// and reads results with explicit ordinal columns. No string interpolation into SQL.
/// </summary>
public sealed class ChatSearchRepository : IChatSearchRepository
{
    private static readonly ConcurrentDictionary<string, bool> HotSchemaCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly IDbConnectionFactory _connectionFactory;

    public ChatSearchRepository(IDbConnectionFactory connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        _connectionFactory = connectionFactory;
    }

    // Column ordinals — keep stable; reused by both queries.
    private const int ColMessageId = 0;
    private const int ColRoomId = 1;
    private const int ColRoomSequence = 2;
    private const int ColCreatedAt = 3;
    private const int ColSenderId = 4;
    private const int ColSenderName = 5;
    private const int ColRoomName = 6;
    private const int ColContent = 7;

    // Searchable-text predicate — the single place that decides what counts as a hit. The FTS
    // index mirrors Content unconditionally (see ChatMessagesFtsDdl), so all filtering lives here.
    // Kept as one literal block so the SQL string is trivially auditable.
    //
    // The retraction probe's expression must stay VERBATIM identical to the expression indexed by
    // ChatMessagesFtsDdl.CreateRetractionIndex, including the absence of COALESCE. SQLite matches
    // expression indexes textually; a COALESCE wrapper here makes the index unusable and the probe
    // falls back to parsing every room-mate's ~11 KB PayloadJson per candidate hit, which grows
    // with the square of the room size (measured 16,337 ms -> 12.35 ms on an 8000-message room).
    // The wrapper was dropped because it changes nothing: a retraction row with no message_id
    // yields NULL in the index, and `NULL = <guid>` is not true, which is the same outcome as the
    // old `'' = <guid>`. ChatSearchRepositoryTests asserts the plan actually uses the index.
    private const string SearchablePredicate = @"
        m.Type = 'text'
        AND m.DeletedAt IS NULL
        AND m.Content IS NOT NULL
        AND trim(m.Content) != ''
        AND m.Content NOT LIKE '🔒%'
        AND NOT EXISTS (
            SELECT 1
            FROM chat_messages AS deletion
            WHERE deletion.RoomId = m.RoomId
              AND deletion.Type = 'messages.delete'
              AND lower(json_extract(deletion.PayloadJson, '$.meta.message_id')) = lower(m.MessageId)
        )";

    // Sender / room name fallback chain mirrors GetConversationsAsync in the analytics repo.
    private const string SenderNameExpr = @"
        COALESCE(
            NULLIF(json_extract(m.PayloadJson, '$.sender.nick'), ''),
            NULLIF(json_extract(m.PayloadJson, '$.sender.username'), ''),
            NULLIF(json_extract(m.PayloadJson, '$.sender.account.nick'), ''),
            NULLIF(json_extract(m.PayloadJson, '$.sender.account.name'), ''),
            NULLIF(json_extract(m.PayloadJson, '$.sender.account.username'), '')
        )";

    private const string RoomNameExpr = @"
        COALESCE(
            NULLIF(r.Name, ''),
            NULLIF(json_extract(r.PayloadJson, '$.account.nick'), ''),
            NULLIF(json_extract(r.PayloadJson, '$.account.name'), ''),
            NULLIF(json_extract(r.PayloadJson, '$.title'), ''),
            NULLIF(json_extract(r.PayloadJson, '$.name'), ''),
            '私聊'
        )";

    private const string HotSenderNameExpr = @"
        COALESCE(
            NULLIF(m.SenderDisplayName, ''),
            NULLIF(json_extract(COALESCE(p.PayloadJson, m.PayloadJson), '$.sender.nick'), ''),
            NULLIF(json_extract(COALESCE(p.PayloadJson, m.PayloadJson), '$.sender.username'), ''),
            NULLIF(json_extract(COALESCE(p.PayloadJson, m.PayloadJson), '$.sender.account.nick'), ''),
            NULLIF(json_extract(COALESCE(p.PayloadJson, m.PayloadJson), '$.sender.account.name'), ''),
            NULLIF(json_extract(COALESCE(p.PayloadJson, m.PayloadJson), '$.sender.account.username'), '')
        )";

    private const string SelectColumns = @"
        m.MessageId           AS MessageId,
        m.RoomId              AS RoomId,
        m.RoomSequence        AS RoomSequence,
        m.CreatedAt           AS CreatedAt,
        m.SenderId            AS SenderId,
        " + SenderNameExpr + @" AS SenderName,
        " + RoomNameExpr + @"    AS RoomName,
        m.Content             AS Content";

    private const string HotSelectColumns = @"
        m.MessageId           AS MessageId,
        m.RoomId              AS RoomId,
        m.RoomSequence        AS RoomSequence,
        m.CreatedAt           AS CreatedAt,
        m.SenderId            AS SenderId,
        " + HotSenderNameExpr + @" AS SenderName,
        " + RoomNameExpr + @"       AS RoomName,
        m.Content             AS Content";

    /// <summary>
    /// The statement issued by <see cref="SearchByFtsAsync"/>. Public so tests can run
    /// <c>EXPLAIN QUERY PLAN</c> against the exact text that ships — the retraction probe only
    /// stays cheap while its expression matches <c>ChatMessagesFtsDdl.CreateRetractionIndex</c>
    /// verbatim, and nothing about a mismatch surfaces as an error.
    /// </summary>
    public static string BuildFtsQuery(bool filterByRoom = false) => @"
WITH matched AS (
    SELECT m._rowid_ AS RowKey,
           julianday(m.CreatedAt) AS SortTime,
           m.RoomSequence AS SortSeq,
           m.RoomId AS SortRoom,
           m.MessageId AS SortMsg,
           m.RowId AS SortRow
    FROM chat_messages_fts AS fts
    JOIN chat_messages AS m ON fts.rowid = m._rowid_
    WHERE chat_messages_fts MATCH @phrase
      AND " + SearchablePredicate + @"
    " + (filterByRoom ? " AND m.RoomId = @roomId" : "") + @"
    ORDER BY SortTime DESC, SortSeq DESC, SortRoom, SortMsg, SortRow
    LIMIT @take OFFSET @offset
)
SELECT " + SelectColumns + @"
FROM matched
JOIN chat_messages AS m ON m._rowid_ = matched.RowKey
LEFT JOIN chat_rooms AS r ON r.RoomId = m.RoomId
ORDER BY matched.SortTime DESC, matched.SortSeq DESC, matched.SortRoom, matched.SortMsg, matched.SortRow;";

    private const int MaxFtsTake = 200;
    private const int MaxLikeTake = 100;
    private const int MaxSearchOffset = 10_000;
    private const int MaxLikeOffset = 1_000;

    /// <summary>The statement issued by <see cref="SearchByLikeAsync"/>. See <see cref="BuildFtsQuery"/>.</summary>
    public static string BuildLikeQuery(bool filterByRoom = false) => @"
WITH recent_candidates AS (
    SELECT m._rowid_ AS RowKey,
           julianday(m.CreatedAt) AS SortTime,
           m.RoomSequence AS SortSeq,
           m.RoomId AS SortRoom,
           m.MessageId AS SortMsg,
           m.RowId AS SortRow
    FROM chat_messages AS m
    WHERE m.Content LIKE @pattern ESCAPE '\'
      AND " + SearchablePredicate + @"
    " + (filterByRoom ? " AND m.RoomId = @roomId" : "") + @"
    ORDER BY " + (filterByRoom ? "m.RoomSequence DESC, m.MessageId DESC" : "m._rowid_ DESC") + @"
    LIMIT MIN(2000, MAX(250, @take + @offset))
),
matched AS (
    SELECT RowKey, SortTime, SortSeq, SortRoom, SortMsg, SortRow
    FROM recent_candidates
    ORDER BY SortTime DESC, SortSeq DESC, SortRoom, SortMsg, SortRow
    LIMIT @take OFFSET @offset
)
SELECT " + SelectColumns + @"
FROM matched
JOIN chat_messages AS m ON m._rowid_ = matched.RowKey
LEFT JOIN chat_rooms AS r ON r.RoomId = m.RoomId
ORDER BY matched.SortTime DESC, matched.SortSeq DESC, matched.SortRoom, matched.SortMsg, matched.SortRow;";

    public static string BuildHotFtsQuery(bool filterByRoom = false) => @"
WITH matched AS (
    SELECT m._rowid_ AS RowKey,
           COALESCE(m.CreatedAtUnixMs, CAST(ROUND((julianday(m.CreatedAt) - 2440587.5) * 86400000.0) AS INTEGER)) AS SortTime,
           m.RoomSequence AS SortSeq,
           m.RoomId AS SortRoom,
           m.MessageId AS SortMsg,
           m.RowId AS SortRow
    FROM chat_messages_fts AS fts
    JOIN chat_messages AS m ON fts.rowid = m._rowid_
    WHERE chat_messages_fts MATCH @phrase
      AND " + SearchablePredicate + @"
    " + (filterByRoom ? " AND m.RoomId = @roomId" : "") + @"
    ORDER BY SortTime DESC, SortSeq DESC, SortRoom, SortMsg, SortRow
    LIMIT @take OFFSET @offset
)
SELECT " + HotSelectColumns + @"
FROM matched
JOIN chat_messages AS m ON m._rowid_ = matched.RowKey
LEFT JOIN chat_message_payloads AS p ON m.SenderDisplayName IS NULL AND p.RowId = m.RowId
LEFT JOIN chat_rooms AS r ON r.RoomId = m.RoomId
ORDER BY matched.SortTime DESC, matched.SortSeq DESC, matched.SortRoom, matched.SortMsg, matched.SortRow;";

    public static string BuildHotLikeQuery(bool filterByRoom = false) => @"
WITH recent_candidates AS (
    SELECT m._rowid_ AS RowKey,
           COALESCE(m.CreatedAtUnixMs, CAST(ROUND((julianday(m.CreatedAt) - 2440587.5) * 86400000.0) AS INTEGER)) AS SortTime,
           m.RoomSequence AS SortSeq,
           m.RoomId AS SortRoom,
           m.MessageId AS SortMsg,
           m.RowId AS SortRow
    FROM chat_messages AS m
    WHERE m.Content LIKE @pattern ESCAPE '\'
      AND " + SearchablePredicate + @"
    " + (filterByRoom ? " AND m.RoomId = @roomId" : "") + @"
    ORDER BY " + (filterByRoom ? "m.RoomSequence DESC, m.MessageId DESC" : "m._rowid_ DESC") + @"
    LIMIT MIN(2000, MAX(250, @take + @offset))
),
matched AS (
    SELECT RowKey, SortTime, SortSeq, SortRoom, SortMsg, SortRow
    FROM recent_candidates
    ORDER BY SortTime DESC, SortSeq DESC, SortRoom, SortMsg, SortRow
    LIMIT @take OFFSET @offset
)
SELECT " + HotSelectColumns + @"
FROM matched
JOIN chat_messages AS m ON m._rowid_ = matched.RowKey
LEFT JOIN chat_message_payloads AS p ON m.SenderDisplayName IS NULL AND p.RowId = m.RowId
LEFT JOIN chat_rooms AS r ON r.RoomId = m.RoomId
ORDER BY matched.SortTime DESC, matched.SortSeq DESC, matched.SortRoom, matched.SortMsg, matched.SortRow;";

    public Task<IReadOnlyList<ChatSearchRow>> SearchByFtsAsync(
        string phrase,
        Guid? roomId,
        int take,
        int offset,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(phrase);

        var clampedTake = Math.Clamp(take, 1, MaxFtsTake);
        var clampedOffset = Math.Clamp(offset, 0, MaxSearchOffset);
        // Join on _rowid_, not rowid: the entity's Guid RowId column shadows SQLite's implicit
        // rowid (see ChatMessagesFtsDdl for the full explanation).

        return ExecuteSearchAsync(async (connection, ct) =>
        {
            var hasHot = await HasHotSplitSchemaAsync(connection, ct).ConfigureAwait(false);
            var sql = hasHot ? BuildHotFtsQuery(roomId.HasValue) : BuildFtsQuery(roomId.HasValue);
            var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.Add(new SqliteParameter("@phrase", SqliteType.Text) { Value = phrase });
            if (roomId is { } room)
            {
                command.Parameters.Add(new SqliteParameter("@roomId", SqliteType.Text) { Value = NormaliseGuid(room) });
            }

            command.Parameters.Add(new SqliteParameter("@take", SqliteType.Integer) { Value = clampedTake });
            command.Parameters.Add(new SqliteParameter("@offset", SqliteType.Integer) { Value = clampedOffset });
            return command;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<ChatSearchRow>> SearchByLikeAsync(
        string likePattern,
        Guid? roomId,
        int take,
        int offset,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(likePattern);

        var clampedTake = Math.Clamp(take, 1, MaxLikeTake);
        var clampedOffset = Math.Clamp(offset, 0, MaxLikeOffset);

        return ExecuteSearchAsync(async (connection, ct) =>
        {
            var hasHot = await HasHotSplitSchemaAsync(connection, ct).ConfigureAwait(false);
            var sql = hasHot ? BuildHotLikeQuery(roomId.HasValue) : BuildLikeQuery(roomId.HasValue);
            var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.Add(new SqliteParameter("@pattern", SqliteType.Text) { Value = likePattern });
            if (roomId is { } room)
            {
                command.Parameters.Add(new SqliteParameter("@roomId", SqliteType.Text) { Value = NormaliseGuid(room) });
            }

            command.Parameters.Add(new SqliteParameter("@take", SqliteType.Integer) { Value = clampedTake });
            command.Parameters.Add(new SqliteParameter("@offset", SqliteType.Integer) { Value = clampedOffset });
            return command;
        }, cancellationToken);
    }

    private async Task<IReadOnlyList<ChatSearchRow>> ExecuteSearchAsync(
        Func<SqliteConnection, CancellationToken, Task<SqliteCommand>> commandFactory,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await _connectionFactory
                .OpenReadOnlyConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = await commandFactory(connection, cancellationToken).ConfigureAwait(false);
            var rows = await ReadRowsAsync(command, cancellationToken).ConfigureAwait(false);
            _connectionFactory.EnsureCurrentConnection(connection);
            return rows;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1
                                         && ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
        {
            // chat_messages_fts may not exist yet on a brand-new account that just got bound
            // before the migration ran, or on a database mid-upgrade. Surface a friendly hint
            // rather than the raw "no such table" text.
            throw new InvalidOperationException(
                ex.Message.Contains("chat_messages_fts", StringComparison.OrdinalIgnoreCase)
                    ? "搜索索引不可用 —— 聊天全文搜索虚表不存在。请确认已完成数据库迁移后重试。"
                    : "本地聊天数据库结构不完整，请先完成聊天数据迁移。",
                ex);
        }
        catch (SqliteException ex)
        {
            throw new InvalidOperationException($"读取本地聊天搜索失败（SQLite {ex.SqliteErrorCode}）。", ex);
        }
    }

    private async Task<IReadOnlyList<ChatSearchRow>> ReadRowsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var rows = new List<ChatSearchRow>(capacity: 32);
        await using var reader = await command
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            // CreatedAt is persisted as TEXT by EF Core's DateTimeOffsetToStringConverter
            // (round-trip "o"-ish format). Parse explicitly so we get a real DTO regardless
            // of the column's declared type affinity.
            var createdAt = reader.IsDBNull(ColCreatedAt)
                ? (DateTimeOffset?)null
                : DateTimeOffset.Parse(
                    reader.GetString(ColCreatedAt),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

            rows.Add(new ChatSearchRow(
                MessageId: Guid.ParseExact(reader.GetString(ColMessageId), "D"),
                RoomId: Guid.ParseExact(reader.GetString(ColRoomId), "D"),
                RoomSequence: reader.GetInt64(ColRoomSequence),
                CreatedAt: createdAt,
                SenderId: Guid.ParseExact(reader.GetString(ColSenderId), "D"),
                SenderName: reader.IsDBNull(ColSenderName) ? null : reader.GetString(ColSenderName),
                RoomName: reader.IsDBNull(ColRoomName) ? null : reader.GetString(ColRoomName),
                Content: reader.GetString(ColContent)));
        }

        return rows;
    }

    private static async Task<bool> HasHotSplitSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var key = connection.DataSource;
        if (!string.IsNullOrEmpty(key) && HotSchemaCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'chat_message_payloads' LIMIT 1;";
        var exists = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null and not DBNull;
        if (!string.IsNullOrEmpty(key))
        {
            HotSchemaCache[key] = exists;
        }

        return exists;
    }

    // EF Core's SQLite provider persists Guid as TEXT in UPPER-case "D" format, and the column
    // has no COLLATE NOCASE, so comparisons are case-sensitive. Normalising to lower-case here
    // would make every room-filtered search match zero rows.
    private static string NormaliseGuid(Guid value) => value.ToString("D").ToUpperInvariant();
}