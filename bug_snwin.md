# SolarWin 代码与架构审查汇总（bug_snwin.md）

> 生成时间：2026-11-06 ｜ 方式：9 个并行审查智能体只读审查（未修改任何代码）
> 覆盖维度：架构分层 / 聊天性能 / UI 性能 / 异步线程 / SQLite 数据层 / 安全 / XAML 绑定 / 代码质量 / 原生互操作
> 说明：9 个维度全部完成。每条发现均经读码核实并附 文件:行号；标「待实测」的为静态分析候选，动手前建议先验证热点。

---

## 一、总体评价

**分层健康、基建扎实，问题集中在"正确性小洞 + 热路径未优化 + 头部文件过大"三类。**

- 依赖方向单向、DI 集中注册、接口先行；单写泵/迁移可回滚/SQL 参数化/FTS5 触发器等数据层约束执行到位。
- 传输全 https/wss、无证书校验绕过、随机数全用 RNG、token 存 PasswordVault、无自研 crypto——安全姿态良好，无高危可利用问题。
- 最大系统性风险：**XAML DataTemplate 内 `Mode=OneWay` 漏标**（本次未提交新代码里再次出现）、**token 刷新双通道竞态**、**切账号不清状态**。
- 最大性能候选：**WS 消息 UI 线程重活链**、**会话列表全量刷新风暴**、**启动串行 + 首页串行 RTT 链**、**Home 虚拟化失效**。
- 最大可维护性问题：`ChatDetailViewModel` 5752 行、`SolarApiClient` 4474 行 / `ISolarApiClient` 387 方法、无统一日志（Release 下 39 处 Debug.WriteLine 全蒸发）。
- 原生互操作边界克制自洽（无结构体跨界、释放配对正确、调用约定一致），但**退出不 Dispose 容器**（写泵排队写入丢失、MLS 密钥清零落空）、**x86 原生库两处缺口**、**MLS DLL 构建不可复现**是要点。

---

## 二、优先修复榜（跨维度 · 按收益排序）

| # | 问题 | 位置 | 类型 | 改动量 |
|---|------|------|------|--------|
| 1 | 消息气泡 OneWay 漏标：发送失败无重试按钮、状态冻结、搜索高亮失效 | `Views/ChatDetailPage.xaml:504,511,599,330` + `ViewModels/MessageItemViewModel.cs:302` | 正确性 | 极小 |
| 2 | 房间列表"最后消息/时间/未读"不实时刷新 | `Views/ChatPage.xaml:468,475,482,487` | 正确性 | 极小 |
| 3 | 统计时间过滤格式失真：UTC+8 用户范围偏移 16 小时 | `Repositories/ChatAnalyticsRepository.cs:382-383,268-269` | 正确性 | 小 |
| 4 | 切账号不清 Singleton VM 状态，旧账号数据串给新账号 | `ViewModels/SettingsViewModel.cs:647-653`、`Services/ServiceCollectionExtensions.cs:114-121` | 正确性/隐私 | 中 |
| 5 | ChatEncryptionPage 丢弃 VM 不 Unhook，事件处理器持续泄漏 | `Views/ChatEncryptionPage.xaml.cs:15` | 泄漏 | 极小 |
| 6 | token 刷新双通道竞态 + `_refreshing` 无锁读，可误清 token 踢下线 | `Services/SolarApiClient.cs:4187,4253-4329`、`Services/AuthService.cs:411-444` | 并发 | 中 |
| 7 | AuthService 事件后台线程触发，订阅者直接 Clear UI 集合（命中即崩） | `Services/AuthService.cs:107,442,471...`、`ViewModels/ChatViewModel.cs:57-69` | 并发 | 小 |
| 8 | 统计流 `IsEncrypted=0` 排除已解密 MLS 明文 | `Repositories/ChatAnalyticsRepository.cs:240` | 正确性 | 小 |
| 9 | WS 重连只试一次即永久放弃，无退避/网络感知（聊天推送饿死） | `Services/ChatWebSocketService.cs:204-210,321-338` | 可靠性 | 中 |
| 10 | 启动串行：GetMe/MLS 完成前窗口不显示；GetMe×3 重复请求 | `App.xaml.cs:118-128`、`Services/AuthService.cs:56-79` | 性能 | 中 |
| 11 | 会话列表刷新风暴：typing/read 包也触发 5×HTTP + Clear 全量重建 | `ViewModels/ChatViewModel.cs:363-404,1373-1393` | 性能 | 中 |
| 12 | WS 消息 UI 线程重活链（二次反序列化 + 正则 + ToList 拷贝） | `ViewModels/ChatDetailViewModel.cs:3089-3095,5055-5087` | 性能 | 中 |
| 13 | 首页 6+ 串行 RTT；Home 虚拟化失效（10+ 列表全量实化） | `ViewModels/HomeViewModel.cs:348-409`、`Views/HomePage.xaml:211...` | 性能 | 中 |
| 14 | 视频缩略图 = 整段下载视频再抽帧（上限 1 GiB） | `Helpers/../VideoMediaCache.cs:15,44-76` | 性能 | 中 |
| 15 | 全库无统一日志，Release 下迁移/写泵/WS 失败全盲 | 39 处 `Debug.WriteLine`（`Data/AccountDbContextFactory.cs:285` 等） | 可维护 | 机械 |
| 16 | 写泵静默丢弃计入成功 + 换绑不排空（跨账号写入窗口） | `Data/ChatWritePump.cs:411-424`、`Services/AuthService.cs:566-588` | 数据 | 小 |
| 17 | 退出路径从不 Dispose 容器：写泵排队写入丢失、MLS `sw_mls_close`/密钥清零不执行 | `App.xaml.cs:31,65-70`、`TrayService.cs:308,318` | 资源/数据 | 小 |
| 18 | token 刷新/401/429/5xx 重试管线零测试覆盖 | `SolarWin.Tests/`（grep 零命中） | 测试 | 中 |
| 19 | 撤回探针 COALESCE 使表达式索引失效（搜索层修过 1000x 同款） | `Repositories/ChatAnalyticsRepository.cs:283-291` | 性能 | 极小 |
| 20 | `ChatMessageMapper.ToDto` 每行 4 次全量 JSON 解析（未提交改动内） | `Data/ChatMessageMapper.cs:73,100-102` | 性能 | 极小 |
| 21 | 安全加固四件套：AI Key 明文落盘 / NormalizePath / WebView2 白名单 / 深链校验 | 见第五节 | 安全 | 小-中 |
| 22 | x86 双缺口：LiveKit 无 win-x86 库（通话必败）+ `SolarWin.Native` 导出名修饰不符（缩略图静默失效） | 见第十节 | 平台 | 小 |

