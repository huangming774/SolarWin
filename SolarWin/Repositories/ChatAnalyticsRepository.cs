using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using SolarWin.Data;
using SolarWin.Models.Analytics;

namespace SolarWin.Repositories;

public sealed class ChatAnalyticsRepository : IChatAnalyticsRepository
{
    private const string TextMessageType = "text";
    private static readonly ConcurrentDictionary<string, SchemaCapabilities> SchemaCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly IDbConnectionFactory _connections;

    private readonly record struct SchemaCapabilities(bool HasHotUnixColumns, bool HasPayloadSidecar);

    public ChatAnalyticsRepository(IDbConnectionFactory connections)
    {
        _connections = connections;
    }

    private static readonly ConcurrentDictionary<string, bool> RoomUnixColumnCache = new(StringComparer.OrdinalIgnoreCase);

    internal static string BuildGetConversationsSql(bool useRoomUnixColumn)
        => useRoomUnixColumn
            ? """
              SELECT RoomId,
                     Type,
                     COALESCE(
                         NULLIF(Name, ''),
                         NULLIF(json_extract(PayloadJson, '$.account.nick'), ''),
                         NULLIF(json_extract(PayloadJson, '$.account.name'), ''),
                         CASE WHEN Type = 1 THEN '未命名群聊' ELSE '私聊' END)
              FROM chat_rooms
              WHERE DeletedAt IS NULL
              ORDER BY Pinned DESC, LastActivityUnixMs DESC, RoomId;
              """
            : """
              SELECT RoomId,
                     Type,
                     COALESCE(
                         NULLIF(Name, ''),
                         NULLIF(json_extract(PayloadJson, '$.account.nick'), ''),
                         NULLIF(json_extract(PayloadJson, '$.account.name'), ''),
                         CASE WHEN Type = 1 THEN '未命名群聊' ELSE '私聊' END)
              FROM chat_rooms
              WHERE DeletedAt IS NULL
              ORDER BY Pinned DESC, julianday(LastActivity) DESC, RoomId;
              """;

