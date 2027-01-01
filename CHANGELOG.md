# Changelog

## [2.0.10] - 2027-01-01

- **运行时与桌面框架升级**：
  - 全面迁移至 **`.NET 11`（`net11.0-windows10.0.26100.0` / C# 15）**，并同步更新 GitHub Actions CI 工作流（`dotnet-version: 11.0.x`）。
  - 升级 **`Microsoft.WindowsAppSDK`** 由 `1.8.260317003` 至 **`2.7.2`**（同时升级 `Microsoft.Windows.SDK.BuildTools` 至 `10.0.28000.3231`、`Microsoft.Windows.SDK.BuildTools.WinApp` 至 `0.9.0`）。
- **全量 NuGet 依赖升级与大版本适配**：
  - 升级 EF Core / `Microsoft.Data.Sqlite.Core` / `Microsoft.Extensions.*` / `System.Security.Cryptography.ProtectedData` 至 **`11.0.1`**，`SQLitePCLRaw.bundle_e_sqlite3` 至 **`3.0.5`**。
  - 升级 `H.NotifyIcon.WinUI`（`2.4.1`）、`LiveChartsCore.SkiaSharpView.WinUI`（`2.2.0`）、`Livekit.Rtc.Dotnet`（`1.0.0`）、`ModelContextProtocol.AspNetCore`（`2.5.0`）、`NAudio`（`3.4.0`）、`QRCoder`（`1.10.0`）、`Microsoft.NET.Test.Sdk`（`18.13.0`）、`xunit.runner.visualstudio`（`4.0.2`）、`coverlet.collector`（`10.1.1`）。
  - 适配 **`NAudio 3.4.0`**（`WaveOut`、`WaveIn`、`BufferMilliseconds`、`BufferedWaveProvider` 构造器传参、`Span<byte>` 读取），并核查 `ModelContextProtocol.AspNetCore 2.5.0` 的 `server/discover` 自动回退兼容机制。
- **全仓编译警告清零**：替换 4 处 EF Core 11 过时的 `FromSqlInterpolated` 为 `FromSql`，缓存 `SettingsViewModel.RepositoryUri` 消除 `WFO2000`，并为 32 处集合表达式补充显式数组类型消除 `CsWinRT1032`。
- 版本统一升至 `2.0.10`（程序集与 MSIX Identity 为 `2.0.10.0`）。

## [2.0.9] - 2027-01-01

- **架构级性能优化（5x–50x）**：
  - **本地聊天库冷热拆表与整型索引**：将大体积消息 JSON 剥离至 `chat_message_payloads` 冷表，热表 `chat_messages` 页密度提升约 50x，新增 `CreatedAtUnixMs` / `EffectiveTimeUnixMs` 整型覆盖索引、数据中心三图合一单遍聚合扫描，以及写泵 `PayloadHash` 快判与原生预编译批量 Upsert。
  - **聊天进房 0ms 解锁与元数据并行化**：`ChatDataCache` `O(1)` 房间查表与本地活跃 MLS 群即时状态识别实现进房 0ms 解锁发送框，本地已解密消息优先上屏，并将 5 路房间元数据改为单 RTT 并发请求。
  - **点餐菜单离线秒开与跨店词典探测**：瑞幸门店菜单支持按账号与接口隔离的 Stale-While-Revalidate 本地秒开缓存，并新增 3 条截断感知的跨店商品名贪心词典探测。
- **全代码审查安全与稳定性修复**：统一开启全仓异步命令异常保护与 `ContentDialog.ShowSafeAsync()` 并发互斥；加固多账号切换/移除会话锁隔离、瑞幸密钥与 AI 会话缓存按账号隔离、深链严格域名校验、`ApiErrorParser` 非对象 JSON 兼容、打赏 `decimal` 有限值校验、MLS journal 确定性回滚与手动恢复、加密群词云流、`GetForegroundWindow` 前台通知判定与通知分级 `Epoch` 防回写、LiveKit 远端轨道管理及 C++ `VideoThumbnailer` padded stride 安全拷贝。
- 版本统一升至 `2.0.9`（程序集与 MSIX Identity 为 `2.0.9.0`）。