---

## 三、正确性 Bug（确定问题，优先修）

### C1【高】消息气泡模板 Mode=OneWay 漏标簇
- `Views/ChatDetailPage.xaml:504`（DeliveryStatusText）、`:511`（FailedVisibility）、`:599`（HighlightOverlayVisibility）、`:330`（TextOpacity）
- x:Bind 默认 OneTime 不订阅 PropertyChanged；`MessageItemViewModel` 原地改值抛 INPC 但 UI 不刷新 → **发送失败时"重试"按钮永远不出现（本次未提交新增代码）**、状态冻结在"同步中"、搜索跳转高亮失效。
- 另需双修：`MessageItemViewModel.cs:302-306` IsHighlighted 缺 `[NotifyPropertyChangedFor(nameof(HighlightOverlayVisibility))]`，只加 Mode 仍不生效。
- 修法：四处补 `Mode=OneWay`（同页 :488/:356 是正确写法）。已通过编译产物 `.g.cs` 交叉验证属实。

### C2【高】房间列表实时性失效
- `Views/ChatPage.xaml:468,475,482,487`（LastMessagePreview/LastMessageTime/UnreadCount/UnreadOpacity）
- 收到新消息房间行不更新，打开房间未读角标不清除，直到滚动复用容器或整页重建。修法：四处补 `Mode=OneWay`。

### C3【高】统计时间过滤系统性失真（UTC+8 偏移 16 小时）
- `Repositories/ChatAnalyticsRepository.cs:382-383`：参数格式 `yyyy-MM-dd HH:mm:ss`（空格）≠ EF 存储格式（`T` 分隔 round-trip），TEXT 比较使起始日整天多算、结束日整天漏算 → 热力图/趋势/贡献/词云范围偏移。
- 测试夹具与参数同格式自洽，掩盖了生产分歧（`ChatAnalyticsServiceTests.cs:340-341`）。修法：参数改 `yyyy-MM-ddTHH:mm:ss.fffffffzzz` 或 `datetime()` 双侧归一；夹具改经 EF 写入。

### C4【高】切账号不清 Singleton VM 状态
- `ViewModels/SettingsViewModel.cs:647-653`（切号成功路径不清任何状态）；`ChatViewModel.cs:60-68` 只在 `IsAuthenticated==false` 才清；`PostsViewModel`/`AiViewModel`（`AiViewModel.cs:23` 的 `_history`）根本不订阅认证事件。
- 结果：切号后旧账号房间/动态/AI 历史/草稿串给新账号。修法：统一 `IAccountScopedState.Reset` 协议或强制订阅 `AuthenticationStateChanged`，切号/登出收敛单一事件源。

### C5【高】ChatEncryptionPage 事件泄漏（确定泄漏路径）
- `Views/ChatEncryptionPage.xaml.cs:15` 构造时无条件 `GetRequiredService<ChatDetailViewModel>()`，但 `OnNavigatedTo` 几乎总被传入 VM 覆盖（`ChatDetailPage.xaml.cs:198`）——被丢弃实例从未 `Unhook()`，每次打开加密页往 singleton `_voiceRecorder.ElapsedChanged` 与通话服务多挂一组处理器。
- 修法：删构造函数解析、仅用导航参数；ctor 副作用改显式 `Attach()/Detach()`。

