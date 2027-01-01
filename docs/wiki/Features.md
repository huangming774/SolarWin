# 功能模块一览

以下列出 SolarWin 当前主要模块及其对应页面（`SolarWin/Views/`）与视图模型（`SolarWin/ViewModels/`）。

| 模块 | 主要能力 | 对应页面 / VM |
|---|---|---|
| **认证与账号安全** | Padlock 挑战应答、MFA、扫码/设备码登录、WebAuthn、注册与找回、多账号分槽切换、会话与授权应用管理 | `LoginPage` / `RegisterPage` / `RecoverPage` / `SecurityPage` / `CaptchaDialog` |
| **首页** | 分区卡片按账号磁盘快照缓存（14 天 TTL），冷启动先上屏再静默刷新；成长详情可展开/收起 | `HomePage` / `HomeViewModel.*` |
| **即时聊天** | 房间列表与未读计数、WebSocket 实时同步、回复/反应/贴纸/语音/图片/复合卡片、离线 SQLite、FTS5 全局搜索、引用跳转、通知提醒分级（全部/仅提及/关闭/勿扰/关键词） | `ChatPage` / `ChatDetailPage` / `ChatViewModel` / `ChatDetailViewModel.*` |
| **MLS 端到端加密** | 群组开启/重置/重新引导 MLS 加密、成员设备查看、解密消息写入本地 FTS5 索引 | `ChatEncryptionPage` / `MlsClientService` |
| **实时音视频通话** | LiveKit 语音/视频通话、多方宫格与焦点切换、GPU 屏幕共享、来电响铃与弹窗、麦克风/扬声器/摄像头热切换 | `LiveKitRealtimeCallService` / `IncomingCallService` / `ScreenCapturePublisher` |
| **聊天数据中心** | Win2D GPU 7×24 活动热力图、SIMD 词云、消息趋势图（日/周/月）、单遍聚合扫描 | `ChatDataCenterPage` / `ChatDataCenterViewModel` |
| **社区动态与探索** | 公共流/时间线、图文发帖、多图画廊左右/键盘连续预览、英文帖子 AI 译文、领域（Realm）、出版者、贴纸包探索 | `PostsPage` / `PostFeedPage` / `PostDetailPage` / `SphereExplorePage` / `RealmDetailPage` / `PublisherDetailPage` |
| **寻思 & AI 对话** | SSE 流式人格对话、独立会话隔离 AI 聊天；可选开启受隐私开关控制的本地聊天只读工具（查会话、读最近消息、搜记录） | `ThinkingPage` / `AiPage` / `AiLocalChatTools` |
| **钱包** | 多钱包与领域钱包、余额隐私开关、缩写/完整精度、创建/领取/募捐支票、币种兑换（Bits / Golds）、订单与账单支付、收款二维码、按日分组流水、WS 实时同步 | `WalletPage` / `WalletViewModel` |
| **瑞幸咖啡 MCP 点餐** | 城市/门店定位、门店菜单离线秒开（SWR）与跨店词典定向探测、规格定制、购物车与真实下单、DPAPI 密钥按账号隔离 | `OrderPage` / `OrderViewModel.*` / `LuckinMcpService` |
| **DysonFS 网盘** | 文件夹浏览/新建/移动、回收站还原/永久删除、GPU 缩略图网格、带进度上传下载 | `FilesPage` / `FilesViewModel` |
| **天气** | 地理位置排序城市搜索、小时/日预报、空气质量 | `WeatherPage` / `WeatherViewModel` |
| **通知 / 个人页 / 恒星计划 / 设置** | 未读角标与精准前台判定的系统通知、用户资料与签到、订阅管理、自定义壁纸、深浅主题、托盘、缓存清理、版本引导卡片、GitHub 更新检查、可选本机 MCP 桥接 | `NotificationsPage` / `ProfilePage` / `UserProfilePage` / `StellarProgramPage` / `SettingsPage` / `ShellPage` |