## [2.0.8] - 2026-12-25

- **钱包界面原版功能补齐**：还原原版余额卡片、余额隐私开关、缩写/完整精度切换、多钱包与领域钱包创建、收款二维码与精确收款请求；新增**创建支票**（普通分发与募捐筹款双模式）、**我的支票**（进度、领取、捐款与查找）、**币种兑换**（Bits / Golds 实时换算）、**订单与账单**（Solarpay 支付）以及 WebSocket 实时钱包状态同步与按日分组流水。
- **帖子多图画廊切换预览**：图片预览灯箱支持多图左右悬浮按钮、键盘 `←`/`→`、`PageUp`/`PageDown`、`Home`/`End` 及横向滚轮连续翻页（含 `+N` 折叠隐藏图片与评论区多图），并自动显示页码与重置缩放。
- **动态与聊天增强**：支持帖子与回复内联贴纸解析、英文帖子 AI 译文展开、聊天富媒体/支票/投票/位置/日程复合卡片发送、会话通知提醒分级以及 AI 本地聊天只读工具箱与新版功能引导浮层。
- 版本统一升至 `2.0.8`（程序集与 MSIX Identity 为 `2.0.8.0`）。

## [2.0.7] - 2026-12-21

- 首页各分区新增按账号的磁盘快照缓存（14 天 TTL）：冷启动先显示上次数据，再由网络结果替换；账号被移除时同步清理首页缓存。
- 首页布局重构：分区卡片通过 x:Bind 控制计数与空状态，加载中不再闪现「暂无数据」；成长详情面板支持展开/收起。
- 版本统一升至 `2.0.7`（程序集与 MSIX Identity 为 `2.0.7.0`）。

## [2.0.6] - 2026-12-15

- 优化聊天草稿、历史消息分页和发送状态跟踪，改进连续发送与失败重试。
- 动态列表采用增量更新，按帧调度界面刷新，并限制图片缓存占用。
- 更新 HTTP/3 传输配置和 MLS 批处理支持，补充相关回归测试。

## [2.0.4] - 2026-12-12

### 修复与改进

- **CI 发布签名修复**：修复 `v*` 标签推送时三个架构（x86 / x64 / ARM64）在 `Sign release MSIX` 步骤因未配置 `MSIX_PFX_BASE64` 或空密码参数导致全部失败的问题；未配置仓库签名密钥时自动生成与清单 Publisher 一致的自签名证书完成侧载签名并导出 `.cer`，并加固 Release 校验清单生成。
- **瑞幸咖啡点餐（MCP）**：密钥改由 Windows DPAPI 本机加密持久化并兼容迁移旧 PasswordVault 记录，支持自定义/恢复默认 MCP API 地址；切换页面或重启应用自动恢复密钥、空闲会话过期后只读调用自动重连；重整点餐页为自适应圆角卡片布局并新增可折叠 API 与密钥配置区。
- **应用更新与稳定性**：新增 GitHub Releases 自动检查更新、天气卡片视觉升级、本地 SQLite 维护索引迁移、MLS 成员添加 outbox 与三架构打包冒烟测试。
- 版本统一升至 `2.0.4`（程序集与 MSIX Identity 为 `2.0.4.0`）。

## [2.0.0] - 2026-10-14

### 界面与加载

- 重写天气页：实时天气、小时预报、十日预报与环境指标采用原生自适应布局，移除多层亚克力、光晕和阴影。
- 天气缓存读写移到后台；主天气先显示，空气质量独立更新；预报列表批量更新，刷新失败保留已有内容。
- 城市切换和页面离开时取消旧请求，防止迟到响应覆盖；修复快速搜索和目的地时区处理。
- 图片预览按窗口客户区居中并随窗口变化适配，修正居中留白下的滚轮缩放坐标。
- 视频预览重新计算窗口尺寸，下载和播放失败安全退出；完善 Win2D 控件事件解绑、重新加载和设备恢复。

### 安全与稳定性