### C6【中-高】AuthService 事件跨线程 → 后台 Clear UI 集合（命中即崩）
- `Services/AuthService.cs:107,442,471,516,530`（RaiseAuthChanged 全在 ConfigureAwait(false) 续体上触发）→ `ChatViewModel.cs:62-64` 直接 `Rooms.Clear()` 等。WinUI 不为集合变更做线程封送。
- 修法：事件统一经 `DispatcherQueue.TryEnqueue` 在 UI 线程抛出，或订阅者先封送再清集合。

### C7【中-高】token 刷新双通道竞态
- `SolarApiClient.cs:4187`（锁外读 `_refreshing`，并发 401 不等在途刷新直接抛）；`4253-4329`（排队者复检形同虚设会重复刷新）；`AuthService.cs:411-444`（独立通道无协调，切号可与 401 刷新并发消费同一 refresh_token）；失败落 `511` 清 token 即被踢下线。
- 修法：收敛单一下拉（共享 SemaphoreSlim + 时间戳去重），401 等待在途刷新而非立即抛。服务端是否轮换 refresh_token 待验证，但竞态结构确定。

### C8【中】统计流排除已解密 MLS 明文
- `Repositories/ChatAnalyticsRepository.cs:240` 用 `m.IsEncrypted = 0` 过滤，但 MLS 解密只写 `Content` 不改 `IsEncrypted`（`MlsClientService.cs:452-460`）→ 加密会话词云/统计全空。
- 违背项目已确立原则（IsEncrypted 不变要用 Content 谓词，搜索层 `ChatSearchRepository.cs:50-62` 已正确）。修法：改用同款 Content 判定。

### C9【中】通知已读态不更新
- `Views/NotificationsPage.xaml:241,257,324`（UnreadOpacity 等无 Mode）→ "全部标已读"后红点/角标不动。:328"未读"文案硬编码，VM 的 `UnreadLabel` 无人消费。

### C10【中】成员面板在线状态不更新（未提交新代码）
- `Views/ChatDetailPage.xaml:732,733`（PresenceText/LastSeenText 无 Mode）→ 面板打开后状态陈旧。补 `Mode=OneWay`。

### C11【中】LoginViewModel.RunOnUi 同步等待 5 秒 + 超时双跑
- `ViewModels/LoginViewModel.cs:524-568`：超时后后台 inline 再执行一次、队列恢复又执行一次（同一 action 双跑）；TryEnqueue 失败时后台线程直接改绑定属性。`AiViewModel.cs:474-502` 同类。
- 修法：统一为 `ChatDetailViewModel.RunOnUiAsync:5314-5344` 的 TCS+失败取消模式。

### C12【中】LiveKit 拆卸无互斥 / 关窗 sync-over-async
- `LiveKitRealtimeCallService.cs:310-341`：房间断开事件与用户挂断并发 `DisconnectAsync` 双重释放窗口。
- `MainWindow.xaml.cs:258`：UI 线程 `.GetResult()` 等 MCP 停止，续体若需回 UI 即死锁挂窗。

### C13【中】跨账号写入窗口（数据隔离）
- `Services/AuthService.cs:566-588`：登录/换绑 `Bind` 前不排空写泵；写 op 不带账号 ID（`ChatWriteOp.cs`），`ChatWritePump.cs:411,426` 执行时才读 `BoundAccountId` → 旧账号遗留 op 可写进新账号 DB。
- 修法：Bind 前 `CompleteAndDrainAsync`（现成方法），或 op 加 accountId 不匹配即丢弃。

### C14【中】写泵静默丢弃且计入成功
- `Data/ChatWritePump.cs:411-424`：未就绪/迁移失败时整批 `return` 却计 `BatchesSucceeded` → 失败率恒 0（`SettingsViewModel.cs:853-861`）。修法：独立 `DroppedBatches` 计数 + ready gate faulted 暴露到设置页。

### C15【中】OlderMessagesLoaded 死事件 + 无条件滚底
- `ChatDetailViewModel.cs:448`（声明）、`:4103`（触发）——**全仓库无订阅者**，LoadMore 后滚动锚定缺失、位置跳变。修法：接线锚定恢复（插入前记录首可见项，插入后 ChangeView）。
- `ChatDetailViewModel.cs:3077-3081` 等 6 处：每条新消息无条件 `ScrollIntoView`，上翻读历史被拉回底部。修法：贴底检测（距底 ≤72px 才滚）+ 同批合流。

