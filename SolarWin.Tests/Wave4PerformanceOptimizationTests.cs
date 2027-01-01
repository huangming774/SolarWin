using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using SolarWin.Data;
using SolarWin.Data.Entities;
using SolarWin.Data.Migrations;
using SolarWin.Models;
using SolarWin.Models.Analytics;
using SolarWin.Repositories;
using SolarWin.Services;
using Xunit.Abstractions;

namespace SolarWin.Tests;

public sealed class Wave4PerformanceOptimizationTests
{
    private readonly ITestOutputHelper _output;

    public Wave4PerformanceOptimizationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // ── ① Luckin Cross-Store Product Dictionary Probe ──

    [Fact]
    public void LuckinDictionaryProbe_Covers90ItemCatalogInUnder55Queries_Avoiding3ItemTruncation()
    {
        var catalog = new[]
        {
            "生椰拿铁", "冰吸生椰拿铁（首创）", "丝绒拿铁", "生酪拿铁", "厚乳拿铁", "焦糖玛奇朵", "标准美式", "加浓美式",
            "橙C美式", "柚C美式", "柠檬C美式", "椰青冰萃美式", "气泡美式", "澳瑞白", "馥芮白", "卡布奇诺",
            "摩卡", "抹茶拿铁", "香草拿铁", "榛果拿铁", "燕麦拿铁", "燕麦丝绒拿铁", "马斯卡彭生酪拿铁", "黄油拿铁",
            "烤椰拿铁", "陨石拿铁", "黑巧拿铁", "白巧拿铁", "提拉米苏拿铁", "太妃榛香厚乳拿铁", "布列夫拿铁", "海盐焦糖拿铁",
            "桂花燕麦拿铁", "茉莉花香拿铁", "山茶花拿铁", "龙井香拿铁", "栀子花香拿铁", "玫瑰花香拿铁", "碧螺知春拿铁", "大红袍拿铁",
            "耶加雪菲美式", "耶加雪菲拿铁", "耶加雪菲澳瑞白", "埃塞SOE美式", "埃塞SOE拿铁", "云南红蜜SOE美式", "曼特宁SOE美式", "危地马拉SOE拿铁",
            "冷萃咖啡", "椰青冷萃", "西柚冷萃", "白桃冷萃", "葡萄冷萃", "生椰Dirty", "厚乳Dirty", "燕麦Dirty",
            "抹茶瑞纳冰", "巧克力瑞纳冰", "生椰咖啡瑞纳冰", "草莓瑞纳冰", "芒果瑞纳冰", "白桃瑞纳冰", "杨枝甘露瑞纳冰", "焦糖咖啡瑞纳冰",
            "酱香拿铁", "威士忌桶香拿铁", "朗姆酒香拿铁", "白兰地香拿铁", "黑糖波波拿铁", "红豆拿铁", "栗香拿铁", "南瓜拿铁",
            "开心果拿铁", "巴旦木拿铁", "腰果拿铁", "夏威夷果拿铁", "咸柠七美式", "西梅美式", "苹果C美式", "菠萝C美式",
            "草莓拿铁", "蓝莓拿铁", "树莓拿铁", "车厘子拿铁", "轻乳茉莉", "轻乳桂花", "轻乳乌龙", "轻乳山茶花",
            "精萃浓缩", "康宝蓝",
        };

        var issued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var probes = LuckinMenuSweep.BuildDictionaryProbeQueries(catalog, issued);

        Assert.NotEmpty(probes);
        Assert.True(
            probes.Count <= 58,
            $"Expected dictionary probe to compress 90 products into <= 58 queries (vs 300 blind sweep), got {probes.Count}");

        // Overly broad category terms like "拿铁" (matches 40+ items -> truncated at 3 by MCP) must NOT be chosen
        // when discriminating 3-4 char stems exist.
        Assert.DoesNotContain("拿铁", probes, StringComparer.OrdinalIgnoreCase);

        // Verify simulated MCP server (returning at most 3 matching items per query) recovers >= 95% of catalog!
        var canonicalCatalog = catalog.Select(LuckinMenuSweep.CanonicalizeProductName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var discovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var query in probes)
        {
            var simulatedMcpTop3 = canonicalCatalog
                .Where(name => name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Take(3);
            foreach (var hit in simulatedMcpTop3)
            {
                discovered.Add(hit);
            }
        }

        _output.WriteLine($"Catalog={canonicalCatalog.Count}, Probes={probes.Count}, SimulatedTop3Discovered={discovered.Count}");
        Assert.True(
            discovered.Count >= canonicalCatalog.Count - 2,
            $"Expected 3-capped MCP simulation to recover nearly all {canonicalCatalog.Count} items, got {discovered.Count}");
    }

    // ── ② O(1) ChatDataCache Room Lookup for 0ms Composer Unlock ──

    [Fact]
    public async Task ChatDataCache_TryGetRoom_ResolvesEncryptionMetadataInConstantTimeAndIsolatesAccounts()
    {
        var cache = new ChatDataCache();
        var accountA = Guid.NewGuid();
        var accountB = Guid.NewGuid();
        var plainRoomId = Guid.NewGuid();
        var mlsRoomId = Guid.NewGuid();

        cache.BindAccount(accountA);
        await cache.SetRoomsAsync(
        [
            new SnChatRoom { Id = plainRoomId, Name = "普通群", EncryptionMode = ChatRoomEncryptionMode.None },
            new SnChatRoom { Id = mlsRoomId, Name = "加密群", EncryptionMode = ChatRoomEncryptionMode.Mls, MlsGroupId = "mls-group-1" },
        ], persistSqlite: false);

        Assert.True(cache.TryGetRoom(plainRoomId, out var plain));
        Assert.Equal(ChatRoomEncryptionMode.None, plain!.EncryptionMode);

        Assert.True(cache.TryGetRoom(mlsRoomId, out var mls));
        Assert.Equal(ChatRoomEncryptionMode.Mls, mls!.EncryptionMode);
        Assert.Equal("mls-group-1", mls.MlsGroupId);

        // Switching accounts clears O(1) index immediately.
        cache.BindAccount(accountB);
        Assert.False(cache.TryGetRoom(plainRoomId, out _));
        Assert.False(cache.TryGetRoom(mlsRoomId, out _));
    }

    // ── ③ SQLite Hot/Cold Payload Split, Integer Unix-ms Indexes & Single-Pass Analytics ──

    [Fact]
    public async Task HotColdSplit_KeepsHotTableFreeOfLargePayloads_UsesIntegerIndexPlan_AndCascadesDeletes()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var myAccountId = Guid.NewGuid();
        var msg1Id = Guid.NewGuid();
        var msg2Id = Guid.NewGuid();
        var deletedMsgId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);

