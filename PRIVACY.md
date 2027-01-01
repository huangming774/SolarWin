# Privacy Policy / 隐私政策

**Effective Date / 生效日期**: 2027-01-02  
**Application / 应用名称**: SolarWin (`https://github.com/huangming774/SolarWin`)

---

## English

SolarWin is an open-source (AGPL-3.0) native Windows desktop client for the Solar Network platform. This Privacy Policy explains how SolarWin handles your information.

### 1. No Developer Telemetry, Tracking, or Advertising
SolarWin does **not** include any advertising SDKs, third-party analytics trackers, or developer-operated telemetry servers. The SolarWin maintainer does **not** collect, sell, or receive copies of your account credentials, chat messages, media files, or location data.

### 2. Local Storage & Encryption
To support offline reading, fast startup, and multi-account isolation, SolarWin stores data locally on your device under `%LOCALAPPDATA%\SolarWin\` (or the Windows app package data folder for packaged installations):
- **Account tokens**: Stored using Windows **PasswordVault** (per-account isolated).
- **Local chat database**: Stored in per-account SQLite / SQLCipher databases. Database encryption keys and OpenMLS Ed25519 identity keys are protected with **Windows DPAPI** (`CurrentUser` scope).
- **Third-party credentials**: Optional AI API keys and Luckin Coffee MCP bearer tokens are protected with **Windows DPAPI** (`CurrentUser` scope) and are never written to logs in plaintext.
- **Caches & preferences**: Cached images/video thumbnails, offline snapshots, wallpapers, and app settings.
- **Diagnostic logs**: Local crash/unhandled-exception logs (`unhandled-exceptions.log`) remain on your device and are never uploaded automatically.

### 3. Network Communications & Third-Party Services
SolarWin only connects to external services when required by features you choose to use:
- **Solar Network (`api.solian.app` / user-configured host)**: Authentication, social feeds, messaging, MLS key packages/envelopes, file storage, wallet, notifications, and LiveKit real-time calls. Governed by Solar Network's own privacy policy.
- **Weather / Geolocation**: Only accessed when you open or query weather or nearby store search.
- **AI Chat & Post Translation (optional, user-configured)**: Requests are sent directly from your device to the OpenAI-compatible endpoint you configure using your own API key. Read-only access to local chat history for AI tools is **disabled by default** and requires you to explicitly enable the privacy toggle.
- **Luckin Coffee MCP Ordering (optional, user-configured)**: Connects directly to the MCP endpoint you configure (`https://gwmcp.lkcoffee.com/order/user/mcp` by default) using your own bearer token.
- **GitHub Releases Update Check (`api.github.com`)**: Optionally checks the public latest release metadata on startup (no personal data is sent). You can disable this in Settings.
- **Local Loopback MCP Bridge (optional, disabled by default)**: If enabled, listens strictly on `127.0.0.1` and requires a per-install bearer token while rejecting browser origins.

### 4. Device Permissions
- **Microphone & Webcam**: Used only during voice message recording or LiveKit audio/video calls initiated or answered by you.
- **Location**: Used only when you request automatic location lookup for weather or nearby store discovery. You can deny location access in Windows Settings and enter a city manually.

### 5. Data Control & Deletion
You can manage and remove your data at any time:
- Remove saved accounts, clear cached files/offline snapshots, clear local chat databases, or remove AI/Luckin credentials from **Settings** inside SolarWin.
- Uninstall SolarWin and delete `%LOCALAPPDATA%\SolarWin\` to permanently remove all local data.

### 6. Changes & Contact
Updates to this policy will be published in this repository. For privacy questions or security reports, please open an issue at:  
https://github.com/huangming774/SolarWin/issues

---

## 中文

SolarWin 是一款基于 **AGPL-3.0** 开源的原生 Windows 桌面客户端（对接 Solar Network 平台）。本隐私政策说明 SolarWin 如何处理你的信息。

### 1. 无开发者遥测、追踪与广告
SolarWin **不内置**任何广告 SDK、第三方统计分析器或开发者自建遥测服务器。项目维护者**不会**收集、出售或接收你的账号凭证、聊天记录、媒体文件或位置信息。

### 2. 本地存储与加密保护
为支持离线浏览、快速启动与多账号隔离，SolarWin 仅在你本机的 `%LOCALAPPDATA%\SolarWin\`（或商店/MSIX 包对应的数据目录）保存以下数据：
- **账号令牌**：按账号隔离存储于 Windows **PasswordVault**。
- **本地聊天数据库**：按账号独立保存于 SQLite / SQLCipher 数据库中；数据库密钥与 OpenMLS Ed25519 私钥使用 **Windows DPAPI**（当前用户作用域）加密保护。
- **第三方密钥**：可选的 AI 接口密钥与瑞幸 MCP 密钥同样使用 **Windows DPAPI** 加密保存，绝不以明文写入日志。
- **缓存与偏好设置**：图片/视频缩略图缓存、离线快照、壁纸缓存与应用设置。
- **本地错误日志**：未处理异常日志仅保存在本机，不会自动上传。

### 3. 网络请求与第三方服务
SolarWin 仅在你使用相应功能时直连对应服务：
- **Solar Network（`api.solian.app` 或你配置的地址）**：登录认证、动态、聊天、MLS 密文与密钥包交换、网盘、钱包、通知及 LiveKit 实时音视频通话，遵循 Solar Network 服务本身的隐私政策。
- **天气与地理定位**：仅在你打开天气页或触发定位查询天气、附近门店时调用。
- **AI 对话与帖子翻译（可选，需用户自行配置）**：请求从本机直连你填写的 OpenAI 兼容接口地址；AI 读取本地聊天记录的只读工具**默认关闭**，需你手动开启隐私开关才会启用。
- **瑞幸咖啡 MCP 点餐（可选，需用户自行配置）**：使用你自己填写的密钥直连对应 MCP 端点（默认为 `https://gwmcp.lkcoffee.com/order/user/mcp`）。
- **GitHub 版本检查（`api.github.com`）**：仅拉取公开的最新 Release 版本信息（不发送个人信息），可在设置中关闭。
- **本机 MCP 桥接服务（可选，默认关闭）**：仅绑定 `127.0.0.1` 回环地址，强制校验随机 Bearer Token 并拒绝浏览器来源请求。

### 4. 设备权限用途
- **麦克风 / 摄像头**：仅在你主动录制语音消息、发起或接听 LiveKit 音视频通话时使用。
- **位置信息**：仅在你使用天气自动定位或点餐搜索附近门店时使用；可在 Windows 系统设置中拒绝授权并改为手动输入城市。

### 5. 数据控制与删除
你可以随时在应用**设置**中移除账号、清理缓存与离线数据、清空本地聊天库或清除第三方密钥；卸载应用并删除 `%LOCALAPPDATA%\SolarWin\` 即可彻底清除全部本地数据。

### 6. 变更与联系方式
本隐私政策的更新将直接发布于本仓库。如有隐私或安全问题，请通过 GitHub Issues 联系：  
https://github.com/huangming774/SolarWin/issues
