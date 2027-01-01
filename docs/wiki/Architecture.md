# 系统架构

## 1. 解决方案结构

```text
SolarWin.slnx
├── SolarWin/                     # WinUI 3 主应用（net11.0-windows10.0.26100.0）
│   ├── Views/                    # 28 个 XAML 页面与对话框
│   ├── ViewModels/               # MVVM 视图模型（CommunityToolkit.Mvvm）
│   ├── Controls/                 # GPU 自绘控件（FastWin2DImage、热力图、词云等）
│   ├── Services/                 # API、认证、WS、MLS、LiveKit、MCP、通知、天气等
│   ├── Helpers/                  # 缓存、图片解码与加载、壁纸烘烤、深链、并发保护等
│   ├── Data/                     # EF Core 11 DbContext、迁移、冷热表、写泵与本地存储
│   ├── Repositories/             # 聊天分析与 FTS5 全文搜索仓储
│   ├── Models/                   # OpenAPI DTO 与业务模型
│   └── Assets/                   # 应用图标、磁贴、天气图与中文停用词表
├── SolarWin.Native/              # C++20 原生扩展（Media Foundation 视频缩略图）
├── SolarWin.Mls.Native/          # Rust OpenMLS v0.8.1 原生端到端加密引擎（x64）
└── SolarWin.Tests/               # xUnit 单元测试工程（733 项用例）
```

## 2. 分层架构

```mermaid
flowchart TB
    subgraph UI["UI 层（WinUI 3 / Windows App SDK 2.7）"]
        Views["Views（XAML + x:Bind + x:Phase）"]
        Controls["GPU 控件（FastWin2DImage / Win2D 热力图 & 词云）"]
    end

    subgraph VM["状态层（MVVM）"]
        ViewModels["ViewModels（CommunityToolkit.Mvvm 8.4）"]
    end

    subgraph Core["核心服务与计算层（.NET 11 / C# 15）"]
        Auth["AuthService / AccountSessionService / AuthSessionGate"]
        Api["SolarApiClient（HTTP/3、401 刷新、429/5xx 重试）"]
        Ws["ChatWebSocketService / ChatMessageNotifier / IncomingCallService"]
        MlsOrch["MlsClientService / MlsEnvelopeJournal / MlsFanoutOutbox"]
        Media["LiveKitRealtimeCallService / NAudio 3.4 / ScreenCapturePublisher"]
        Simd["SIMD（WordCloudLayoutService / LocalTextTokenizer / PcmAudioSimd）"]
        Mcp["LuckinMcpService / McpBridgeService（MCP 2.5）"]
    end

    subgraph Storage["本地持久化层"]
        Db["EF Core 11 SQLite（WAL + SQLCipher + 热冷拆表）"]
        Pump["ChatWritePump（单写入泵 + PayloadHash 快判）"]
        Fts["SQLite FTS5（trigram 全文检索）"]
        Vault["PasswordVault + Windows DPAPI（CurrentUser）"]
    end

    subgraph Native["原生协同层"]
        Rust["SolarWin.Mls.Native.dll（Rust OpenMLS v0.8.1，x64）"]
        Cpp["SolarWin.Native.dll（C++ Media Foundation）"]
    end

    Views --> ViewModels
    Controls --> Core
    ViewModels --> Auth
    ViewModels --> Api
    ViewModels --> Ws
    ViewModels --> Media
    ViewModels --> Mcp
    ViewModels --> Pump
    Ws --> MlsOrch
    MlsOrch --> Rust
    MlsOrch --> Vault
    Media --> Cpp
    Pump --> Db
    Db --> Fts
    Auth --> Vault
```

## 3. 核心技术栈

| 分类 | 技术 / 包 | 当前版本 |
|---|---|---|
| 运行时与语言 | .NET / C# | `.NET 11` / `C# 15` |
| 桌面 UI | WinUI 3 / Windows App SDK | `2.7.2`（自包含部署） |
| GPU 图形 | `Microsoft.Graphics.Win2D` + DirectComposition | `1.4.0` |
| 图表 | `LiveChartsCore.SkiaSharpView.WinUI` | `2.2.0` |
| MVVM | `CommunityToolkit.Mvvm` / `CommunityToolkit.WinUI` | `8.4.2` / `7.1.2` |
| 数据与 DI | EF Core SQLite / `Microsoft.Extensions.*` / `ProtectedData` | `11.0.1` |
| SQLite 原生层 | `SQLitePCLRaw.bundle_e_sqlite3` | `3.0.5` |
| 端到端加密 | Rust OpenMLS（`SolarWin.Mls.Native`） | `v0.8.1` |
| 实时音视频 | `Livekit.Rtc.Dotnet` / `NAudio` | `1.0.0` / `3.4.0` |
| MCP 集成 | `ModelContextProtocol.AspNetCore` | `2.5.0` |
| 系统集成 | `H.NotifyIcon.WinUI` / `Microsoft.Toolkit.Uwp.Notifications` / `QRCoder` | `2.4.1` / `7.1.3` / `1.10.0` |

## 4. 关键稳定性与隔离设计

- **会话代际闸门（`AuthSessionGate`）**：所有账号切换、登出与移除操作进入统一会话锁并递增代际，在途请求取消或返回旧代际数据时严禁覆盖新账号状态。
- **异步命令兜底与弹窗互斥**：全仓 `[RelayCommand]` 统一开启异常保护，所有 `ContentDialog` 经并发互斥封装调用，避免双击并发崩溃。
- **多账号凭证隔离**：Solar Network 凭证存于 `PasswordVault`；每个账号独立一个 SQLCipher `.db` 文件；瑞幸 MCP 密钥与本地 AI 会话均按 `accountId` 隔离。
- **单机回环 MCP 桥接（`McpBridgeService`）**：可选开启、默认关闭，仅监听 `127.0.0.1`，校验随机 Bearer Token 并拒绝浏览器 `Origin`。
- **深度链接安全（`DeepLinkParser`）**：严格限制 scheme 与 host 精确匹配，防止恶意子串伪造内部导航。

## 5. 240Hz GPU 与 SIMD 优化策略

- **GPU 图像渲染**：`FastWin2DImage` 使用 Win2D + DirectComposition `SpriteVisual` / `CompositionDrawingSurface`，结合 `ImageDecodePolicy` 分桶按目标宽度解码并限制编码字节预算。
- **SIMD 加速**：
  - `WordCloudLayoutService`：SoA `float[]` 连续布局 + `Vector<float>` 碰撞检测；
  - `LocalTextTokenizer`：`SearchValues<string>` / `SearchValues<char>` + `ReadOnlySpan<char>` 零状态机分词；
  - `LiveKitRealtimeCallService` / `PcmAudioSimd`：`Vector<short>` 定点运算处理音频侧音衰减。
- **虚拟化与帧预算**：`PostFeedWindow` / `UiFrameBudget` 按帧预算增量调度更新；布局响应缓存避免 `SizeChanged` 每帧抖动。