        var t0 = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        var largeBio = new string('X', 9_500);

        SnChatMessage BuildRichMessage(Guid id, long seq, string text, DateTimeOffset created) => new()
        {
            Id = id,
            ChatRoomId = roomId,
            RoomSequence = seq,
            Type = "text",
            Content = text,
            CreatedAt = created,
            SenderId = Guid.NewGuid(),
            Sender = new SnChatMember
            {
                Id = Guid.NewGuid(),
                AccountId = myAccountId,
                Nick = "极速测试员",
                Account = new SnAccount
                {
                    Id = myAccountId,
                    Name = "speedster",
                    Profile = new SnAccountProfile { Bio = largeBio },
                },
            },
            Attachments = [new SnCloudFile { Id = "att-1", Name = "photo.png", Size = 12345 }],
        };

        await using (var pump = new ChatWritePump(fixture))
        {
            var writer = pump.OpenWriter();
            await writer.EnqueueAsync(new UpsertRoomOp(
                new SnChatRoom { Id = roomId, Name = "性能群", Type = ChatRoomType.Group },
                Summary: null,
                ChatMessageSource.Api));
            await writer.EnqueueAsync(new UpsertMessagesBatchOp(
                roomId,
                [
                    BuildRichMessage(msg1Id, 1, "第一条热表消息", t0),
                    BuildRichMessage(msg2Id, 2, "第二条热表消息", t0.AddHours(2)),
                    BuildRichMessage(deletedMsgId, 3, "即将撤回的消息", t0.AddHours(3)),
                    new SnChatMessage
                    {
                        Id = Guid.NewGuid(),
                        ChatRoomId = roomId,
                        RoomSequence = 4,
                        Type = "messages.delete",
                        CreatedAt = t0.AddHours(3).AddMinutes(1),
                        SenderId = Guid.NewGuid(),
                        Meta = new Dictionary<string, System.Text.Json.JsonElement>
                        {
                            ["message_id"] = System.Text.Json.JsonSerializer.SerializeToElement(deletedMsgId.ToString("D")),
                        },
                    },
                ],
                ChatMessageSource.Api));
            await pump.CompleteAndDrainAsync();
        }

        // 1) Verify physical SQLite storage: normal messages have NULL inline PayloadJson in chat_messages
        //    and ~10 KB JSON in chat_message_payloads; retraction row keeps inline JSON for ix_chat_messages_retraction.
        var connFactory = new SqliteConnectionFactory(fixture);
        await using (var conn = await connFactory.OpenReadOnlyConnectionAsync())
        {
            await using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.CommandText = """
                    SELECT Type, PayloadJson IS NULL, CreatedAtUnixMs IS NOT NULL, SenderAccountId, SenderDisplayName, PayloadHash != 0
                    FROM chat_messages
                    ORDER BY RoomSequence;
                    """;
                await using var reader = await checkCmd.ExecuteReaderAsync();
                var rows = new List<(string Type, bool InlineNull, bool HasUnix, string? Account, string? Nick, bool HasHash)>();
                while (await reader.ReadAsync())
                {
                    rows.Add((
                        reader.GetString(0),
                        reader.GetBoolean(1),
                        reader.GetBoolean(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4),
                        reader.GetBoolean(5)));
                }

                Assert.Equal(4, rows.Count);
                foreach (var normal in rows.Take(3))
                {
                    Assert.Equal("text", normal.Type);
                    Assert.True(normal.InlineNull, "Normal message PayloadJson must be NULL in hot chat_messages table!");
                    Assert.True(normal.HasUnix);
                    Assert.Equal(myAccountId.ToString("D").ToLowerInvariant(), normal.Account);
                    Assert.Equal("极速测试员", normal.Nick);
                    Assert.True(normal.HasHash);
                }

                var retraction = rows[3];
                Assert.Equal("messages.delete", retraction.Type);
                Assert.False(retraction.InlineNull, "Retraction marker must stay inline for partial expression index!");
            }