### C16【低】其他确定问题
- 深链主机校验不一致：`DeepLinkParser.cs:52` 用 `Contains("solian.app")`（`evil.com` 可命中），而 `IsSolarUri` 用 Equals/EndsWith——两套标准。
- 悬挂操作：`ChatDetailPage.xaml.cs:138-160`（跳转后控件已卸载仍操作）；`ShellPage.xaml.cs:397-401`（接听后盲等 200ms，导航走则"接通不入会"）。
- `IncomingCallService.cs:75,223` 裸 fire-and-forget ConnectAsync 无 catch。
- async void 入口兜底不全：`HomeViewModel.cs:276` 只 catch SolarApiException，其余异常直达进程终结。
- `RoomLocalStore.cs:115-118` `TryImportLegacyJsonAsync` 是唯一绕过单写泵的写路径（双写者）。
- 搜索"虚表不存在"友好提示的 catch 位置错误（`ChatSearchRepository.cs:174-191`），永远碰不到目标场景。
- `ChatDataCache.cs:190-214` key 大小写回退是死代码（`ToString()` 与 `"D"` 等价），MarkRoomRead 的 L1 清零可能静默不生效。
- 删除会话留孤儿消息命中全局搜索且兜底显示"私聊"（`ChatWritePump.cs:487-493`、`ChatSearchRepository.cs:74-82`）——先确认产品意图。
- `ChatWritePump.cs:177,193-211`：DropOldest 可逐出 `RunFullEvictionOp` 导致保留策略在高负载失效。
- FTS 迁移注释 `content_rowid='rowid'` 与实际 `_rowid_'` 矛盾（`Migrations/20260913140000_AddChatMessagesFts.cs:19-20`）——曾因 rowid 遮蔽出过"搜索全空"事故，注释是回归诱因。

---

## 四、性能优化候选（先实测验证、按收益排序、有边界地改）

### P1【大】启动路径
- `App.xaml.cs:118-128`：`Window.Activate()` 在 `auth.InitializeAsync()`（含网络 GetMe + MLS + 同步写盘）之后——弱网白屏数秒。修法：先 Activate 再后台初始化。
- GetMe/GetMyProfile 被 3 处各打各的（auth / `MainViewModel.cs:148-151` / `HomeViewModel.cs:359-370`），缓存 key 不同互相打不中，最多 3 次。修法：统一缓存 key + single-flight。

### P2【大】首页加载模式
- `HomeViewModel.cs:348-409`：概览 6+ 个独立请求严格串行、全部完成才结束 IsBusy。修法：`Task.WhenAll` 并行（`SettingsViewModel.cs:505` 已有正确范例），运势/IP 降级为延后加载。
- `HomePage.xaml:211,387,511,622...`：8 个 tab 均 `ScrollViewer>StackPanel>ListView`，10+ 个无 MaxHeight 列表虚拟化失效全量实化。修法：列表自滚动 + MinHeight/MaxHeight。
- `HomeViewModel.cs:594-688`：成长区 8 个无分页接口串行全量拉 + `FillListAsync` 逐条 Add（`Helpers/RangeObservableCollection.cs` 的 AddRange 已存在但 Home 没用）。
- HomeViewModel 为 Transient（`ServiceCollectionExtensions.cs:105`），每次回首页全量重拉。修法：概览数据下沉单例缓存服务（天气 FreshDuration 模式可复用）。

### P3【大】聊天域热路径
- `ChatDetailViewModel.cs:3089-3095`：WS 包在 UI 线程 `GetRawText()`（重复分配整段 JSON）→ 二次 Deserialize → VM 构造 → 集合变更。修法：后台反序列化，UI 只做集合变更；`Deserialize(ref JsonElement)` 免字符串分配。
- `ChatViewModel.cs:363-404`：任意 `messages.*` 包（含 typing/read）触发 5×HTTP + `Rooms.Clear()` 全量重建。修法：增量 diff 更新（VM 已有 `UpdatePreview/ApplyUnread`）、过滤 typing/read 触发。
- `VideoMediaCache.cs:15,44-76`：视频缩略图先整段下载（上限 1 GiB）再抽帧。修法：服务端封面或 seek 抽帧；feed 场景与全片缓存分池。

### P4【中】聊天域次级
- `ChatDetailViewModel.cs:1378-1398,5275-5311`：首屏校准每条消息 2 次 VM 构造 + 2 次 Replace + `Messages.ToList().FindIndex` 全表拷贝。修法：收敛单路径。
- `MessageItemViewModel.cs:76-94,463-531`：每条消息最少 2 次 fenced-code 全文正则 + 1 次 URL 扫描。修法：单次扫描共享 MatchCollection。
- 输入框每键击发 typing WS 包无节流（`ChatDetailViewModel.cs:586-596`）+ 建议 HTTP（`:3801`）。修法：typing 2-3 秒节流带尾沿。
- 气泡模板常驻 6 操作按钮 + Entrance/Reposition 动画；LoadMore 双 Reset（`RangeObservableCollection.cs:82-111` 全部 Reset 通知）。
- `ChatDetailViewModel.cs:778`：RefreshEncryptedBubbles 循环内每次 `ToList().FindIndex`（O(n²) 分配）；发送后立即再发一次 Sync（`:4608`）与 WS echo 重复。
- 进房 24 个成员各发一个 GetAccountStatus（`:2080-2106`）。