- 媒体下载仅对受信任的 API HTTPS 来源发送 Bearer Token，外部图片与视频不再携带账号凭据。曾使用旧版本加载不可信外部媒体的用户建议撤销旧会话并重新登录。
- 修复旧房间缓存导入跨账号写入的竞态，以及账号切换后旧初始化等待不结束的问题。
- 修复搜索进入聊天缺少初始化、发送回显重复、历史跳转分页状态卡住，以及消息编辑/反应/附件更新未同步本地缓存的问题。
- 修复 SQLite DateTimeOffset 排序与保留期限查询，恢复消息年龄和数量清理；修复同批次更新/删除冲突及消息重新出现的问题。
- 修复订单预览与实际购物车不一致，保留已有订单支付入口；修复钱包迟到分页混入其他钱包的问题。
- 修复 Thinking 历史会话 ID 丢失与 AI 旧流式回复污染新会话的问题。
- 扫码登录生成和轮询切换到 `/stargate/auth/qr`，修复旧路由返回 `ROUTE_NOT_FOUND`。

### 验证与范围

- 本地 Debug x64 构建及 224 项测试通过；二维码生成和等待扫码状态已在线验证。
- 手机批准后的完整登录、真实订单/转账、GPU 重置与内存测量、ARM64 和发布包仍需独立验证。
- 版本统一为 `2.0.0`，程序集及 MSIX Identity 为 `2.0.0.0`。

### 新增

- **全局消息全文搜索**：在 ChatPage 顶部搜索框输入即同时搜索用户名与本地聊天记录。聊天结果按时间倒序展示（房间名 + 发送者 + 时间 + 含匹配子串的上下文摘要），点击跳转到 ChatDetailPage 并定位、短暂高亮该消息。基于每账号 SQLite 库内 FTS5 external-content 虚表（trigram 分词器 + 3 个同步触发器）；1–2 字查询（如「露营」）自动降级到 LIKE 兜底
- **回复引用可点击跳原消息**：聊天气泡里的引用块现在可点击，复用上述跳转定位机制

### 修复

- **聊天数据中心「按会话筛选」返回空**（1.1.9 已发布代码）：EF Core 的 SQLite provider 将 Guid 持久化为**大写** TEXT，而 `RoomId` 列没有 `COLLATE NOCASE`，原先把筛选参数规范化为小写后比较，匹配 0 行。参数改按大写绑定（`ChatAnalyticsRepository`）

### 改进

- 新增 EF Migration `20260913140000_AddChatMessagesFts`，为每账号聊天库增加 `chat_messages_fts` FTS5 虚表；随账号库文件整体删除，天然限域。迁移为幂等自愈式（先 DROP 再 CREATE），可修复任何历史遗留的索引状态
- FTS 建表与触发器统一改用 `_rowid_` 定位行：实体主键列 `RowId` 会遮蔽 SQLite 的隐式 `rowid`（标识符大小写不敏感），裸写 `rowid` 会读到 Guid 文本而非行号
- 触发器改为无条件镜像 `Content`，可搜索性完全由查询期谓词决定——与 FTS5 `rebuild` 的行为保持一致，并覆盖撤回消息（`messages.delete`）这类触发器无法表达的情况
- 新增仓储层 DB 测试 `ChatSearchRepositoryTests`（23 项）：在真实 SQLite 上重放迁移 DDL，覆盖 CJK 子串命中、旧行回填、触发器同步、解密恢复无残留 token、撤回/软删/非文本过滤、房间过滤大小写、迁移幂等与 `Down` 清理

### 性能

- **撤回探测走出二次复杂度**：新增部分表达式索引 `ix_chat_messages_retraction`，并把谓词里的 `COALESCE` 去掉（SQLite 按字面匹配表达式索引，包一层即失效且**不报错**）。原先每个候选命中都要解析房间里每条消息约 11 KB 的 `PayloadJson`，代价随群规模**平方增长**（单群 8000 条实测 16,337 ms → 12.35 ms）。测试对查询计划加断言，防止日后被静默改回
- **启用 `mmap_size=256MB`**（写连接与只读连接都设）。这是本工作负载上唯一有效的 pragma：单独实测 3.69x（广命中 FTS）、8.1x（LIKE 扫描）。**`cache_size` 与 `temp_store=MEMORY` 实测 0.99x / 1.00x，等于无效，故不设**
- 真实库上（最大群 530 条）实测：1 字查询 50.06 → 3.57 ms，2 字查询 4.06 → 0.27 ms