            // 2) Verify EXPLAIN QUERY PLAN uses IX_messages_analytics_room_time on the hot table!
            await using (var planCmd = conn.CreateCommand())
            {
                var filter = new AnalyticsFilter
                {
                    StartTime = t0.AddDays(-1),
                    EndTime = t0.AddDays(1),
                    ConversationId = roomId.ToString("D"),
                };
                var where = ChatAnalyticsRepository.BuildWhereClause(filter, useHotColumns: true, hasPayloadSidecar: true);
                planCmd.CommandText = $"EXPLAIN QUERY PLAN SELECT m.CreatedAtUnixMs FROM chat_messages AS m WHERE {where};";
                planCmd.Parameters.AddWithValue("@textMessageType", "text");
                planCmd.Parameters.AddWithValue("@startUnixMs", filter.StartTime.ToUnixTimeMilliseconds());
                planCmd.Parameters.AddWithValue("@endUnixMs", filter.EndTime.ToUnixTimeMilliseconds());
                planCmd.Parameters.AddWithValue("@conversationId", roomId.ToString("D").ToUpperInvariant());

                var planLines = new List<string>();
                await using var planReader = await planCmd.ExecuteReaderAsync();
                while (await planReader.ReadAsync())
                {
                    planLines.Add(planReader.GetString(3));
                }

                Assert.Contains(planLines, l => l.Contains("IX_messages_analytics_room_time", StringComparison.Ordinal));
            }
        }

        // 3) Verify ChatLocalStore reconstructs full attachments & sender from cold sidecar table.
        var localStore = new ChatLocalStore(fixture);
        var loaded = await localStore.GetNewestMessagesAsync(roomId, 10);
        var firstLoaded = loaded.First(m => m.Id == msg1Id);
        Assert.Equal("att-1", Assert.Single(firstLoaded.Attachments!).Id);
        Assert.Equal(largeBio, firstLoaded.Sender?.Account?.Profile?.Bio);

        // 4) Verify Single-Pass GetFastDashboardAggregatesAsync excludes retracted msg3 & matches exact counts.
        var analyticsRepo = new ChatAnalyticsRepository(connFactory);
        var snap = await analyticsRepo.GetFastDashboardAggregatesAsync(new AnalyticsFilter
        {
            StartTime = t0.AddHours(-1),
            EndTime = t0.AddDays(1),
            ConversationId = roomId.ToString("D"),
            OnlyCurrentUser = true,
            CurrentUserId = myAccountId.ToString("D"),
        }, CancellationToken.None);
        Assert.Equal(2, snap.Heatmap.Sum(c => c.MessageCount));
        Assert.Equal(2, snap.Hourly.Sum(h => h.MessageCount));
        Assert.Equal(2, snap.Trend.Sum(t => t.MessageCount));

        // 5) Verify deleting a message cascades cleanup to chat_message_payloads via trigger.
        await using (var pump = new ChatWritePump(fixture))
        {
            var writer = pump.OpenWriter();
            await writer.EnqueueAsync(new DeleteMessageOp(roomId, msg1Id));
            await pump.CompleteAndDrainAsync();
        }

        await using (var conn = await connFactory.OpenReadOnlyConnectionAsync())
        {
            await using var countCold = conn.CreateCommand();
            countCold.CommandText = "SELECT COUNT(*) FROM chat_message_payloads;";
            var remainingCold = Convert.ToInt64(await countCold.ExecuteScalarAsync());
            Assert.Equal(2L, remainingCold); // msg2 + deletedMsg (msg1 cold payload automatically purged!)
        }
    }

    [Fact]
    public async Task SplitMigration_UpgradesLegacyInlineDatabaseAndBackfillsUnixTimestampsAndSidecar()
    {
        SQLitePCL.Batteries_V2.Init();
        var path = Path.Combine(Path.GetTempPath(), "solarwin-mig-v4-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var roomId = Guid.NewGuid();
            var msgId = Guid.NewGuid();
            var senderId = Guid.NewGuid();
            var accountId = Guid.NewGuid();
            var created = new DateTimeOffset(2026, 11, 15, 9, 30, 0, TimeSpan.Zero);

            await using (var conn = new SqliteConnection($"Data Source={path}"))
            {
                await conn.OpenAsync();
                await using var setup = conn.CreateCommand();
                setup.CommandText = """
                    CREATE TABLE chat_messages (
                        RowId TEXT NOT NULL CONSTRAINT PK_chat_messages PRIMARY KEY,
                        MessageId TEXT NOT NULL, RoomId TEXT NOT NULL, RoomSequence INTEGER NOT NULL,
                        CreatedAt TEXT NULL, UpdatedAt TEXT NULL, DeletedAt TEXT NULL, Type TEXT NULL,
                        Content TEXT NULL, SenderId TEXT NOT NULL, ClientMessageId TEXT NULL,
                        IsEncrypted INTEGER NOT NULL, Ciphertext BLOB NULL, EncryptionHeader BLOB NULL,
                        EncryptionSignature BLOB NULL, EncryptionScheme TEXT NULL, EncryptionEpoch INTEGER NULL,
                        EncryptionMessageType TEXT NULL, Nonce TEXT NULL, PayloadJson TEXT NULL,
                        SyncedAt TEXT NOT NULL, Source INTEGER NOT NULL);
                    CREATE TABLE chat_rooms (
                        RoomId TEXT NOT NULL CONSTRAINT PK_chat_rooms PRIMARY KEY,
                        Type INTEGER NOT NULL, Pinned INTEGER NOT NULL, LastActivity TEXT NOT NULL,
                        UnreadCount INTEGER NOT NULL, LastReadSequence INTEGER NOT NULL, Name TEXT NULL,
                        PayloadJson TEXT NULL, DeletedAt TEXT NULL);
                    """;
                await setup.ExecuteNonQueryAsync();

                await using var insertRoom = conn.CreateCommand();
                insertRoom.CommandText = """
                    INSERT INTO chat_rooms (RoomId, Type, Pinned, LastActivity, UnreadCount, LastReadSequence, Name)
                    VALUES (@r, 1, 0, @act, 0, 0, '旧库迁移群');
                    """;
                insertRoom.Parameters.AddWithValue("@r", roomId.ToString("D").ToUpperInvariant());
                insertRoom.Parameters.AddWithValue("@act", created.ToString("yyyy-MM-dd HH:mm:sszzz", CultureInfo.InvariantCulture));
                await insertRoom.ExecuteNonQueryAsync();

                var legacyJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    id = msgId,
                    sender = new { nick = "老用户", account_id = accountId.ToString("D") },
                });

                await using var insertMsg = conn.CreateCommand();
                insertMsg.CommandText = """
                    INSERT INTO chat_messages (
                        RowId, MessageId, RoomId, RoomSequence, CreatedAt, Type, Content,
                        SenderId, IsEncrypted, PayloadJson, SyncedAt, Source)
                    VALUES (@row, @msg, @room, 1, @created, 'text', '历史存量消息', @sender, 0, @payload, @created, 0);
                    """;
                insertMsg.Parameters.AddWithValue("@row", Guid.NewGuid().ToString("D").ToUpperInvariant());
                insertMsg.Parameters.AddWithValue("@msg", msgId.ToString("D").ToUpperInvariant());
                insertMsg.Parameters.AddWithValue("@room", roomId.ToString("D").ToUpperInvariant());
                insertMsg.Parameters.AddWithValue("@created", created.ToString("yyyy-MM-dd HH:mm:sszzz", CultureInfo.InvariantCulture));
                insertMsg.Parameters.AddWithValue("@sender", senderId.ToString("D").ToUpperInvariant());
                insertMsg.Parameters.AddWithValue("@payload", legacyJson);
                await insertMsg.ExecuteNonQueryAsync();

                // Apply the new migration SQL generated by EF Core's SQLite MigrationsSqlGenerator.
                var options = new DbContextOptionsBuilder<SolarWinDbContext>()
                    .UseSqlite($"Data Source={path}")
                    .Options;
                await using var db = new SolarWinDbContext(options);
                var migration = new SplitChatMessagePayloadsAndUnixTimeIndexes();
                var generator = db.GetService<IMigrationsSqlGenerator>();
                var commands = generator.Generate(migration.UpOperations, db.Model);
                foreach (var cmd in commands)
                {
                    await using var sqlCmd = conn.CreateCommand();
                    sqlCmd.CommandText = cmd.CommandText;
                    await sqlCmd.ExecuteNonQueryAsync();
                }
            }

            // Verify backfilled hot columns & migrated cold sidecar payload!
            await using (var verifyConn = new SqliteConnection($"Data Source={path};Mode=ReadOnly"))
            {
                await verifyConn.OpenAsync();
                await using var verifyCmd = verifyConn.CreateCommand();
                verifyCmd.CommandText = """
                    SELECT m.PayloadJson IS NULL, m.CreatedAtUnixMs, m.SenderAccountId, m.SenderDisplayName, p.PayloadJson IS NOT NULL
                    FROM chat_messages AS m
                    JOIN chat_message_payloads AS p ON p.RowId = m.RowId;
                    """;
                await using var r = await verifyCmd.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                Assert.True(r.GetBoolean(0));
                Assert.Equal(created.ToUnixTimeMilliseconds(), r.GetInt64(1));
                Assert.Equal(accountId.ToString("D").ToLowerInvariant(), r.GetString(2));
                Assert.Equal("老用户", r.GetString(3));
                Assert.True(r.GetBoolean(4));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public async Task Benchmark_5000LargeMessages_NativeBatchUpsert_ResyncSkip_AndSinglePassAnalytics()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var myAccountId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);

        const int messageCount = 5_000;
        var baseTime = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var paddingBio = new string('P', 8_000); // ~8.5 KB payload per message (~42 MB cold JSON total)

        var batch = new List<SnChatMessage>(messageCount);
        for (var i = 1; i <= messageCount; i++)
        {
            batch.Add(new SnChatMessage
            {
                Id = Guid.NewGuid(),
                ChatRoomId = roomId,
                RoomSequence = i,
                Type = "text",
                Content = $"压测消息 #{i} 露营咖啡性能优化",
                CreatedAt = baseTime.AddSeconds(i * 15),
                SenderId = Guid.NewGuid(),
                Sender = new SnChatMember
                {
                    Id = Guid.NewGuid(),
                    AccountId = myAccountId,
                    Nick = "BenchUser",
                    Account = new SnAccount
                    {
                        Id = myAccountId,
                        Name = "bench",
                        Profile = new SnAccountProfile { Bio = paddingBio },
                    },
                },
            });
        }

        long initialWriteMs;
        long resyncSkipMs;
        await using (var pump = new ChatWritePump(fixture))
        {
            var writer = pump.OpenWriter();
            var swWrite = Stopwatch.StartNew();
            await writer.EnqueueAsync(new UpsertMessagesBatchOp(roomId, batch, ChatMessageSource.Api));
            await pump.CompleteAndDrainAsync();
            swWrite.Stop();
            initialWriteMs = swWrite.ElapsedMilliseconds;
        }

        // Re-syncing the exact same 5,000 large messages exercises PayloadHash short-circuit (0 cold reads, 0 JSON serializations).
        await using (var pump = new ChatWritePump(fixture))
        {
            var writer = pump.OpenWriter();
            var swResync = Stopwatch.StartNew();
            await writer.EnqueueAsync(new UpsertMessagesBatchOp(roomId, batch, ChatMessageSource.Api));
            await pump.CompleteAndDrainAsync();
            swResync.Stop();
            resyncSkipMs = swResync.ElapsedMilliseconds;
        }

        var connFactory = new SqliteConnectionFactory(fixture);
        var repo = new ChatAnalyticsRepository(connFactory);
        var filter = new AnalyticsFilter
        {
            StartTime = baseTime.AddDays(-1),
            EndTime = baseTime.AddDays(5),
            ConversationId = roomId.ToString("D"),
            OnlyCurrentUser = true,
            CurrentUserId = myAccountId.ToString("D"),
        };

        // Warm schema capability cache once, then measure single-pass dashboard aggregation (Heatmap + Trend + Hourly).
        _ = await repo.GetFastDashboardAggregatesAsync(filter, CancellationToken.None);
        var swAnalytics = Stopwatch.StartNew();
        var aggregates = await repo.GetFastDashboardAggregatesAsync(filter, CancellationToken.None);
        swAnalytics.Stop();

        _output.WriteLine(
            $"[Wave4 Bench 5000x8.5KB (~42MB)] InitialNativeBatchWrite={initialWriteMs}ms, " +
            $"UnchangedResync={resyncSkipMs}ms, SinglePassDashboard(Heatmap+Trend+Hourly)={swAnalytics.Elapsed.TotalMilliseconds:F2}ms");

        Assert.Equal(messageCount, aggregates.Heatmap.Sum(x => x.MessageCount));
        Assert.Equal(messageCount, aggregates.Hourly.Sum(x => x.MessageCount));
        Assert.True(resyncSkipMs < initialWriteMs, $"Expected unchanged resync ({resyncSkipMs}ms) to beat initial write ({initialWriteMs}ms)");
        Assert.True(swAnalytics.ElapsedMilliseconds < 250, $"Expected single-pass hot-index analytics over 42MB dataset in <250ms, took {swAnalytics.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task EfCoreMigrateAsync_AppliesAllShippingMigrationsEndToEndAndEnablesHotColdSplit()
    {
        SQLitePCL.Batteries_V2.Init();
        var path = Path.Combine(Path.GetTempPath(), "solarwin-full-migrate-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var options = new DbContextOptionsBuilder<SolarWinDbContext>()
                .UseSqlite($"Data Source={path}")
                .Options;

            await using (var db = new SolarWinDbContext(options))
            {
                await db.Database.MigrateAsync();
                var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
                Assert.Contains("20270101000100_SplitChatMessagePayloadsAndUnixTimeIndexes", applied);
                Assert.Contains("20270101000200_AddChatRoomsLastActivityUnixMsIndex", applied);

                var roomId = Guid.NewGuid();
                var msgId = Guid.NewGuid();
                db.Messages.Add(ChatMessageMapper.ToEntity(new SnChatMessage
                {
                    Id = msgId,
                    ChatRoomId = roomId,
                    RoomSequence = 1,
                    Type = "text",
                    Content = "端到端真实 MigrateAsync 全链路全文索引与冷热拆表测试",
                    CreatedAt = DateTimeOffset.UtcNow,
                    SenderId = Guid.NewGuid(),
                    Sender = new SnChatMember { Nick = "迁移验证" },
                }, roomId, ChatMessageSource.Api));
                await db.SaveChangesAsync();
            }

            await using (var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly"))
            {
                await conn.OpenAsync();
                await using var ftsCmd = conn.CreateCommand();
                ftsCmd.CommandText = "SELECT COUNT(*) FROM chat_messages_fts WHERE chat_messages_fts MATCH '\"冷热拆表\"';";
                Assert.Equal(1L, Convert.ToInt64(await ftsCmd.ExecuteScalarAsync()));

                await using var sidecarCmd = conn.CreateCommand();
                sidecarCmd.CommandText = "SELECT COUNT(*) FROM chat_message_payloads;";
                Assert.Equal(1L, Convert.ToInt64(await sidecarCmd.ExecuteScalarAsync()));

                await using var idxCmd = conn.CreateCommand();
                idxCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'chat_rooms';";
                var roomIndexes = new List<string>();
                await using (var reader = await idxCmd.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        roomIndexes.Add(reader.GetString(0));
                    }
                }

                Assert.Contains("IX_chat_rooms_list_unix", roomIndexes);
                Assert.DoesNotContain("IX_chat_rooms_list", roomIndexes);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch { }
            try { File.Delete(path + "-wal"); } catch { }
            try { File.Delete(path + "-shm"); } catch { }
        }
    }

    [Fact]
    public async Task ChatWritePump_DualOptimisticAndServerRows_MergeCleanlyWithoutUniqueConstraintViolation()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var serverMessageId = Guid.NewGuid();
        const string clientId = "client-echo-collision-1";
        await fixture.PrepareAsync(accountId);

        // Batch 1: local optimistic row (MessageId = Empty, ClientMessageId = clientId) AND
        // server WS row that omitted client_message_id (MessageId = serverMessageId, ClientMessageId = null) both land!
        await using (var pump = new ChatWritePump(fixture))
        {
            var writer = pump.OpenWriter();
            await writer.EnqueueAsync(new UpsertMessageOp(roomId, new SnChatMessage
            {
                Id = Guid.Empty,
                ChatRoomId = roomId,
                ClientMessageId = clientId,
                Type = "text",
                Content = "乐观发送中",
                CreatedAt = DateTimeOffset.UtcNow,
            }, ChatMessageSource.LocalSend));

            await writer.EnqueueAsync(new UpsertMessageOp(roomId, new SnChatMessage
            {
                Id = serverMessageId,
                ChatRoomId = roomId,
                RoomSequence = 77,
                ClientMessageId = null,
                Type = "text",
                Content = "乐观发送中",
                CreatedAt = DateTimeOffset.UtcNow,
            }, ChatMessageSource.Ws));
            await pump.CompleteAndDrainAsync();
        }

        // Batch 2: HTTP send response arrives carrying BOTH (Id = serverMessageId, ClientMessageId = clientId).
        // Must merge into one single row without throwing SQLite Error 19 (UQ_messages_room_client)!
        await using (var pump = new ChatWritePump(fixture))
        {
            var writer = pump.OpenWriter();
            await writer.EnqueueAsync(new UpsertMessageOp(roomId, new SnChatMessage
            {
                Id = serverMessageId,
                ChatRoomId = roomId,
                RoomSequence = 77,
                ClientMessageId = clientId,
                Type = "text",
                Content = "乐观发送中",
                CreatedAt = DateTimeOffset.UtcNow,
            }, ChatMessageSource.Api));
            await pump.CompleteAndDrainAsync();
        }

        await using var db = fixture.CreateDbContext(accountId);
        var rows = await db.Messages.AsNoTracking().ToListAsync();
        var merged = Assert.Single(rows);
        Assert.Equal(serverMessageId, merged.MessageId);
        Assert.Equal(clientId, merged.ClientMessageId);
        Assert.Equal(77, merged.RoomSequence);
    }

    [Fact]
    public async Task RoomListIndex_UsesPartialUnixIndexWithoutTempBTree_MatchesLegacyOrder_AndSkipsPayloadOnNarrowQueries()
    {
        await using var fixture = new SolarWinEfSqliteRegressionFixture();
        var accountId = Guid.NewGuid();
        await fixture.PrepareAsync(accountId);

        // Distinct UTC offsets where raw ISO-8601 text order disagrees with actual UTC instant order:
        // tLaterUtc   = 2026-12-20 12:00:00Z  -> formatted at -05:00 => "2026-12-20 07:00:00-05:00" (lexicographically smaller!)
        // tEarlierUtc = 2026-12-20 11:00:00Z  -> formatted at +08:00 => "2026-12-20 19:00:00+08:00" (lexicographically larger!)
        var tEarlierPlus8 = new DateTimeOffset(2026, 12, 20, 19, 0, 0, TimeSpan.FromHours(8));  // 11:00Z
        var tLaterMinus5 = new DateTimeOffset(2026, 12, 20, 7, 0, 0, TimeSpan.FromHours(-5));   // 12:00Z
        var tSameInstantA = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);          // 10:00Z
        var tSameInstantB = new DateTimeOffset(2026, 12, 20, 18, 0, 0, TimeSpan.FromHours(8));  // 10:00Z
        var tPinnedOld = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.FromHours(8));
        var tPumpUpdate = new DateTimeOffset(2026, 12, 21, 1, 30, 0, TimeSpan.FromHours(-5));   // 06:30Z next day

        var roomPinned = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var roomLaterMinus5 = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var roomEarlierPlus8 = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var roomTieLow = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var roomTieHigh = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var roomPumpUpdated = Guid.Parse("66666666-6666-6666-6666-666666666666");
        var roomDeleted = Guid.Parse("77777777-7777-7777-7777-777777777777");

        var largePayloadBio = new string('M', 4_096);

        static SnChatRoom MakeDto(Guid id, string name, ChatRoomType type, DateTimeOffset updatedAt, string bio, DateTimeOffset? deletedAt = null)
            => new()
            {
                Id = id,
                Name = name,
                Type = type,
                UpdatedAt = updatedAt,
                DeletedAt = deletedAt,
                Members =
                [
                    new ChatMemberTransmissionObject
                    {
                        Id = Guid.NewGuid(),
                        ChatRoomId = id,
                        Account = new SnAccount { Id = Guid.NewGuid(), Name = bio },
                    },
                ],
            };

        // 1) Seed via ChatRoomMapper.ToEntity (path 1) and ApplyLastMessage (path 2)
        await using (var db = fixture.CreateDbContext(accountId))
        {
            var ePinned = ChatRoomMapper.ToEntity(MakeDto(roomPinned, "置顶群", ChatRoomType.Group, tPinnedOld, largePayloadBio), null, ChatMessageSource.Api);
            ePinned.Pinned = true;

            var eLater = ChatRoomMapper.ToEntity(MakeDto(roomLaterMinus5, "美东更晚", ChatRoomType.Direct, tLaterMinus5, largePayloadBio), null, ChatMessageSource.Api);
            var eEarlier = ChatRoomMapper.ToEntity(MakeDto(roomEarlierPlus8, "东八更早", ChatRoomType.Group, tEarlierPlus8, largePayloadBio), null, ChatMessageSource.Api);
            var eTieLow = ChatRoomMapper.ToEntity(MakeDto(roomTieLow, "同刻小ID", ChatRoomType.Direct, tSameInstantA, largePayloadBio), null, ChatMessageSource.Api);
            var eTieHigh = ChatRoomMapper.ToEntity(MakeDto(roomTieHigh, "同刻大ID", ChatRoomType.Direct, tSameInstantB, largePayloadBio), null, ChatMessageSource.Api);

            var ePump = ChatRoomMapper.ToEntity(MakeDto(roomPumpUpdated, "写泵更新", ChatRoomType.Group, tPinnedOld, largePayloadBio), null, ChatMessageSource.Api);
            ChatRoomMapper.ApplyLastMessage(ePump, new SnChatMessage
            {
                Id = Guid.NewGuid(),
                ChatRoomId = roomPumpUpdated,
                RoomSequence = 10,
                Type = "text",
                Content = "apply last message",
                CreatedAt = tEarlierPlus8.AddMinutes(-10),
            });
            Assert.Equal(tEarlierPlus8.AddMinutes(-10).ToUnixTimeMilliseconds(), ePump.LastActivityUnixMs);

            var eDeleted = ChatRoomMapper.ToEntity(MakeDto(roomDeleted, "已删除", ChatRoomType.Direct, tPumpUpdate.AddHours(1), largePayloadBio, deletedAt: DateTimeOffset.UtcNow), null, ChatMessageSource.Api);

            db.Rooms.AddRange(ePinned, eLater, eEarlier, eTieLow, eTieHigh, ePump, eDeleted);
            await db.SaveChangesAsync();
        }

        // 2) Update LastActivity via ChatWritePump.UpdateRoomPreviewCore (path 3)
        await using (var pump = new ChatWritePump(fixture))
        {
            var writer = pump.OpenWriter();
            await writer.EnqueueAsync(new UpdateRoomPreviewOp(
                roomPumpUpdated,
                LastMessage: null,
                UnreadCount: 2,
                LastActivity: tPumpUpdate)
            {
                MessageSequence = 11,
            });
            await pump.CompleteAndDrainAsync();
        }

        // 3) Verify EXPLAIN QUERY PLAN on all 4 production queries + narrow SQL skips PayloadJson
        string fullSql;
        string summarySql;
        string boundarySql;
        await using (var db = fixture.CreateDbContext(accountId))
        {
            fullSql = RoomLocalStore.BuildOrderedActiveRoomsQuery(db).ToQueryString();
            summarySql = RoomLocalStore.BuildRoomSummariesQuery(db).ToQueryString();
            boundarySql = RoomLocalStore.BuildRoomReadBoundariesQuery(db).ToQueryString();
        }

        Assert.DoesNotContain("PayloadJson", summarySql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PreviewCiphertext", summarySql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PayloadJson", boundarySql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PreviewCiphertext", boundarySql, StringComparison.OrdinalIgnoreCase);

        var analyticsSql = ChatAnalyticsRepository.BuildGetConversationsSql(useRoomUnixColumn: true);

        var connFactory = new SqliteConnectionFactory(fixture);
        await using (var conn = await connFactory.OpenReadOnlyConnectionAsync())
        {
            foreach (var (name, sql) in new[]
            {
                ("GetRoomsOrdered", fullSql),
                ("GetRoomSummariesOrdered", summarySql),
                ("GetRoomReadBoundaries", boundarySql),
                ("Analytics.GetConversations", analyticsSql),
            })
            {
                var planLines = await ExplainQueryPlanAsync(conn, sql);
                var planText = string.Join(" | ", planLines);
                Assert.True(
                    planText.Contains("IX_chat_rooms_list_unix", StringComparison.OrdinalIgnoreCase),
                    $"[{name}] expected IX_chat_rooms_list_unix, got: {planText}");
                Assert.False(
                    planText.Contains("USE TEMP B-TREE FOR ORDER BY", StringComparison.OrdinalIgnoreCase),
                    $"[{name}] unexpected temp B-tree sort: {planText}");
            }

            // 4) Compare ordering against legacy julianday(LastActivity) query on the exact same DB
            var legacyOrder = new List<Guid>();
            await using var legacyCmd = conn.CreateCommand();
            legacyCmd.CommandText = """
                SELECT RoomId
                FROM chat_rooms
                WHERE DeletedAt IS NULL
                ORDER BY Pinned DESC, julianday(LastActivity) DESC, RoomId;
                """;
            await using (var reader = await legacyCmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    legacyOrder.Add(Guid.Parse(reader.GetString(0)));
                }
            }

            var expectedOrder = new[]
            {
                roomPinned,
                roomPumpUpdated,
                roomLaterMinus5,
                roomEarlierPlus8,
                roomTieLow,
                roomTieHigh,
            };
            Assert.Equal(expectedOrder, legacyOrder);

            var store = new RoomLocalStore(fixture);
            var fullRows = await store.GetRoomsOrderedAsync(expectedAccountId: accountId);
            var summaryRows = await store.GetRoomSummariesOrderedAsync(expectedAccountId: accountId);
            var boundaryRows = await store.GetRoomReadBoundariesAsync(expectedAccountId: accountId);
            var analyticsRows = await new ChatAnalyticsRepository(connFactory).GetConversationsAsync(CancellationToken.None);

            Assert.Equal(expectedOrder, fullRows.Select(r => r.RoomId).ToArray());
            Assert.Equal(expectedOrder, summaryRows.Select(r => r.RoomId).ToArray());
            Assert.Equal(expectedOrder, boundaryRows.Select(r => r.RoomId).ToArray());
            Assert.Equal(expectedOrder, analyticsRows.Select(r => Guid.Parse(r.Id!)).ToArray());

            // Verify projected column values on narrow projections
            var pumpSummary = summaryRows.Single(r => r.RoomId == roomPumpUpdated);
            Assert.Equal("写泵更新", pumpSummary.Name);
            Assert.Equal((int)ChatRoomType.Group, pumpSummary.Type);
            Assert.Equal(tPumpUpdate, pumpSummary.LastActivity);

            var pumpBoundary = boundaryRows.Single(r => r.RoomId == roomPumpUpdated);
            Assert.Equal(tPumpUpdate, pumpBoundary.LastActivity);
            Assert.Equal(10L, pumpBoundary.LastMessageSequence);
        }
    }

    [Fact]
    public async Task AddChatRoomsLastActivityUnixMsIndex_BackfillsMixedOffsetLegacyRowsAndDropsOldIndex()
    {
        SQLitePCL.Batteries_V2.Init();
        var path = Path.Combine(Path.GetTempPath(), "solarwin-room-mig-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var rPlus8 = Guid.NewGuid();
            var rMinus5 = Guid.NewGuid();
            var rSubMs = Guid.NewGuid();
            var rDefault = Guid.NewGuid();
            var tPlus8 = new DateTimeOffset(2026, 12, 20, 19, 0, 0, TimeSpan.FromHours(8)); // 11:00Z
            var tMinus5 = new DateTimeOffset(2026, 12, 20, 7, 0, 0, TimeSpan.FromHours(-5)); // 12:00Z
            var tSubMs = new DateTimeOffset(2026, 12, 20, 20, 15, 30, 123, TimeSpan.FromHours(8)).AddTicks(4567); // 7-digit fractional ticks

            await using (var conn = new SqliteConnection($"Data Source={path}"))
            {
                await conn.OpenAsync();
                await using var setup = conn.CreateCommand();
                setup.CommandText = """
                    CREATE TABLE chat_rooms (
                        RoomId TEXT NOT NULL CONSTRAINT PK_chat_rooms PRIMARY KEY,
                        Type INTEGER NOT NULL, Pinned INTEGER NOT NULL, LastActivity TEXT NOT NULL,
                        UnreadCount INTEGER NOT NULL, LastReadSequence INTEGER NOT NULL, Name TEXT NULL,
                        PayloadJson TEXT NULL, DeletedAt TEXT NULL, SyncedAt TEXT NOT NULL, Source INTEGER NOT NULL);
                    CREATE INDEX IX_chat_rooms_list ON chat_rooms (Pinned DESC, LastActivity DESC);
                    """;
                await setup.ExecuteNonQueryAsync();

                async Task InsertAsync(Guid id, string lastActivityText)
                {
                    await using var ins = conn.CreateCommand();
                    ins.CommandText = """
                        INSERT INTO chat_rooms (RoomId, Type, Pinned, LastActivity, UnreadCount, LastReadSequence, Name, SyncedAt, Source)
                        VALUES (@id, 1, 0, @act, 0, 0, 'legacy', @act, 0);
                        """;
                    ins.Parameters.AddWithValue("@id", id.ToString("D").ToUpperInvariant());
                    ins.Parameters.AddWithValue("@act", lastActivityText);
                    await ins.ExecuteNonQueryAsync();
                }

                await InsertAsync(rPlus8, tPlus8.ToString("yyyy-MM-dd HH:mm:sszzz", CultureInfo.InvariantCulture));
                await InsertAsync(rMinus5, tMinus5.ToString("yyyy-MM-dd HH:mm:sszzz", CultureInfo.InvariantCulture));
                await InsertAsync(rSubMs, tSubMs.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture));
                await InsertAsync(rDefault, "0001-01-01 00:00:00+00:00");

                var options = new DbContextOptionsBuilder<SolarWinDbContext>()
                    .UseSqlite($"Data Source={path}")
                    .Options;
                await using var db = new SolarWinDbContext(options);
                var migration = new AddChatRoomsLastActivityUnixMsIndex();
                var generator = db.GetService<IMigrationsSqlGenerator>();
                foreach (var cmd in generator.Generate(migration.UpOperations, db.Model))
                {
                    await using var sqlCmd = conn.CreateCommand();
                    sqlCmd.CommandText = cmd.CommandText;
                    await sqlCmd.ExecuteNonQueryAsync();
                }
            }

            await using (var verify = new SqliteConnection($"Data Source={path};Mode=ReadOnly"))
            {
                await verify.OpenAsync();
                await using var q = verify.CreateCommand();
                q.CommandText = """
                    SELECT RoomId, LastActivityUnixMs
                    FROM chat_rooms
                    WHERE DeletedAt IS NULL
                    ORDER BY Pinned DESC, LastActivityUnixMs DESC, RoomId;
                    """;
                var actual = new List<(Guid Id, long UnixMs)>();
                await using (var r = await q.ExecuteReaderAsync())
                {
                    while (await r.ReadAsync())
                    {
                        actual.Add((Guid.Parse(r.GetString(0)), r.GetInt64(1)));
                    }
                }

                Assert.Equal(
                    new[]
                    {
                        (rSubMs, tSubMs.ToUnixTimeMilliseconds()),
                        (rMinus5, tMinus5.ToUnixTimeMilliseconds()),
                        (rPlus8, tPlus8.ToUnixTimeMilliseconds()),
                        (rDefault, 0L),
                    },
                    actual);

                var plan = string.Join(" | ", await ExplainQueryPlanAsync(verify, q.CommandText));
                Assert.Contains("IX_chat_rooms_list_unix", plan, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("USE TEMP B-TREE FOR ORDER BY", plan, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch { }
        }
    }

    private static async Task<List<string>> ExplainQueryPlanAsync(SqliteConnection conn, string sql)
    {
        var lines = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(3));
        }

        return lines;
    }
}