### P5【中】内容流与图片
- `PostDetailViewModel.cs:316-334`：详情 4 请求串行（后 3 个互相独立可 WhenAll）。
- `PostFeedViewModel.cs:358-365`：合集流一次拉全量再内存分页。
- `PostsViewModel.cs:409-436`：每页 48 条逐条 Add + `Any` 线性查重（O(n·m)）。修法：HashSet + AddRange。
- `DysonFileImageLoader.cs:38,447-452`：640px feed 图不落盘，GPU LRU 64MiB 淘汰后回滚重下。修法：持久化上限提到 640。
- `ActivityHeatmapControl.xaml.cs:94-170` / `WordCloudControl.xaml.cs:100-139`：每次数据变更重建 ~199 个 Button。
- `LinkPreviewService.cs:56-59`：缓存满 256 直接 Clear（缓存踩踏）+ 每预览 2 次 DNS 无缓存。
- `ShellPage.xaml.cs:104-106`：通知徽标 60s 轮询无 in-flight 保护。
- Settings/MainViewModel 构造与刷新路径同步磁盘 IO（`SettingsViewModel.cs:74-85`、`MainViewModel.cs:19,74,148`）。
- `SecurityPage.xaml:11`（8 个 ListView）、`SettingsPage.xaml:65`（4 个）无约束套 ScrollViewer 虚拟化失效。

### P6【中小】数据层
- `ChatMessageMapper.cs:73,100-102`：ToDto 每行 4 次全量 JSON 解析（主反序列化已填充 thread_id 等字段，3 个 Read* 冗余）——**在未提交改动里，落地前修掉**。
- `ChatAnalyticsRepository.cs:283-291`：撤回探针 `COALESCE(...)` 与表达式索引不逐字匹配，seek 失效（搜索层同款问题修后 16,337ms→12.35ms）。修法：去 COALESCE 对齐索引。
- `ChatAnalyticsRepository.cs:240` → Content 谓词（见 C8）。
- `ChatWritePump.cs:501-508`：全量驱逐内联在写泵消费线程，期间 DropOldest 静默丢 op。
- 搜索 LIKE/FTS 排序无全局 CreatedAt 索引、OFFSET 深翻页 O(offset)（当前只用 offset=0 属潜在问题）；满页把"60+"报成"找到 60 条"。

---

## 五、安全加固（无高危；4 中危 + 4 低危）

| # | 严重度 | 问题 | 位置 | 建议 |
|---|--------|------|------|------|
| S1 | 中 | AI API Key / MCP 令牌明文落盘（settings.json） | `Helpers/AppSettings.cs:79-93,115-119` + `SettingsStore.cs:16-51` | DPAPI CurrentUser 加密或入 PasswordVault |
| S2 | 中 | NormalizePath 不拒绝绝对 URL，Bearer 有误发外站纵深隐患 | `Services/SolarApiClient.cs:4465-4473,4169` | 拒绝含 `://` 的输入或断言主机 |
| S3 | 中 | WebView2 验证码页无导航白名单/无 NewWindow 拦截 | `Views/CaptchaDialog.xaml.cs:30-37` | NavigationStarting 白名单 |
| S4 | 中 | 深链主机校验 `Contains` 过弱 + 两套标准不一致 | `Helpers/DeepLinkParser.cs:52` vs `20-22` | 统一 `Equals/EndsWith` 判定 |
| S5 | 低 | 登出不清 OfflineCache 账号画像/本地会话残留 | `Services/AccountSessionService.cs:178-195` | 登出清当前账号缓存键 |
| S6 | 低 | 服务端错误 body 直拼 UI 文案 | `SolarApiException.cs:24-39`、`ApiErrorParser.cs:54-55` | 白名单字段 + 截断脱敏 |
| S7 | 低 | README/CHANGELOG 仍宣称 WebAuthn/社交登录；死链指向已删 docs | `README.md:44,140,150,178`、`CHANGELOG.md:103` | 更新文档 |
| S8 | 低 | 验证码 WebView 不校验 postMessage 来源 | `CaptchaDialog.xaml.cs:32,54-92` | 校验 args.Source |

**已核实干净**：传输全 https/wss、无证书校验绕过、token 存 PasswordVault（多账号槽隔离）、随机数全 RNG、无自研 crypto（MLS 走 OpenMLS+DPAPI）、日志不打 token（Toast 还有 Bearer 脱敏）、LinkPreview 防 SSRF（拒私网 IP）、MCP loopback+定长比较、OAuth/WebAuthn 删除零死引用。

---

## 六、架构与可维护性（长期收益项）