本文件记录 SolarWin（Solar Network Windows 客户端）的版本变更。

格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循语义化版本。

---

## [1.1.9] — 2026-09-13

### 新增

- **瑞幸咖啡点餐**：集成 MCP 协议驱动瑞幸 API，完整菜单浏览、规格定制、加购下单流程
  - 全量菜单扫描（loop-until-dry）、中文 / 拼音模糊匹配搜索
  - 规格 / 属性定制（`OrderCustomizeState`）、确认下单与取消订单
  - 瑞幸 Token 安全存储于 Windows PasswordVault
- **恒星计划**：会员订阅状态与管理页（`StellarProgramPage`），档位（Stellar / Nova 等）展示与订阅管理
- **天气城市定位排序**（`GeoCityRanking`）：城市搜索结果按地理位置智能排序
- **视觉资产更新**：应用图标、托盘图标、启动画面与商店徽标全套更新

### 变更

- **钱包**：页面与 ViewModel 大幅重构（`WalletViewModel` +588 行），流水展示增强
- **帖子**：`PostsViewModel` / `PostsPage` 增强，详情页交互改进
- **实时通话**：`LiveKitRealtimeCallService` 改进
- **API 客户端**：`SolarApiClient` 扩展（+265 行），支持恒星计划等新接口
- 新增测试：`LuckinJsonTests` / `LuckinMenuSweepTests` / `LuckinProductAttrsTests` / `GeoCityRankingTests`，MLS 契约测试更新
- 应用版本升至 **1.1.9**（程序集 / MSIX Identity `1.1.9.0`）

---

## [1.1.7] — 2026-08-02

### 新增

- **端到端加密（MLS / RFC 9420）**：聊天房间可开启 MLS 加密，密码套件 `MLS_128_DHKEMX25519_AES128GCM_SHA256_Ed25519`
  - 新增 Rust 原生桥接库 `SolarWin.Mls.Native`（OpenMLS v0.8.1，Windows x64），负责建群、Welcome / 外部 Commit 加群、成员增删、消息加解密等全部密码学操作
  - 每账号独立 SQLCipher 加密数据库；32 字节数据库密钥与 Ed25519 签名私钥由 Windows DPAPI 按当前用户保护
  - 持久化稳定设备 ID，随每个 Padlock MLS 请求发送
  - KeyPackage 库存管理、引导建群、Welcome / Commit 分发、GroupInfo / ratchet-tree 发布、按设备成员管理
  - 入站消息（REST / 同步 / WebSocket）有序处理、解密成功后才 ACK
- **聊天加密设置页**：房间内开启加密、查看成员设备、手动重置 / 重新引导群组

### 安全行为

- 密文以 `chat.mls.v2` 走普通消息发送接口，明文内容永不进入 HTTP 请求体
- 解密失败或引擎不可用时绝不回退为明文发送
- 加密房间内禁止上传新附件 / 语音 / 贴纸等新媒体（尚无加密媒体管线，防止明文泄露）；消息中已有的附件 ID 仍受 MLS 认证保护
- 服务端不允许加密房间切回明文，「关闭加密」控件在 UI 上禁用
- 非 Windows x64 平台 fail-closed：未提供原生库前 MLS 不启用

### 变更

- 新增 MLS 协议契约测试与原生集成测试（`MlsContractTests` / `MlsNativeIntegrationTests`）
- 集成说明见 `docs/mls-integration.md`

---

## [1.1.6] — 2026-08-02

### 新增