    public async Task<IReadOnlyList<ConversationOption>> GetConversationsAsync(
        CancellationToken cancellationToken)
    {
        return await ExecuteAsync(async connection =>
        {
            var hasRoomUnix = await HasRoomLastActivityUnixMsAsync(connection, cancellationToken).ConfigureAwait(false);
            var result = new List<ConversationOption>();
            await using var command = connection.CreateCommand();
            command.CommandText = BuildGetConversationsSql(hasRoomUnix);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(new ConversationOption(
                    reader.GetString(0),
                    reader.GetString(2),
                    reader.GetInt32(1)));
            }

            return (IReadOnlyList<ConversationOption>)result;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FastDashboardAggregates> GetFastDashboardAggregatesAsync(
        AnalyticsFilter filter,
        CancellationToken cancellationToken)
    {
        ValidateFilter(filter);
        return await ExecuteAsync(async connection =>
        {
            var schema = await GetSchemaCapabilitiesAsync(connection, cancellationToken).ConfigureAwait(false);
            if (!schema.HasHotUnixColumns)
            {
                var heat = await QueryLegacyHeatmapCoreAsync(connection, filter, cancellationToken).ConfigureAwait(false);
                var trend = await QueryLegacyTrendCoreAsync(connection, filter, cancellationToken).ConfigureAwait(false);
                var hourly = await QueryLegacyHourlyCoreAsync(connection, filter, cancellationToken).ConfigureAwait(false);
                return new FastDashboardAggregates(heat, trend, hourly);
            }

            return await ScanHotTimestampsSinglePassAsync(connection, filter, schema, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ActivityHeatmapCell>> GetActivityHeatmapAsync(
        AnalyticsFilter filter,
        CancellationToken cancellationToken)
    {
        ValidateFilter(filter);
        return await ExecuteAsync(async connection =>
        {
            var schema = await GetSchemaCapabilitiesAsync(connection, cancellationToken).ConfigureAwait(false);
            if (schema.HasHotUnixColumns)
            {
                var snap = await ScanHotTimestampsSinglePassAsync(connection, filter, schema, cancellationToken).ConfigureAwait(false);
                return snap.Heatmap;
            }

            return await QueryLegacyHeatmapCoreAsync(connection, filter, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MessageTrendPoint>> GetMessageTrendAsync(
        AnalyticsFilter filter,
        CancellationToken cancellationToken)
    {
        ValidateFilter(filter);
        return await ExecuteAsync(async connection =>
        {
            var schema = await GetSchemaCapabilitiesAsync(connection, cancellationToken).ConfigureAwait(false);
            if (schema.HasHotUnixColumns)
            {
                var snap = await ScanHotTimestampsSinglePassAsync(connection, filter, schema, cancellationToken).ConfigureAwait(false);
                return snap.Trend;
            }

            return await QueryLegacyTrendCoreAsync(connection, filter, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<FastDashboardAggregates> ScanHotTimestampsSinglePassAsync(
        SqliteConnection connection,
        AnalyticsFilter filter,
        SchemaCapabilities schema,
        CancellationToken cancellationToken)
    {
        var whereClause = BuildWhereClause(filter, useHotColumns: true, schema.HasPayloadSidecar);
        var sql = $"""
            SELECT m.CreatedAtUnixMs
            FROM chat_messages AS m
            WHERE {whereClause};
            """;

        var heatCounts = new long[7 * 24];
        var hourlyCounts = new long[24];
        var trendBuckets = new SortedDictionary<DateTime, long>();

        await using var command = CreateFilteredCommand(connection, sql, filter, useHotColumns: true);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rowIndex = 0;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if ((rowIndex++ & 2047) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var unixMs = reader.GetInt64(0);
            var local = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime;
            var mondayDay = ((int)local.DayOfWeek + 6) % 7;
            var hour = local.Hour;

            heatCounts[mondayDay * 24 + hour]++;
            hourlyCounts[hour]++;

            var bucketKey = filter.TrendGranularity switch
            {
                TrendGranularity.Month => new DateTime(local.Year, local.Month, 1, 0, 0, 0, DateTimeKind.Local),
                TrendGranularity.Week => DateTime.SpecifyKind(local.Date.AddDays(-mondayDay), DateTimeKind.Local),
                _ => DateTime.SpecifyKind(local.Date, DateTimeKind.Local),
            };

            if (trendBuckets.TryGetValue(bucketKey, out var existing))
            {
                trendBuckets[bucketKey] = existing + 1;
            }
            else
            {
                trendBuckets[bucketKey] = 1;
            }
        }

        var heatmap = new List<ActivityHeatmapCell>();
        for (var day = 0; day < 7; day++)
        {
            for (var hour = 0; hour < 24; hour++)
            {
                var count = heatCounts[day * 24 + hour];
                if (count > 0)
                {
                    heatmap.Add(new ActivityHeatmapCell
                    {
                        DayOfWeekIndex = day,
                        DayLabel = DayLabels[day],
                        Hour = hour,
                        MessageCount = count,
                    });
                }
            }
        }

        var hourly = new List<HourlyActivityPoint>();
        for (var hour = 0; hour < 24; hour++)
        {
            if (hourlyCounts[hour] > 0)
            {
                hourly.Add(new HourlyActivityPoint(hour, hourlyCounts[hour]));
            }
        }

        var trend = new List<MessageTrendPoint>(trendBuckets.Count);
        foreach (var (bucketLocal, count) in trendBuckets)
        {
            var dto = new DateTimeOffset(bucketLocal);
            trend.Add(new MessageTrendPoint(dto, FormatBucketLabel(dto, filter.TrendGranularity), count));
        }

        return new FastDashboardAggregates(heatmap, trend, hourly);
    }

    private async Task<IReadOnlyList<ActivityHeatmapCell>> QueryLegacyHeatmapCoreAsync(
        SqliteConnection connection,
        AnalyticsFilter filter,
        CancellationToken cancellationToken)
    {
        var whereClause = BuildWhereClause(filter, useHotColumns: false, hasPayloadSidecar: false);
        var sql = $"""
            SELECT (CAST(strftime('%w', datetime(m.CreatedAt), 'localtime') AS INTEGER) + 6) % 7 AS DayIndex,
                   CAST(strftime('%H', datetime(m.CreatedAt), 'localtime') AS INTEGER) AS HourValue,
                   COUNT(*) AS MessageCount
            FROM chat_messages AS m
            WHERE {whereClause}
            GROUP BY DayIndex, HourValue
            ORDER BY DayIndex, HourValue;
            """;

        var result = new List<ActivityHeatmapCell>();
        await using var command = CreateFilteredCommand(connection, sql, filter, useHotColumns: false);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var day = reader.GetInt32(0);
            result.Add(new ActivityHeatmapCell
            {
                DayOfWeekIndex = day,
                DayLabel = DayLabels[day],
                Hour = reader.GetInt32(1),
                MessageCount = reader.GetInt64(2),
            });
        }

        return result;
    }

    private async Task<IReadOnlyList<MessageTrendPoint>> QueryLegacyTrendCoreAsync(
        SqliteConnection connection,
        AnalyticsFilter filter,
        CancellationToken cancellationToken)
    {
        var whereClause = BuildWhereClause(filter, useHotColumns: false, hasPayloadSidecar: false);
        var bucketExpression = filter.TrendGranularity switch
        {
            TrendGranularity.Week =>
                "date(datetime(m.CreatedAt), 'localtime', '-' || ((CAST(strftime('%w', datetime(m.CreatedAt), 'localtime') AS INTEGER) + 6) % 7) || ' days')",
            TrendGranularity.Month => "strftime('%Y-%m-01', datetime(m.CreatedAt), 'localtime')",
            _ => "strftime('%Y-%m-%d', datetime(m.CreatedAt), 'localtime')",
        };
        var sql = $"""
            SELECT {bucketExpression} AS BucketStart, COUNT(*) AS MessageCount
            FROM chat_messages AS m
            WHERE {whereClause}
            GROUP BY BucketStart
            ORDER BY BucketStart;
            """;

        var result = new List<MessageTrendPoint>();
        await using var command = CreateFilteredCommand(connection, sql, filter, useHotColumns: false);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var text = reader.GetString(0);
            var localDate = DateTime.SpecifyKind(
                DateTime.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateTimeKind.Local);
            var date = new DateTimeOffset(localDate);
            result.Add(new MessageTrendPoint(date, FormatBucketLabel(date, filter.TrendGranularity), reader.GetInt64(1)));
        }

        return result;
    }

    public async Task<IReadOnlyList<GroupContributionItem>> GetGroupContributionAsync(
        string groupConversationId,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        int topN,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(groupConversationId, out var roomId) || roomId == Guid.Empty)
        {
            throw new ArgumentException("群聊会话 ID 无效。", nameof(groupConversationId));
        }

        if (endTime <= startTime) throw new ArgumentException("统计结束时间必须晚于开始时间。");
        topN = Math.Clamp(topN, 1, 100);

        var filter = new AnalyticsFilter
        {
            StartTime = startTime,
            EndTime = endTime,
            ConversationId = roomId.ToString("D"),
            TopN = topN,
        };
        return await ExecuteAsync(async connection =>
        {
            var schema = await GetSchemaCapabilitiesAsync(connection, cancellationToken).ConfigureAwait(false);
            var whereClause = BuildWhereClause(filter, schema.HasHotUnixColumns, schema.HasPayloadSidecar);
            var sql = schema.HasHotUnixColumns
                ? $"""
                    WITH sender_totals AS (
                        SELECT m.SenderId,
                               COUNT(*) AS MessageCount,
                               m._rowid_ AS SampleRowKey,
                               m.SenderDisplayName AS SampleDisplayName,
                               MAX(m.CreatedAtUnixMs) AS LatestCreatedAt
                        FROM chat_messages AS m
                        WHERE {whereClause}
                          AND EXISTS (
                              SELECT 1 FROM chat_rooms AS room
                              WHERE room.RoomId = m.RoomId AND room.Type = 1 AND room.DeletedAt IS NULL)
                        GROUP BY m.SenderId
                    )
                    SELECT s.SenderId,
                           COALESCE(
                               NULLIF(s.SampleDisplayName, ''),
                               NULLIF(json_extract(COALESCE(p.PayloadJson, sample.PayloadJson), '$.sender.nick'), ''),
                               NULLIF(json_extract(COALESCE(p.PayloadJson, sample.PayloadJson), '$.sender.username'), ''),
                               NULLIF(json_extract(COALESCE(p.PayloadJson, sample.PayloadJson), '$.sender.account.nick'), ''),
                               NULLIF(json_extract(COALESCE(p.PayloadJson, sample.PayloadJson), '$.sender.account.name'), ''),
                               '') AS DisplayName,
                           s.MessageCount,
                           CASE WHEN ROW_NUMBER() OVER (ORDER BY s.MessageCount DESC, s.SenderId) > @topN THEN 1 ELSE 0 END
                    FROM sender_totals AS s
                    LEFT JOIN chat_messages AS sample ON s.SampleDisplayName IS NULL AND sample._rowid_ = s.SampleRowKey
                    {(schema.HasPayloadSidecar ? "LEFT JOIN chat_message_payloads AS p ON s.SampleDisplayName IS NULL AND p.RowId = sample.RowId" : "LEFT JOIN (SELECT NULL AS RowId, NULL AS PayloadJson) AS p ON 0")}
                    ORDER BY s.MessageCount DESC, s.SenderId;
                    """
                : $"""
                    WITH sender_totals AS (
                        SELECT m.SenderId,
                               COUNT(*) AS MessageCount,
                               m._rowid_ AS SampleRowKey,
                               MAX(m.CreatedAt) AS LatestCreatedAt
                        FROM chat_messages AS m
                        WHERE {whereClause}
                          AND EXISTS (
                              SELECT 1 FROM chat_rooms AS room
                              WHERE room.RoomId = m.RoomId AND room.Type = 1 AND room.DeletedAt IS NULL)
                        GROUP BY m.SenderId
                    )
                    SELECT s.SenderId,
                           COALESCE(
                               NULLIF(json_extract(sample.PayloadJson, '$.sender.nick'), ''),
                               NULLIF(json_extract(sample.PayloadJson, '$.sender.username'), ''),
                               NULLIF(json_extract(sample.PayloadJson, '$.sender.account.nick'), ''),
                               NULLIF(json_extract(sample.PayloadJson, '$.sender.account.name'), ''),
                               '') AS DisplayName,
                           s.MessageCount,
                           CASE WHEN ROW_NUMBER() OVER (ORDER BY s.MessageCount DESC, s.SenderId) > @topN THEN 1 ELSE 0 END
                    FROM sender_totals AS s
                    LEFT JOIN chat_messages AS sample ON sample._rowid_ = s.SampleRowKey
                    ORDER BY s.MessageCount DESC, s.SenderId;
                    """;

            var result = new List<GroupContributionItem>();
            await using var command = CreateFilteredCommand(connection, sql, filter, schema.HasHotUnixColumns);
            command.Parameters.Add(new SqliteParameter("@topN", SqliteType.Integer) { Value = topN });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var senderId = reader.GetString(0);
                var displayName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                result.Add(new GroupContributionItem
                {
                    SenderId = senderId,
                    DisplayName = string.IsNullOrWhiteSpace(displayName) ? MaskId(senderId) : displayName,
                    MessageCount = reader.GetInt64(2),
                    IsOther = reader.GetInt32(3) != 0,
                });
            }

            return (IReadOnlyList<GroupContributionItem>)result;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HourlyActivityPoint>> GetHourlyActivityAsync(
        AnalyticsFilter filter,
        CancellationToken cancellationToken)
    {
        ValidateFilter(filter);
        return await ExecuteAsync(async connection =>
        {
            var schema = await GetSchemaCapabilitiesAsync(connection, cancellationToken).ConfigureAwait(false);
            if (schema.HasHotUnixColumns)
            {
                var snap = await ScanHotTimestampsSinglePassAsync(connection, filter, schema, cancellationToken).ConfigureAwait(false);
                return snap.Hourly;
            }

            return await QueryLegacyHourlyCoreAsync(connection, filter, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<HourlyActivityPoint>> QueryLegacyHourlyCoreAsync(
        SqliteConnection connection,
        AnalyticsFilter filter,
        CancellationToken cancellationToken)
    {
        var whereClause = BuildWhereClause(filter, useHotColumns: false, hasPayloadSidecar: false);
        var sql = $"""
            SELECT CAST(strftime('%H', datetime(m.CreatedAt), 'localtime') AS INTEGER) AS HourValue,
                   COUNT(*) AS MessageCount
            FROM chat_messages AS m
            WHERE {whereClause}
            GROUP BY HourValue
            ORDER BY HourValue;
            """;

        var result = new List<HourlyActivityPoint>();
        await using var command = CreateFilteredCommand(connection, sql, filter, useHotColumns: false);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new HourlyActivityPoint(reader.GetInt32(0), reader.GetInt64(1)));
        }

        return result;
    }

    public async IAsyncEnumerable<string> StreamTextMessagesAsync(
        AnalyticsFilter filter,
        int maximumMessageCount,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ValidateFilter(filter);
        maximumMessageCount = Math.Clamp(maximumMessageCount, 1, 100_000);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var schema = await GetSchemaCapabilitiesAsync(connection, cancellationToken).ConfigureAwait(false);
        var whereClause = BuildWhereClause(filter, schema.HasHotUnixColumns, schema.HasPayloadSidecar);
        var orderExpr = schema.HasHotUnixColumns ? "m.CreatedAtUnixMs DESC" : "julianday(m.CreatedAt) DESC";
        var sql = $"""
            SELECT m.Content
            FROM chat_messages AS m
            WHERE {whereClause}
              AND m.Content IS NOT NULL
              AND trim(m.Content) != ''
              AND m.Content NOT LIKE '🔒%'
            ORDER BY {orderExpr}
            LIMIT @maximumMessageCount;
            """;

        await using var command = CreateFilteredCommand(connection, sql, filter, schema.HasHotUnixColumns);
        command.Parameters.Add(new SqliteParameter("@maximumMessageCount", SqliteType.Integer)
        {
            Value = maximumMessageCount,
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rowIndex = 0;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if ((rowIndex++ & 1023) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _connections.EnsureCurrentConnection(connection);
            }

            yield return reader.GetString(0);
        }

        _connections.EnsureCurrentConnection(connection);
    }

    internal static string BuildWhereClause(AnalyticsFilter filter)
        => BuildWhereClause(filter, useHotColumns: true, hasPayloadSidecar: true);

    internal static string BuildWhereClause(AnalyticsFilter filter, bool useHotColumns, bool hasPayloadSidecar)
    {
        var clauses = useHotColumns
            ? new List<string>
            {
                "m.Type = @textMessageType",
                "m.DeletedAt IS NULL",
                "m.CreatedAtUnixMs IS NOT NULL",
                "m.CreatedAtUnixMs >= @startUnixMs",
                "m.CreatedAtUnixMs < @endUnixMs",
            }
            : new List<string>
            {
                "m.Type = @textMessageType",
                "m.DeletedAt IS NULL",
                "m.CreatedAt IS NOT NULL",
                "julianday(m.CreatedAt) >= julianday(@startTime)",
                "julianday(m.CreatedAt) < julianday(@endTime)",
            };

        // Only fixed, program-owned SQL fragments are selected here. Values remain parameters.
        if (NormalizeGuid(filter.ConversationId) is not null)
        {
            clauses.Add("m.RoomId = @conversationId");
        }

        if (filter.OnlyCurrentUser)
        {
            if (useHotColumns)
            {
                clauses.Add(hasPayloadSidecar
                    ? """
                      COALESCE(
                          m.SenderAccountId,
                          CASE WHEN m.PayloadJson IS NOT NULL THEN lower(json_extract(m.PayloadJson, '$.sender.account_id')) ELSE NULL END,
                          (SELECT lower(COALESCE(json_extract(p.PayloadJson, '$.sender.account_id'), json_extract(p.PayloadJson, '$.sender.account.id'), ''))
                           FROM chat_message_payloads AS p WHERE p.RowId = m.RowId),
                          '') = @currentUserId
                      """
                    : "COALESCE(m.SenderAccountId, lower(COALESCE(json_extract(m.PayloadJson, '$.sender.account_id'), ''))) = @currentUserId");
            }
            else
            {
                clauses.Add("lower(COALESCE(json_extract(m.PayloadJson, '$.sender.account_id'), '')) = @currentUserId");
            }
        }

        clauses.Add("""
            NOT EXISTS (
                SELECT 1
                FROM chat_messages AS deletion
                WHERE deletion.RoomId = m.RoomId
                  AND deletion.Type = 'messages.delete'
                  AND lower(json_extract(deletion.PayloadJson, '$.meta.message_id')) = lower(m.MessageId)
            )
            """);
        return string.Join("\nAND ", clauses);
    }

    private static readonly string[] DayLabels =
        ["星期一", "星期二", "星期三", "星期四", "星期五", "星期六", "星期日"];

    private SqliteCommand CreateFilteredCommand(
        SqliteConnection connection,
        string sql,
        AnalyticsFilter filter,
        bool useHotColumns = false)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        if (useHotColumns)
        {
            command.Parameters.Add(new SqliteParameter("@startUnixMs", SqliteType.Integer)
            {
                Value = filter.StartTime.ToUnixTimeMilliseconds(),
            });
            command.Parameters.Add(new SqliteParameter("@endUnixMs", SqliteType.Integer)
            {
                Value = filter.EndTime.ToUnixTimeMilliseconds(),
            });
        }
        else
        {
            command.Parameters.Add(new SqliteParameter("@startTime", SqliteType.Text)
            {
                Value = FormatSqliteTimestamp(filter.StartTime),
            });
            command.Parameters.Add(new SqliteParameter("@endTime", SqliteType.Text)
            {
                Value = FormatSqliteTimestamp(filter.EndTime),
            });
        }
        if (NormalizeGuid(filter.ConversationId) is { } room)
        {
            // EF Core's SQLite provider persists Guid as UPPER-case TEXT and RoomId has no
            // COLLATE NOCASE, so this comparison is case-sensitive. NormalizeGuid returns the
            // canonical lower-case form; upper-case it here to match what is actually stored.
            // (The current-user predicate below lower-cases both sides in SQL instead.)
            command.Parameters.Add(new SqliteParameter("@conversationId", SqliteType.Text)
            {
                Value = room.ToUpperInvariant(),
            });
        }

        if (filter.OnlyCurrentUser)
        {
            command.Parameters.Add(new SqliteParameter("@currentUserId", SqliteType.Text)
            {
                Value = NormalizeGuid(filter.CurrentUserId)?.ToLowerInvariant() ?? string.Empty,
            });
        }

        command.Parameters.Add(new SqliteParameter("@textMessageType", SqliteType.Text)
        {
            Value = TextMessageType,
        });
        return command;
    }

    private async Task<T> ExecuteAsync<T>(
        Func<SqliteConnection, Task<T>> action,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var result = await action(connection).ConfigureAwait(false);
            _connections.EnsureCurrentConnection(connection);
            return result;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("本地聊天数据库结构不完整，请先完成聊天数据迁移。", ex);
        }
        catch (SqliteException ex)
        {
            throw new InvalidOperationException($"读取本地聊天统计失败（SQLite {ex.SqliteErrorCode}）。", ex);
        }
    }

    private Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
        => _connections.OpenReadOnlyConnectionAsync(cancellationToken);

    private static void ValidateFilter(AnalyticsFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.EndTime <= filter.StartTime)
        {
            throw new ArgumentException("统计结束时间必须晚于开始时间。", nameof(filter));
        }

        if (filter.OnlyCurrentUser && NormalizeGuid(filter.CurrentUserId) is null)
        {
            throw new InvalidOperationException("无法确定当前登录用户，不能启用“仅看我发送”。");
        }

        if (!string.IsNullOrWhiteSpace(filter.ConversationId)
            && NormalizeGuid(filter.ConversationId) is null)
        {
            throw new ArgumentException("会话 ID 格式无效。", nameof(filter));
        }
    }

    private static async Task<SchemaCapabilities> GetSchemaCapabilitiesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var key = connection.DataSource;
        if (!string.IsNullOrEmpty(key) && SchemaCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var hasUnix = false;
        var hasSidecar = false;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(chat_messages);";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var hasMessagesTable = false;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                hasMessagesTable = true;
                var col = reader.GetString(1);
                if (string.Equals(col, "CreatedAtUnixMs", StringComparison.OrdinalIgnoreCase))
                {
                    hasUnix = true;
                }
            }

            if (!hasMessagesTable)
            {
                throw new SqliteException("no such table: chat_messages", 1);
            }
        }

        await using (var sidecarCmd = connection.CreateCommand())
        {
            sidecarCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'chat_message_payloads' LIMIT 1;";
            var found = await sidecarCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            hasSidecar = found is not null and not DBNull;
        }

        var result = new SchemaCapabilities(hasUnix, hasSidecar);
        if (!string.IsNullOrEmpty(key))
        {
            SchemaCache[key] = result;
        }

        return result;
    }

    private static async Task<bool> HasRoomLastActivityUnixMsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var key = connection.DataSource;
        if (!string.IsNullOrEmpty(key) && RoomUnixColumnCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var hasColumn = false;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(chat_rooms);";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(reader.GetString(1), "LastActivityUnixMs", StringComparison.OrdinalIgnoreCase))
                {
                    hasColumn = true;
                    break;
                }
            }
        }

        if (hasColumn && !string.IsNullOrEmpty(key))
        {
            RoomUnixColumnCache[key] = true;
        }

        return hasColumn;
    }

    private static string FormatSqliteTimestamp(DateTimeOffset value)
        => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture);

    private static string? NormalizeGuid(string? value)
        => Guid.TryParse(value, out var id) && id != Guid.Empty ? id.ToString("D") : null;

    private static string FormatBucketLabel(DateTimeOffset value, TrendGranularity granularity)
        => granularity switch
        {
            TrendGranularity.Month => value.ToString("yyyy年MM月", CultureInfo.CurrentCulture),
            TrendGranularity.Week => value.ToString("MM-dd", CultureInfo.CurrentCulture) + " 周",
            _ => value.ToString("MM-dd", CultureInfo.CurrentCulture),
        };

    private static string MaskId(string id)
    {
        var compact = id.Replace("-", string.Empty, StringComparison.Ordinal);
        return compact.Length >= 8 ? $"用户 {compact[..4]}…{compact[^4..]}" : "未知成员";
    }
}