### A1【高】ISolarApiClient 387 方法超胖接口
- `Services/ISolarApiClient.cs:9-1000`。传输动词 + 25+ 业务域挤在一个类型，`SolarApiClient.cs` 4474 行的直接原因。实现内已有 `// —— Drive ——`（:1209）等分段注释，**拆分边界现成**：`IChatApi/IMlsApi/IDriveApi/IWalletApi/... + ISolarTransport`。
- 顺手可提取：92 处 `ParseList` 链式样板 → `GetListAsync<T>`；21 处 catch-NotFound→null → `GetOrNullAsync<T>`。

### A2【高】ChatDetailViewModel 5752 行 God class
- 13 个构造依赖、约 129 方法、混 7 类职责（时间线/通话/MLS/成员/线程/录音/贴纸）。按方法簇拆 `ChatCallPanelViewModel`、`ChatThreadViewModel`、`ChatMembersViewModel` 等，主类留消息时间线。附带修 C5 泄漏（ctor 副作用改 Attach/Detach）。

### A3【中】统一状态抽象缺失
- 47 个 VM 直接继承 ObservableObject，`IsLoading/IsEmpty/HasError` 三态机 332 处手写；`PageStateOverlay` 建好了只有 2/24 页在用（`NotificationsPage.xaml:339`、`PostsPage.xaml:335`）。
- 修法：`PageViewModelBase`（IsBusy/ErrorMessage/IsEmpty + `RunAsync` 包装），新 VM 强制、存量渐进迁移，估计净减 1500-2500 行。

### A4【中】导航分散 + 深链时序竞态
- 导航逻辑 4 处并存（App 深链 / MainWindow / ShellPage tag switch / 各 Page），无 `INavigationService`；深链靠 Low 优先级入队赌时序（`App.xaml.cs:216-259`），失败静默吞异常。修法：路由对象入队 + ShellPage 加载后拉取；tag switch 改类型注册表。

### A5【中】其他架构项
- HomeViewModel 2292 行按 `Load*Async` 章节拆子 VM；ChatViewModel 的双防抖搜索抽离（被 3 个 VM 注入，扇入高）。
- `CaptchaService.cs:41-48` 是全仓唯一 Service→Views 反向依赖（接口签名带 `XamlRoot`），依赖倒置回 View。
- 服务定位器 `App.Services` 61 处/36 文件：VM 内 2 处可直接构造注入（`ChatViewModel.cs:168`、`SettingsViewModel.cs:880`）；ShellPage 的启动编排移到 App/协调器。
- 数据访问三风格并存（Repository/Store/VM 直管 DbContextFactory），边界规则成文。
- Models 命名：`Sn*` 前缀与请求/响应混放（`SnNotification.cs:59-146` 一文件混 4 类）；按域子目录 + 新代码遵守规则、随改随迁。
- MainPage/MainPageViewModel 死代码仍占 DI（`ServiceCollectionExtensions.cs:131`）——全仓无导航到它的路径。
- `MainViewModel.cs:21` lambda 订阅不可退订（singleton 不泄漏但是坏示范）；`McpBridgeService.cs:18-22` 注入 IServiceProvider 仅为转发 IAuthService。
- 反射派发命令（`HomePage.xaml.cs:43-44` 按 magic string GetProperty）——改名即静默失效。
- App 启动 `await auth.InitializeAsync()` 在 `Window.Activate()` 之前（`App.xaml.cs:118-128`，与 P1 同源）。

---

## 七、代码质量与测试

### Q1【高】无统一日志，Release 全盲
- 39 处 `Debug.WriteLine`（`[Conditional("DEBUG")]`）覆盖 DB 迁移失败/写泵丢弃/WS 分发失败等关键路径，Release 构建全部蒸发，线上仅剩 unhandled-exceptions.log。修法：统一 ILogger（文件 sink），先覆盖迁移/写泵/WS/token 刷新四条路径。

### Q2【高】吞异常
- `HomeViewModel.cs` 14 处空 catch + `SafeLoadAsync:2258-2270` 连日志都没有——首页卡片失败与"无数据"无法区分。
- 全库完全空 catch 59 处/20 文件（含注释 267 处）；`LiveKitRealtimeCallService.cs` 47 catch 中 34 个静默；WS 重连失败（`ChatWebSocketService.cs:334-338`）无日志。
- 修法：区分"清理型 catch"（须注释+日志级别）与"未知异常"（必须记录）。

### Q3【高】token 刷新状态机零测试
- `SolarApiClient.cs:4157-4329`（401→refresh→retry、429 Retry-After、5xx 重试）测试项目 grep 零命中。修法：注入 HttpMessageHandler 表驱动测试。

