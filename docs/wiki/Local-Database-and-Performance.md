# 本地数据库与性能优化

## 1. 存储模型

- 每个登录账号使用独立的 **SQLCipher** 加密 SQLite 文件，路径为 `%LOCALAPPDATA%\SolarWin\db\{accountId:N}.db`（数据库密钥由 Windows DPAPI 按当前用户保护）。
- 启用 **WAL 模式**，全部写入经由单写入泵 **`ChatWritePump`** 串行化，避免锁竞争与 UI 线程阻塞。
- 读侧提供：`ChatLocalStore`（消息键集分页与冷载荷按需回填）、`RoomLocalStore`（房间列表排序与窄投影）、`ChatAnalyticsRepository`（统计聚合）、`ChatSearchRepository`（FTS5 全文检索）。

## 2. 迁移历史（`SolarWin/Data/Migrations/`）

| 迁移 | 核心改动 |
|---|---|
| `20260724114248_InitialChatMessages` | 建立 `chat_messages` 主表与基础索引 |
| `20260724123859_AddChatRooms` | 建立 `chat_rooms` 表与旧版 `IX_chat_rooms_list` |
| `20260913140000_AddChatMessagesFts` | 建立 `chat_messages_fts`（FTS5 trigram）全文索引 |
| `20261206000100_AddChatAnalyticsTimeIndexes` | 早期统计时间表达式索引 |
| `20261207000100_OptimizeChatMessageMaintenance` | 消息保留与维护索引优化 |
| `20270101000100_SplitChatMessagePayloadsAndUnixTimeIndexes` | **`chat_message_payloads` 冷热拆表** + `CreatedAtUnixMs` / `EffectiveTimeUnixMs` / `SenderAccountId` / `SenderDisplayName` / `PayloadHash` + 整型 B-Tree 索引 + 级联删除触发器 |
| `20270101000200_AddChatRoomsLastActivityUnixMsIndex` | `chat_rooms` 新增 `LastActivityUnixMs` 并用部分索引 `IX_chat_rooms_list_unix` 替换旧 `IX_chat_rooms_list` |

> 注：旧迁移 Designer 与 `ModelSnapshot` 遵循 EF Core 机制维护，升级 EF Core 11 后完全兼容。新迁移已通过端到端 `MigrateAsync()` 与历史数据回填回归测试。

## 3. 消息冷热拆表与单遍统计

- **热表 `chat_messages`**：只保留排序、筛选、正文与加密字段，以及预提取的 `CreatedAtUnixMs`、`EffectiveTimeUnixMs`、`SenderAccountId`、`SenderDisplayName`、`PayloadHash`，大体积原始 JSON 迁移至 1:1 冷表 **`chat_message_payloads`**（仅极小的 `messages.delete` 撤回标记保留内联）。
- **级联清理**：`chat_messages_payload_ad` 触发器在删除热表行时自动清理冷表记录。
- **单遍统计扫描**：`ChatAnalyticsRepository.GetFastDashboardAggregatesAsync` 在单次 SQL 扫描中同时计算热力图、趋势图与小时分布，避免多次扫表与 JSON 解析。
- **写泵加速**：`ChatWritePump` 使用 64-bit `PayloadHash` 跳过未变更消息的重写，并通过预编译原生 `SqliteCommand` 批量 Upsert。

## 4. 房间列表整型排序索引与窄投影

- **为什么改用 `LastActivityUnixMs`**：SQLite 中 `DateTimeOffset` 以 `TEXT` 存储，不同时区偏移下直接按字符串排序会出错，旧查询被迫使用 `julianday(LastActivity)` + 临时 B-Tree 排序。
- **当前方案**：
  - `ChatRoomEntity.LastActivityUnixMs` 由属性 setter 及全部 3 处写入点（`ChatRoomMapper.ApplyLastMessage`、`ChatRoomMapper.ApplyRoomAndSummary`、`ChatWritePump.UpdateRoomPreviewCore`）同步维护，并对 `0` 值做自愈兜底。
  - 部分索引 `IX_chat_rooms_list_unix (Pinned DESC, LastActivityUnixMs DESC, RoomId) WHERE DeletedAt IS NULL`；`RoomLocalStore` 与 `ChatAnalyticsRepository.GetConversationsAsync` 均已切换并经 **`EXPLAIN QUERY PLAN`** 回归测试断言不含 `USE TEMP B-TREE FOR ORDER BY`。
- **窄投影**：
  - `GetRoomSummariesOrderedAsync`（AI 工具与会话选择器）：仅查 `RoomId, Name, Type, LastActivity` 4 列，跳过 `PayloadJson` 与预览 BLOB。
  - `GetRoomReadBoundariesAsync`（全部已读命令）：仅查 `RoomId, LastActivity, LastMessageAt, LastMessageSequence` 4 个标量列。
  - `ChatDataCache.HydrateRoomsFromDiskAsync` 保留完整读取以还原 `Members`（群头像/名称兜底与通知分级）。

## 5. 其他高频场景优化

- **进房 0ms 解锁**：`ChatDataCache.TryGetRoom` `O(1)` 查表 + 本地 MLS 状态即时判定，切入房间立即解锁发送框，本地已解密消息优先上屏，5 路元数据并发单 RTT 拉取。
- **瑞幸菜单离线秒开（SWR）**：按账号与端点隔离缓存门店菜单，打开立即可见并后台静默刷新；新门店采用 3 条截断感知的跨店商品名贪心词典探测，大幅减少搜索 RTT。
- **全文检索**：中文 3 字以上走 FTS5 `trigram`，1–2 字短词回退 `LIKE` 兜底；解密后的 MLS 明文自动回填 FTS5 索引。
