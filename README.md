<div align="center">

# SolarWin

**Solar Network 原生 Windows 桌面客户端**

基于 **WinUI 3 · .NET 11 · DirectComposition · Win2D · Rust OpenMLS** 构建的高性能现代化桌面端

![Version](https://img.shields.io/badge/Version-2.0.10-0078D4?style=flat-square)
![Platform](https://img.shields.io/badge/Platform-Windows%2010%201809%2B%20%7C%2011-0078D4?style=flat-square)
![DotNet](https://img.shields.io/badge/.NET-11.0-512BD4?style=flat-square)
![WinUI](https://img.shields.io/badge/WinUI%203-Windows%20App%20SDK%202.7-0067C0?style=flat-square)
![Arch](https://img.shields.io/badge/Arch-x64%20%7C%20ARM64%20%7C%20x86-2EA44F?style=flat-square)

</div>

---

## 简介

**SolarWin** 是对接 [Solar Network](https://api.solian.app) 官方 API 网关的原生 Windows 客户端，涵盖**社交动态、实时聊天（含 RFC 9420 MLS 端到端加密与 LiveKit 音视频通话）、聊天数据中心、网盘、AI / 寻思、天气、通知、钱包、恒星计划与瑞幸咖啡 MCP 点餐**等完整能力。

项目针对 **240Hz 高刷新率桌面体验** 深度优化了渲染与计算链路：图片与视频帧全链路走 **Win2D + DirectComposition GPU 合成**，高密度 CPU 计算（词云布局、10 万级消息分词、实时音频侧音衰减）全面接入 **.NET 11 SIMD 硬件向量化**。

| 项目 | 说明 |
|---|---|
| 当前版本 | **2.0.10**（见 [CHANGELOG.md](CHANGELOG.md)） |
| 产品显示名 | Solar Network |
| 解决方案 | `SolarWin.slnx` |
| 目标系统 | Windows 10 1809+（`10.0.17763`） / Windows 11 |
| 支持架构 | `x64`（完整功能）/ `ARM64` / `x86` |
| 后端网关 | `https://api.solian.app`（`User-Agent: SolarWin/1.1`） |

---

## 核心技术与工程亮点

### 1. 240Hz 高刷 GPU 渲染与 DirectComposition 合成管线
- **纯 DirectComposition 图片控件（`FastWin2DImage` + `ImageSurfaceCache`）**：
  - 摒弃传统 XAML `<Image>` / `ImageBrush` 与 UI 线程同步 `CanvasImageSource` Flush；
  - 通过 `CanvasComposition.CreateCompositionGraphicsDevice` 在后台线程完成 `CompositionDrawingSurface` 分配与 D2D 绘制，UI 线程热缓存命中仅做指针级 `CompositionSurfaceBrush.Surface` 原子切换（< 0.01ms）；
  - 使用 `SpriteVisual` + `CompositionRoundedRectangleGeometry` 实现纯 DWM GPU 合成线程的圆角裁剪、三线性采样（`MagLinearMinLinearMipLinear`）与淡入动画，配合 360px 视口滞回缓冲与 128 MiB 租约制 GPU LRU 缓存（`LeasedLruCache`），消除滚动闪烁与显存抖动。
- **单层 Win2D GPU 数据可视化**：
  - 聊天活动热力图（`ActivityHeatmapControl`）与词云（`WordCloudControl`）均由原 ~200 个 XAML `Button` 视觉树重构为单个 Win2D `CanvasControl`，通过一次 Direct2D / DirectWrite GPU Draw Pass 渲染全部格子与旋转文本，悬停高亮与点击采用 O(1) 坐标命中反算。
- **全 GPU 视频通话与预烘烤毛玻璃**：
  - LiveKit 本地摄像头预览、远端视频与屏幕共享统一走 Win2D `CanvasBitmap.SetPixelBytes` → GPU 纹理表面管线，移除 CPU `WriteableBitmap` 流拷贝；
  - 壁纸高斯模糊改用 Win2D `GaussianBlurEffect` 一次性 GPU 预烘烤并按文件签名缓存；移除天气卡片逐卡实时 `AcrylicBrush`，大幅降低高刷滚动时的 DWM 填充率开销。
- **列表虚拟化深度调优**：
  - 主列表清空默认 `ItemContainerTransitions`，配置 `CacheLength` 与固定网格尺寸，启用 `x:Phase="1"` 分阶段增量渲染，替换高频模板中的重型 `PersonPicture`，并通过 `x:Load` 卸载闲置 `ProgressRing`。

### 2. .NET 11 SIMD 硬件向量化加速
- **词云碰撞检测（`WordCloudLayoutService`）**：采用 **SoA（Structure-of-Arrays）** 连续 `float[]` 存储已布局矩形，通过 `System.Numerics.Vector<float>` 一次并行检测 8 个（AVX2）/ 16 个（AVX-512）包围盒（兼容 ARM64 NEON），并结合 X/Y 掩码短路退出。
- **10 万级消息分词（`LocalTextTokenizer`）**：基于 .NET 11 **`SearchValues<string>` + `SearchValues<char>`** SIMD 向量化扫描与 `ReadOnlySpan<char>` / `EnumerateMatches` 零状态机遍历，单次向量扫描切分单字停用词并跳过 98%+ 非链接消息的正则匹配；词频统计使用 `CollectionsMarshal.GetValueRefOrAddDefault` 单次哈希更新。
- **实时音频侧音衰减（`LiveKitRealtimeCallService`）**：复用零分配 PCM 缓冲区，借助 `Vector<short>` 定点乘移位（`Widen → Multiply → ShiftRightArithmetic → Narrow`）并行处理 16 路 16-bit 采样，消除音频回调 GC 抖动。

### 3. RFC 9420 MLS 端到端加密（Rust 原生引擎）
- **Rust OpenMLS v0.8.1 原生桥接（`SolarWin.Mls.Native`）**：全部密码学运算在 Rust 原生库内执行，密码套件为 `MLS_128_DHKEMX25519_AES128GCM_SHA256_Ed25519`。
- **纵深防御存储**：每账号独立 **SQLCipher** 加密数据库，数据库密钥与 Ed25519 私钥由 **Windows DPAPI** 按当前 Windows 用户加密保护；密文以 `chat.mls.v2` 传输，解密失败绝不回退明文，非 x64 平台严格 fail-closed。详见 [Wiki · MLS 端到端加密](https://github.com/huangming774/SolarWin/wiki/MLS-Encryption)。

### 4. 本地持久化与全文检索
- **EF Core SQLite（WAL 模式 + 单写入泵 `ChatWritePump`）**：所有聊天记录本地离线持久化，串行化写入避免锁冲突，UI 线程零同步等待。
- **SQLite FTS5 全文搜索**：支持中文 trigram 子串搜索、1–2 字短词 `LIKE` 兜底、回复引用精准跳转，以及解密后明文自动回填索引。

### 5. MCP 协议与跨语言原生协同
- **瑞幸咖啡 MCP 点餐（`LuckinMcpService`）**：集成 `ModelContextProtocol.AspNetCore`（MCP）驱动瑞幸门店查询、全量菜单扫描、规格定制与真实下单，Bearer 密钥经 Windows DPAPI 本机持久化加密存储，支持自定义 MCP 地址。
- **C++ 原生视频缩略图（`SolarWin.Native`）**：基于 Media Foundation 提取视频关键帧并接入 `VideoMediaCache`。

---

## 系统架构

```mermaid
flowchart TB
    subgraph UI["UI 层 (WinUI 3 / Windows App SDK 2.7)"]
        Views["Views (XAML + x:Bind + x:Phase)"]
        Controls["GPU 控件 (FastWin2DImage / Win2D 热力图 & 词云)"]
    end

    subgraph VM["状态层 (MVVM)"]
        ViewModels["ViewModels (CommunityToolkit.Mvvm)"]
    end

    subgraph Core["核心服务与计算层 (.NET 11)"]
        Api["SolarApiClient (401 刷新 / 429 / 5xx 重试)"]
        MlsOrch["MlsClientService / ChatWritePump"]
        Media["LiveKitRealtimeCallService / DysonFileImageLoader"]
        Simd["SIMD 引擎 (WordCloud / LocalTextTokenizer / PCM)"]
        Mcp["LuckinMcpService (MCP 协议)"]
    end

    subgraph Infra["底层与原生桥接"]
        Comp["DirectComposition + Win2D (D3D11 GPU)"]
        Db["SQLite WAL + FTS5 / SQLCipher + DPAPI"]
        Rust["SolarWin.Mls.Native.dll (Rust OpenMLS)"]
        Cpp["SolarWin.Native.dll (C++ Media Foundation)"]
        Net["HTTPS / WebSocket → api.solian.app"]
    end

    Views --> ViewModels
    Controls --> Comp
    ViewModels --> Api & MlsOrch & Media & Simd & Mcp
    Api --> Net
    MlsOrch --> Rust & Db
    Media --> Comp & Cpp
```

---

## 技术栈总览

| 分类 | 技术 / 依赖 | 版本 / 说明 |
|---|---|---|
| 运行时与语言 | .NET 11 / C# 15 | `net11.0-windows10.0.26100.0` |
| 桌面 UI 框架 | WinUI 3 / Windows App SDK | `2.7.2`（自包含部署） |
| GPU 图形与合成 | Win2D (`Microsoft.Graphics.Win2D`) + DirectComposition | `1.4.0`，`SpriteVisual` / `CompositionDrawingSurface` / `CanvasControl` |
| 图表与渲染 | LiveCharts 2 (`LiveChartsCore.SkiaSharpView.WinUI`) / SkiaSharp | `2.2.0` |
| MVVM 与工具 | CommunityToolkit.Mvvm / CommunityToolkit.WinUI | `8.4.2` / `7.1.2` |
| 依赖注入与网络 | `Microsoft.Extensions.DependencyInjection` / `Http` | `11.0.1` |
| 本地数据库 | EF Core SQLite (`11.0.1`) + `SQLitePCLRaw.bundle_e_sqlite3` (`3.0.5`) | WAL + FTS5 + SQLCipher |
| 端到端加密 | Rust OpenMLS `v0.8.1` (`SolarWin.Mls.Native`) + Windows DPAPI | RFC 9420，x64 原生编译 |
| 实时音视频 | LiveKit (`Livekit.Rtc.Dotnet` `1.0.0`) + NAudio (`3.4.0`) | 语音/视频通话、屏幕共享（`Windows.Graphics.Capture`） |
| MCP 集成 | `ModelContextProtocol.AspNetCore` | `2.5.0`（瑞幸咖啡点餐） |
| 原生辅助 | C++ `SolarWin.Native` | Media Foundation 视频缩略图 |
| 系统集成 | `H.NotifyIcon.WinUI` (`2.4.1`) / `Microsoft.Toolkit.Uwp.Notifications` / `QRCoder` (`1.10.0`) | 系统托盘、Toast 通知、二维码、深度链接 `solian://` |

---

## 功能模块一览

| 模块 | 核心能力 |
|---|---|
| **认证与会话** | Padlock 挑战应答、多因素认证、设备码 / 扫码登录、WebAuthn、多账号分槽切换、PasswordVault 凭证存储与 401 自动刷新 |
| **即时聊天** | 房间列表与消息缓存、WebSocket 实时同步、回复/反应/贴纸/语音/图片、离线 SQLite 记录、FTS5 全局全文检索与回复原位跳转 |
| **MLS 端到端加密** | 群组开启/重置/重新引导 MLS 加密、成员设备查看、解密消息自动纳入本地全文索引 |
| **实时音视频通话** | LiveKit 语音与视频通话、多方宫格与焦点切换、GPU 屏幕共享、来电弹窗接听/拒绝、麦克风/扬声器/摄像头热切换 |
| **聊天数据中心** | Win2D GPU 7×24 活动热力图、SIMD 布局 + GPU 渲染词云、消息趋势图、群成员贡献排行 |
| **社区动态与探索** | 公共流/时间线、图文发帖、详情/回复/转发、领域（Realm）、贴纸包与出版者探索 |
| **寻思 & AI 对话** | SSE 流式人格对话、独立会话隔离的 AI 聊天页 |
| **天气** | 地理位置排序城市搜索、小时/日预报、空气质量、原生自适应轻量卡片 |
| **DysonFS 网盘** | 文件夹浏览与创建、缩略图 GPU 网格预览、带进度上传下载 |
| **瑞幸咖啡点餐** | MCP 协议全流程点餐：城市/门店定位、全量菜单扫描与搜索、规格定制、购物车与真实下单、DPAPI 密钥保存 |
| **通知 / 钱包 / 恒星计划 / 设置** | 未读角标与后台系统通知、余额与流水、订阅管理、自定义壁纸（GPU 模糊）、深浅色主题、托盘与缓存清理 |

---

## 仓库结构

```text
.
├── SolarWin.slnx                     # 解决方案入口
├── README.md / CHANGELOG.md          # 项目说明与变更记录
├── .github/workflows/                # CI/CD（构建、测试、MSIX 签名与自动 Release）
├── docs/                             # API 契约、MLS 集成与审计文档
├── SolarWin/                         # WinUI 3 主应用
│   ├── Views/                        # XAML 页面（Shell + 各业务模块）
│   ├── ViewModels/                   # MVVM 视图模型
│   ├── Controls/                     # FastWin2DImage、ImageSurfaceCache、GPU 热力图/词云等
│   ├── Services/                     # API、认证、MLS、LiveKit、SIMD 分词/词云、瑞幸 MCP 等
│   ├── Helpers/                      # GPU 图片加载器、壁纸烘烤、DPAPI、JSON、离线缓存等
│   ├── Data/                         # EF Core DbContext、Migrations、FTS5 DDL
│   ├── Models/                       # DTO 与领域模型
│   └── Assets/                       # 图标、磁贴资源、停用词表
├── SolarWin.Native/                  # C++ 原生库（Media Foundation 视频缩略图）
├── SolarWin.Mls.Native/              # Rust OpenMLS 原生加密引擎（x64）
└── SolarWin.Tests/                   # xUnit 单元测试（733 项用例，含 MLS 与 SQLite 契约测试）
```

---

## 本地构建与测试

### 环境要求
- Windows 10 1809+ 或 Windows 11
- [.NET 11 SDK](https://dotnet.microsoft.com/download)
- Visual Studio 2026（18.12+，需安装 **.NET 桌面开发** 与 **C++ 桌面开发** 工作负载）
- Rust 工具链（仅修改 `SolarWin.Mls.Native` 时需要）

### 构建与运行
> 由于解决方案包含 C++ 项目（`.vcxproj`），完整构建请使用 Visual Studio 或 **Developer PowerShell for VS** 中的 `msbuild`。

```powershell
# 1. 还原并构建完整解决方案（推荐 x64）
msbuild SolarWin.slnx /t:Restore /p:Configuration=Debug /p:Platform=x64
msbuild SolarWin.slnx /t:Build /p:Configuration=Debug /p:Platform=x64

# 2. 运行单元测试（x64 Release）
dotnet test SolarWin.Tests/SolarWin.Tests.csproj -c Release --arch x64 --nologo

# 3. 发布单文件自包含版本（体验 240Hz 流畅度请使用 Release）
msbuild SolarWin/SolarWin.csproj /t:Publish /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64
```

---

## CI/CD 与版本发布

GitHub Actions 在推送 `master`、提交 PR 或推送 `v*` 标签时自动执行：
1. 编译 Rust `SolarWin.Mls.Native` 引擎并运行完整 `SolarWin.Tests` 测试集；
2. 并行打包 `x64` / `ARM64` / `x86` 自包含便携 ZIP 与 MSIX 安装包；
3. 推送与版本号对齐的标签（如 `v2.0.7`）且冒烟检查通过后，自动发布 GitHub Release（含签名 MSIX、`.cer` 证书、便携 ZIP 与 SHA-256 校验清单）。

> **平台差异说明**：
> - `x64`：包含全部功能（含 Rust MLS 端到端加密与 LiveKit 音视频通话）；
> - `ARM64`：支持 LiveKit 音视频通话，不含 MLS 原生加密库（fail-closed）；
> - `x86`：不含 MLS 与 LiveKit 原生库，适合基础浏览与聊天场景。

---

## 下载与代码签名（Download & Code Signing）

- **下载地址**：前往 [GitHub Releases](https://github.com/huangming774/SolarWin/releases) 下载最新版本的 `x64` / `ARM64` / `x86` 自包含便携版（ZIP）与 MSIX 安装包。
- **隐私政策**：详见 [`PRIVACY.md`](PRIVACY.md)。
- **代码签名政策（Code Signing Policy）**：
  - Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/) (program application in progress / pending approval; once enrolled, release artifacts built by GitHub Actions will be signed through SignPath).
  - **角色分工**：项目源码审查、发布审核与签名审批均由仓库维护者（[`huangming774`](https://github.com/huangming774)）负责，仅从本公开仓库的 GitHub Actions 工作流构建并送签官方 Release 产物。
  - **隐私承诺**：本软件不主动向维护者或任何第三方遥测服务器上传个人信息；完整数据说明见 [`PRIVACY.md`](PRIVACY.md)。

---

## 安全与隐私

- **凭证隔离**：Solar Network 账号 Token 存于 Windows **PasswordVault**；瑞幸 MCP 密钥、MLS 数据库密钥及 Ed25519 私钥均通过 **Windows DPAPI** 按当前用户加密保护，永不以明文写入日志。
- **本地数据目录**：偏好设置、壁纸缓存与离线 SQLite 数据库存于 `%LOCALAPPDATA%\SolarWin\`，支持多账号严格数据隔离与一键缓存清理。

---

## 许可证

详见根目录 [`LICENSE.txt`](LICENSE.txt)。