### Q4【中】重复样板
- 列表三态机样板 ≥4 个 VM 逐字重复（`PostFeedViewModel.cs:171-274`、`PostsViewModel.cs:304-407`、`WalletViewModel.cs:135-244`、`ChatDetailViewModel.cs:3906-3995`）；toast-error catch 模板 49 处/5 文件；5 套本地错误映射并存（LoginViewModel/ChatDataCenter/PostDetail/Security/Wallet）→ 统一为 `SolarApiException.UserMessage`。
- 测试夹具 `EnsureCreatedAsync` 绕过生产 `MigrateAsync`（`SolarWinEfSqliteRegressionFixture_20261014.cs:48`），EF 迁移 up/down 零覆盖。

### Q5【低】死代码与杂项
- `Helpers/AvatarImageHelper.cs`（95 行零引用）；`Controls/GpuImage.xaml.cs`（424 行 XAML 零引用，与 FastWin2DImage 重复）；`UnitTest1.cs`（空占位测试制造虚假覆盖）；两个 Range 集合实现并存（`Collections/ObservableRangeCollection.cs` vs `Helpers/RangeObservableCollection.cs`）。
- 仓库根 `docsapi-contract.md`（987KB，与已删 docs/api-contract.md 内容相同——疑似删除时路径粘连残留，git 已跟踪）；docs/ 三文件删除未提交，**提交前先决定去留**。
- 双份 `LogoutAsync` 实现（`MainViewModel.cs:100` vs `MainPageViewModel.cs:32`）行为不一致。
- MLS 原生测试 DLL 缺失时静默通过（`MlsNativeIntegrationTests.cs:14-17`），CI 可能长期假绿。
- 约 50 处死 x:Name（`ChatDetailPage.xaml:373,1164`、`ShellPage.xaml:12,98,104` 等）；`NotificationSettingsItemViewModels.cs` 文件名复数不一致；`SphereExploreViewModel.cs:942` 缺 Async 后缀。

---

## 八、已验证为"干净"的项（免复查）

- **并发基建**：`.Result` 全部核实安全；事件订阅/退订对称（默认 NavigationCacheMode 下 ctor/Unloaded 模式成立）；ChatWritePump 单消费者+有界通道+锁内无 await；迁移门控 RunContinuationsAsynchronously；UI 封送正面样本多（ChatMessageNotifier/EnqueueUi/EnqueueAsync generation 守卫）。
- **数据层**：FTS5 三条触发器齐全且正确处理 RowId 遮蔽；SQL 全参数化零注入；迁移均可回滚、FTS 迁移自愈幂等；keyset 分页规范；MLS 解密→双写→FTS 触发链路完整（解密先于双写）。
- **XAML**：StaticResource/ThemeResource 零缺失；无重复 Style；x:Name↔代码后置一致；WebAuthnDialog 删除干净；约 60 个 ScrollViewer 内列表正确带 MaxHeight；输入控件 Mode 标注正确；Hero 渐变按 Light/Dark 双份。
- **性能基建**：图片管线（双缓存+租约 LRU+in-flight 去重+视口释放）、天气页（取消令牌/版本号/新鲜度/防抖）、UI 消息窗口 200 上限、L1 缓存硬顶设计合理。
- **测试**：FTS5 查询构造/写泵语义/ApiErrorParser/DeepLinkParser 有扎实回归（152 个 Fact+Theory），CI 可无 UI 运行。
- **命名**：Async 后缀、I 前缀、x:Name PascalCase 整体保持良好。

---

## 九、待验证清单（动手前先实测/确认）

1. token 刷新竞态后果取决于服务端是否轮换 refresh_token（结构确定，后果待验证）。
2. 聊天性能 P3/P4 各项为静态分析候选——先 UI 帧分析确认占比，再按收益动手。
3. Home 虚拟化失效的容器数量可用 VisualTreeHelper 计数验证。
4. 深链 `DeepLinkService.HandleUri` 直接 Parse 的入口是否可被外部 URL 触达。
5. 孤儿消息出现在全局搜索是产品意图还是 bug（决定改谓词还是改文案）。
6. `ChatRoomEntity.Pinned` 死列：会话置顶是否在路线图。
7. EF 迁移 `descending: new bool[0]` 与模型 `.IsDescending(true,true)` 是否等价（查 sqlite_master）。
8. 搜索 LIKE 与 FTS trigram 的拉丁字母大小写行为是否一致（补一条往返测试）。

---

## 十、原生互操作与 SDK 集成

### N1【中】退出路径从不 Dispose 服务容器（数据丢失 + 密钥清理落空）
- `SolarWin/App.xaml.cs:31,65-70`、`MainWindow.xaml.cs:239-264`、`Services/TrayService.cs:308,318`（托盘退出直接 `Environment.Exit(0)`）。
- 所有 `IAsyncDisposable` 单例清理成死代码：写泵 `CompleteAndDrainAsync` 不执行（**排队写入丢失**，有界通道 DropOldest）、MLS `sw_mls_close` 与密钥 `ZeroMemory` 不执行、LiveKit 原生资源靠进程终止回收。
- 修法：退出路径限时（如 2s）`await (_services as ServiceProvider).DisposeAsync()`，或至少显式 drain 写泵 + 关 MLS 引擎；托盘 `Exit(0)` 兜底前先完成上述步骤。