- **聊天数据中心**（`ChatDataCenterPage`）：活动热力图 / 词云 / 消息趋势 / 成员贡献排行；`LinkPreviewCard` 链接预览；`CodeSnippetCard` 代码片段语法高亮
- **GPU 图片渲染控件**（`GpuImage` / `FastWin2DImage`）：D3D11 硬件加速解码缩略图，解决大图列表滚动掉帧
- **视频预览**（`VideoPreviewHelper` + C++ `SolarWin.Native` / `VideoThumbnailer`）：Native 侧提取视频关键帧，配合 `VideoMediaCache` 缓存
- **AI 对话页**：`AiPage` 重构为聊天式 AI 交互界面
- **LeasedLruCache**：可租约 LRU 缓存，支撑多规格缩略图流水线

### 修复

- **托盘关闭**：解决 `H.NotifyIcon` 第二窗口导致进程无法退出的问题
- **崩溃处理**：UI Dispatcher 损坏时不再维持托盘进程；未处理异常写入 `unhandled-exceptions.log`
- **Native DLL 打包**：`SolarWin.Native.dll` 现作为 `Content` 正确打入 Build / Publish / MSIX 输出，不再依赖额外 Copy Target
- **聊天消息**：`publisher.gatekept_follows` 等字段 `null` 导致整表反序列化失败；新增 `FlexibleBoolConverter` / `FlexibleInt32Converter`

### 变更

- **GitHub Actions CI/CD** 全面重写：并行 Build + Test → 便携 ZIP → MSIX（含 `MSIX_PFX_BASE64` 签名 secrets）→ SHA256SUMS → Release upload；tag push 自动发版
- `MessageItemViewModel`、`ChatDetailViewModel`、`PostsViewModel` 等核心 ViewModel 重构，消息状态与操作分离
- `ImagePreviewHelper` / `DysonFileImageLoader` 大幅增强，支持多规格缩略图流水线

---

## [1.1.2] — 2026-07-25

### 新增

- **聊天本地持久化**：SQLite WAL 模式单写泵（`ChatWritePump`），聊天记录离线可用
  - EF Core Migrations（可回滚）：消息表 + 房间表
  - `ChatLocalStore` / `RoomLocalStore` 本地缓存，`ChatMessageMapper` / `ChatRoomMapper` 领域映射
  - `SqliteWalConnectionInterceptor` 保证 WAL 连接语义

---

## [1.1.0] — 2026-07-22

### 新增

- **壁纸**：设置页可选本地图片，调节透明度、模糊强度；可勾选「玻璃」或「磨砂」质感；偏好持久化
- **聊天贴纸**：贴纸面板、按包加载、发送 `:{prefix}+{slug}:`；气泡内图片渲染（单条 / 批量 lookup）
- **聊天消息通知**：后台或其它页时，新消息可走系统通知 + 托盘气泡（当前会话不重复弹）
- **寻思**：人格 / 模型对话页，支持 SSE 流式回复
- **天气页**：玻璃拟态仪表盘 UI
- **深度链接**：`solian://` 协议注册与跳转（用户 / 聊天 / 设置等）
- **多账号**：本地账号列表切换与移除
- **探索 / 出版者 / 用户主页** 等 Sphere 相关页面

### 修复

- **帖子加载为空**：`publisher.gatekept_follows` 等 API `null` 布尔导致整表反序列化失败；增加 `FlexibleBoolConverter` / `FlexibleInt32Converter`
- **帖子源**：优先稳定 `/sphere/posts`，并保留时间线 / 精选回退
- **导航图标不显示**：为 `FontIcon` 指定 `SymbolThemeFontFamily` 与主题前景色；壁纸开启时侧栏半透明底
- **托盘图标**：使用 `Assets/icon.ico` 作为托盘与窗口图标

### 变更

- 应用版本升至 **1.1.0**（程序集 / MSIX Identity `1.1.0.0`）
- HTTP `User-Agent` 更新为 `SolarWin/1.1`
- 聊天数据缓存、消息列表与实时同步体验改进
- README 与功能说明同步至当前能力

---

## [1.0.x] — 更早

- 初始 WinUI 3 客户端：Padlock 登录、Shell 导航、聊天 / 网盘 / 通知 / 资料基础能力
- Token PasswordVault 存储与会话恢复
- MSIX / 自包含发布骨架

---

[1.1.0]: https://github.com/ # 可按实际上游仓库填写