### N2【中】x86 平台两处原生库缺口（dumpbin 实测确认）
- **LiveKit 无 win-x86 原生资产**（包 `runtimes/` 仅 x64/arm64/linux/osx）但 README:82 宣称支持 x86、CI 也发布 win-x86——x86 首次通话必然 `DllNotFoundException`（被通用 catch 兜成"媒体连接失败"toast）。修法：`ConnectAsync` 前平台预检 fail-closed 明确提示，或文档功能矩阵标注 x86 通话不可用。
- **`SolarWin.Native` x86 导出名是 stdcall 修饰形式**（`_SolarWin_GenerateVideoThumbnail@24` 等），C# 却以 `ExactSpelling=true` 声明未修饰名（`Services/NativeVideoThumbnailer.cs:8-9`）——x86 缩略图可能静默失效（被 `:51-58` 捕获为静默关闭）。修法：加 .def 文件导出未修饰名。

### N3【中】MLS 原生 DLL 构建不可复现
- `SolarWin.csproj:137-141` 的 `BuildSolarWinMlsNative` 引用 `restore-openmls.ps1`——**该脚本在仓库与全部 git 历史中从未存在**；`vendor/` 被 gitignore；目标无 `Inputs/Outputs`，改 `src/lib.rs` 不触发重建，只能人工重建并重新提交 13MB 预编译二进制。
- 修法：补齐 vendor 获取脚本并文档化 openmls 版本/commit；给目标加增量依据；或 CI 按 tag 产出带版本号+哈希校验的 DLL。

### N4【中】验证码 WebView2 无导航白名单 + 消息来源不校验
- `Views/CaptchaDialog.xaml.cs:31-79`——与安全组 S3/S8 相互印证（同一处代码，两组独立发现）。修法同 S3/S8：`NavigationStarting` 白名单 + 拦截 `NewWindowRequested` + `OnWebMessage` 校验 `args.Source`。

### N5【中】麦克风"静音"不释放采集设备
- `Services/LiveKitRealtimeCallService.cs:348-373`：`SetMicEnabledAsync(false)` 只 `Mute()` 轨道，`WaveInEvent` 继续以 20ms 缓冲采样丢帧——声卡句柄不释放、系统隐私指示灯常亮。修法：disable 时 `StopRecording()` 置空 `_mic`，enable 时重启采集；或 UI 区分"静音"与"停用设备"。

### N6【低】其他原生/SDK 项
- `RemoteAudioSink.SetDevice` 与 `Dispose` 竞态可泄漏 `WaveOutEvent`（`LiveKitRealtimeCallService.cs:1864-1879`）——加 `_disposed` 标志 + `Dispose` 置空幂等。
- teardown 部分释放语句未各自兜底，异常会中断剩余清理并经 fire-and-forget 变未观察异常（`:1541-1546,700-711`）。
- WebView2 用隐式默认用户数据目录 + 应用无单实例防护——双实例时第二个进程 WebView2 初始化失败（`Helpers/WebView2EnvironmentHolder.cs:18-26`）。
- AOT/裁剪当前整体关闭（无现存风险），但保留一组"重开必炸"的反射点：`Helpers/FlexibleJsonConverters.cs:347-357`（MakeGenericType 动态造转换器）、`JsonDefaults.cs:6-30` 全反射序列化。重开 AOT 前先补 `JsonSerializerContext` 源生成 + `EnableTrimAnalyzer`。
- `VideoThumbnailer.cpp:23-24` 诊断导出是死代码且 `thread_local` 跨线程读恒为 0（语义陷阱）；`MlsNativeEngine.cs:11,125-138` 裸 `nint` 非 SafeHandle、`DisposeAsync` 非幂等（二次调用抛 `ObjectDisposedException`）；`DisposeAsync` 后 `ConnectAsync` 不检查 `_disposed`。
- 包管理：`Microsoft.Windows.SDK.BuildTools` 与 `BuildTools.WinApp` 双引待核实是否只需其一；无 `packages.lock.json`（传递依赖可漂移）；`Livekit.Rtc.Dotnet 0.1.3` 极早期版本建议锁版本。

### 正向确认（免复查）
- 无结构体跨界（MLS 全走 JSON 字符串 + 显式 free）；调用约定 Cdecl/StdCall 两侧一致；字符串释放配对正确（`PtrToStringUTF8`+`FreeString` finally ↔ Rust `CString::from_raw`）；Rust `catch_unwind` 兜 panic；LiveKit 半开房间失败路径显式清理、teardown 先退订再断开；FFI 回调全经 `EnqueueUi` 落 UI 线程；原生库打包（Content + ExcludeFromSingleFile）与缺库优雅降级齐备。

---

*审查为只读，未修改任何文件、未运行构建/测试。全部 9 个维度完成。*
