/* ============================================================================
   SolarWin Official Website — Theme, i18n (zh/en), Live GitHub Release Loader
   No cookies, no analytics, no third-party tracking.
   ============================================================================ */

(() => {
  const REPO = "huangming774/SolarWin";
  const FALLBACK_TAG = "v2.0.10";
  const RELEASES_URL = `https://github.com/${REPO}/releases`;
  const STORAGE_THEME = "solarwin-site-theme";
  const STORAGE_LANG = "solarwin-site-lang";

  const I18N = {
    zh: {
      pageTitle: "SolarWin — 原生 Windows Solar Network 桌面客户端",
      privacyTitle: "隐私政策 — SolarWin",
      navFeatures: "核心功能",
      navPlatforms: "平台支持",
      navDownload: "下载",
      navSecurity: "签名与隐私",
      navWiki: "Wiki",
      navPrivacy: "隐私政策",
      navHome: "返回首页",
      heroBadge: "开源原生客户端 · AGPL-3.0",
      heroTitlePre: "为 Windows 而生的",
      heroTitleAccent: " Solar Network ",
      heroTitlePost: "桌面体验",
      heroSubtitle:
        "基于 WinUI 3 · .NET 11 · Windows App SDK 2.7 · DirectComposition · Win2D 与 Rust OpenMLS 构建。240Hz 丝滑合成、端到端加密聊天、LiveKit 实时音视频通话与本地离线全文检索，一窗尽享。",
      heroDownload: "下载最新版本",
      heroGithub: "GitHub 源码",
      metaOs: "Windows 10 1809+ / Windows 11",
      metaSelfContained: "自包含构建（免装运行时）",
      metaTests: "733 项自动化测试",
      mockSubtitle: "WinUI 3 · .NET 11 · Liquid Glass",
      mockStat1: "高刷 GPU 合成",
      mockStat2: "MLS 端到端加密",
      mockStat3: "开发遥测 / 广告",
      featuresKicker: "FEATURES",
      featuresTitle: "把社交、加密聊天与工具放进一个原生窗口",
      featuresDesc: "面向桌面高频使用场景深度打磨，无 Web 套壳负担。",
      f1Title: "240Hz GPU 渲染与 SIMD",
      f1Desc:
        "图片、缩略图与壁纸全链路走 Win2D + DirectComposition 合成；词云布局、分词与音频衰减全面启用 .NET 11 SIMD 向量化。",
      f2Title: "RFC 9420 MLS 端到端加密",
      f2Desc:
        "x64 内置 Rust OpenMLS 原生加密引擎，私钥与 SQLCipher 本地库密钥经 Windows DPAPI 保护，解密失败严格 fail-closed。",
      f3Title: "LiveKit 实时音视频与屏幕共享",
      f3Desc:
        "支持多方语音/视频通话、焦点宫格、GPU 屏幕共享、来电响铃弹窗与音频设备热切换（NAudio 3.4 + LiveKit 1.0）。",
      f4Title: "离线 SQLite 与聊天数据中心",
      f4Desc:
        "消息冷热拆表与整型时间索引，单遍聚合生成 7×24 活动热力图、词云与趋势图；支持 FTS5 中文全文搜索与引用跳转。",
      f5Title: "社交动态、探索与多图画廊",
      f5Desc:
        "公共流/时间线、图文发帖、多图左右与键盘连续翻页预览、内联贴纸、英文帖子 AI 译文、领域与出版者探索。",
      f6Title: "钱包、网盘、AI 与瑞幸 MCP 点餐",
      f6Desc:
        "还原完整钱包（支票、兑换、账单与二维码）；支持 DysonFS 网盘、独立会话 AI/寻思，以及门店离线秒开的瑞幸咖啡点餐。",
      m1Label: "733 项测试全绿（含 OpenMLS FFI）",
      m2Label: "切入会话即可解锁输入",
      m3Label: "消息热冷拆表页密度提升",
      m4Label: "Release 排除冗余 PDB 瘦身",
      platformsKicker: "PLATFORMS",
      platformsTitle: "架构与功能支持矩阵",
      platformsDesc: "全部架构均为自包含构建，下载即用，无需另装 .NET 11 或 Windows App Runtime。",
      thArch: "架构",
      thCore: "社交 / 聊天 / 钱包 / 网盘 / 点餐",
      thCalls: "LiveKit 音视频通话",
      thMls: "Rust MLS 端到端加密",
      thR2R: "ReadyToRun 预编译",
      badgeSupported: "支持",
      badgeNoNative: "不含原生库",
      badgeFailClosed: "不含（fail-closed）",
      badgeOn: "开启",
      badgeOff: "关闭",
      dlKicker: "DOWNLOAD",
      dlTitle: "下载 SolarWin",
      dlDesc: "自动从 GitHub Releases 获取最新发布版本，也支持校验 SHA-256 哈希。",
      dlLoading: "正在获取 GitHub 最新发布信息…",
      dlLatestPrefix: "最新版本",
      dlFallbackPrefix: "当前显示默认版本",
      dlAllReleases: "查看全部版本与更新日志 →",
      dlRecommended: "推荐",
      dlX64Desc: "适合绝大多数 Intel / AMD 64 位电脑，包含全部功能（含 MLS 端到端加密与 LiveKit 通话）。",
      dlArm64Desc: "适合 Snapdragon X / Surface Pro 等 Windows on ARM 设备，支持 LiveKit 通话（不含 MLS 原生库）。",
      dlX86Desc: "适合老旧 32 位 Windows 系统，提供基础浏览与聊天能力（不含 MLS 与 LiveKit 原生库）。",
      dlMsix: "下载 MSIX 安装包",
      dlPortable: "下载便携版 ZIP",
      dlCer: "下载自签名证书 (.cer)",
      dlChecksums: "校验清单：SHA256SUMS.txt",
      dlReq:
        "系统要求：Windows 10 1809+（10.0.17763.0）或 Windows 11。升级 .NET 11 后，x64/x86 版本最低要求 CPU 支持 SSE4.2（x86-64-v2，2009 年后的主流处理器均支持）。首次运行若未经过商店/公信签名，MSIX 安装前需信任对应 .cer 或直接使用便携版 ZIP。",
      secKicker: "TRUST & PRIVACY",
      secTitle: "代码签名政策与开源透明",
      secDesc: "所有发布产物均由 GitHub Actions 从公开源码自动构建。",
      signingTitle: "代码签名政策（Code Signing Policy）",
      signingP1:
        "Free code signing provided by SignPath.io, certificate by SignPath Foundation.（项目已提交开源签名申请；正式接入后，GitHub Actions 构建的官方 Release 产物将经由 SignPath Foundation 签名。）",
      signingP2:
        "源码审查、发布审核与签名审批均由仓库维护者 huangming774 负责，仅对本公开仓库的官方工作流产物发起签名。若通过 Microsoft Store 安装，微软会在上架时免费自动使用官方证书重签名。",
      privacyCardTitle: "隐私保护与开源协议",
      privacyP1:
        "SolarWin 无广告、无追踪、无开发者遥测服务器。账号令牌存于 Windows PasswordVault；MLS 密钥、SQLCipher 数据库密钥与第三方 API 密钥均通过 Windows DPAPI（CurrentUser）加密保护。",
      privacyLink: "阅读完整隐私政策 →",
      wikiLink: "阅读项目 Wiki →",
      footerDisclaimer:
        "声明：SolarWin 是对接 Solar Network（api.solian.app）的开源第三方 Windows 桌面客户端，与官方团队无隶属关系。本网站不使用 Cookie 或任何统计追踪脚本。",
      privacyHeading: "隐私政策",
      privacyMeta: "生效日期：2027-01-02 · 适用应用：SolarWin（AGPL-3.0）",
      privacyBody: `
        <p>SolarWin 是一款基于 <strong>AGPL-3.0</strong> 开源的原生 Windows 桌面客户端（对接 Solar Network 平台）。本隐私政策同时适用于 SolarWin 桌面客户端与本官方网站。</p>
        <h2>1. 无开发者遥测、追踪与广告</h2>
        <p>SolarWin 客户端与本官方网站均<strong>不内置</strong>任何广告 SDK、Cookie、第三方统计分析器或开发者自建遥测服务器。维护者不会收集、出售或接收你的账号凭证、聊天记录、媒体文件或位置信息。</p>
        <h2>2. 本地存储与加密保护</h2>
        <ul>
          <li><strong>账号令牌</strong>：按账号隔离存储于 Windows <strong>PasswordVault</strong>。</li>
          <li><strong>本地聊天数据库</strong>：每账号独立 SQLite / SQLCipher 文件（<code>%LOCALAPPDATA%\\SolarWin\\</code>）；数据库密钥与 OpenMLS Ed25519 私钥经 <strong>Windows DPAPI</strong>（CurrentUser）加密。</li>
          <li><strong>第三方密钥</strong>：可选的 AI 接口密钥与瑞幸 MCP 密钥经 <strong>Windows DPAPI</strong> 加密保存，绝不以明文写入日志。</li>
          <li><strong>缓存与日志</strong>：图片/视频缩略图缓存、离线快照、壁纸缓存及本地异常日志（<code>unhandled-exceptions.log</code>）仅存于本机，不会自动上传。</li>
        </ul>
        <h2>3. 网络请求与第三方服务</h2>
        <ul>
          <li><strong>Solar Network（<code>api.solian.app</code> 或自定义地址）</strong>：登录、动态、聊天、MLS 密文/密钥包、网盘、钱包、通知及 LiveKit 实时通话，遵循 Solar Network 服务本身的隐私政策。</li>
          <li><strong>天气与地理定位</strong>：仅在你打开天气页或触发定位查找门店时调用。</li>
          <li><strong>AI 对话与帖子翻译（可选）</strong>：从本机直连你填写的 OpenAI 兼容端点；本地聊天只读工具<strong>默认关闭</strong>，需手动开启隐私开关。</li>
          <li><strong>瑞幸咖啡 MCP 点餐（可选）</strong>：使用你自填密钥直连配置的 MCP 端点。</li>
          <li><strong>GitHub 版本检查（<code>api.github.com</code>）</strong>：仅读取公开最新 Release 元数据（不发送个人信息），可在设置中关闭。本官网亦仅在浏览时调用该公开接口以展示最新下载链接。</li>
          <li><strong>本机 MCP 桥接（可选，默认关闭）</strong>：仅监听 <code>127.0.0.1</code> 回环地址，强制校验随机 Bearer Token 并拒绝浏览器来源。</li>
        </ul>
        <h2>4. 设备权限用途</h2>
        <ul>
          <li><strong>麦克风 / 摄像头</strong>：仅在你录制语音消息、发起或接听 LiveKit 通话时使用。</li>
          <li><strong>位置信息</strong>：仅在你触发自动定位时使用；可在系统设置中拒绝并改为手动输入城市。</li>
        </ul>
        <h2>5. 数据控制与删除</h2>
        <p>你可随时在应用<strong>设置</strong>中移除账号、清理缓存、清空本地聊天库或删除第三方密钥；卸载应用并删除 <code>%LOCALAPPDATA%\\SolarWin\\</code> 即可彻底清除全部本地数据。</p>
        <h2>6. 联系方式</h2>
        <p>如有隐私或安全问题，请通过 <a href="https://github.com/huangming774/SolarWin/issues" target="_blank" rel="noopener">GitHub Issues</a> 联系维护者。</p>
      `,
    },
    en: {
      pageTitle: "SolarWin — Native Windows Client for Solar Network",
      privacyTitle: "Privacy Policy — SolarWin",
      navFeatures: "Features",
      navPlatforms: "Platforms",
      navDownload: "Download",
      navSecurity: "Signing & Privacy",
      navWiki: "Wiki",
      navPrivacy: "Privacy",
      navHome: "Back to Home",
      heroBadge: "Open-source native client · AGPL-3.0",
      heroTitlePre: "A native Windows",
      heroTitleAccent: " Solar Network ",
      heroTitlePost: "experience",
      heroSubtitle:
        "Built with WinUI 3, .NET 11, Windows App SDK 2.7, DirectComposition, Win2D, and Rust OpenMLS. Enjoy 240Hz GPU compositing, end-to-end encrypted chat, LiveKit calls, and instant local full-text search in one window.",
      heroDownload: "Download Latest",
      heroGithub: "View on GitHub",
      metaOs: "Windows 10 1809+ / Windows 11",
      metaSelfContained: "Self-contained (no runtime install)",
      metaTests: "733 automated tests",
      mockSubtitle: "WinUI 3 · .NET 11 · Liquid Glass",
      mockStat1: "GPU Compositing",
      mockStat2: "MLS E2EE Engine",
      mockStat3: "Telemetry / Ads",
      featuresKicker: "FEATURES",
      featuresTitle: "Social feeds, encrypted chat, and tools in one native window",
      featuresDesc: "Crafted for responsive desktop use — zero web-wrapper overhead.",
      f1Title: "240Hz GPU Rendering & SIMD",
      f1Desc:
        "Images, thumbnails, and wallpapers render through Win2D + DirectComposition. Word-cloud layout, tokenization, and audio DSP use .NET 11 SIMD.",
      f2Title: "RFC 9420 MLS E2E Encryption",
      f2Desc:
        "Native Rust OpenMLS engine on x64. Private keys and SQLCipher database keys are protected via Windows DPAPI, with strict fail-closed semantics.",
      f3Title: "LiveKit Calls & Screen Sharing",
      f3Desc:
        "Multi-participant audio/video calls, focus grid, GPU screen capture, incoming call ring popup, and hot device switching via NAudio 3.4 + LiveKit 1.0.",
      f4Title: "Offline SQLite & Chat Analytics",
      f4Desc:
        "Hot/cold split tables with integer Unix-ms indexes power single-pass heatmaps, word clouds, trends, and FTS5 Chinese full-text search with jump-to-reply.",
      f5Title: "Feeds, Explore & Image Gallery",
      f5Desc:
        "Timeline/public feeds, rich post composer, keyboard-friendly multi-image gallery, inline stickers, AI translation, Realms, and Publishers.",
      f6Title: "Wallet, Drive, AI & Luckin MCP",
      f6Desc:
        "Full wallet parity (cheques, exchange, orders, QR codes), DysonFS cloud files, isolated AI/Thinking chats, and Luckin Coffee MCP ordering with instant cached menus.",
      m1Label: "Passing tests (incl. OpenMLS FFI)",
      m2Label: "Instant composer unlock on room switch",
      m3Label: "Higher hot-table row density",
      m4Label: "Smaller Release build without PDBs",
      platformsKicker: "PLATFORMS",
      platformsTitle: "Architecture & feature matrix",
      platformsDesc: "Every package is self-contained — download and run with no separate .NET 11 or Windows App Runtime setup.",
      thArch: "Architecture",
      thCore: "Social / Chat / Wallet / Drive / Order",
      thCalls: "LiveKit Calls",
      thMls: "Rust MLS E2EE",
      thR2R: "ReadyToRun",
      badgeSupported: "Supported",
      badgeNoNative: "No native lib",
      badgeFailClosed: "Unavailable (fail-closed)",
      badgeOn: "Enabled",
      badgeOff: "Disabled",
      dlKicker: "DOWNLOAD",
      dlTitle: "Download SolarWin",
      dlDesc: "Automatically pulls the latest release assets and sizes from GitHub Releases, with SHA-256 verification.",
      dlLoading: "Fetching latest release from GitHub…",
      dlLatestPrefix: "Latest release",
      dlFallbackPrefix: "Showing default release",
      dlAllReleases: "All releases & changelog →",
      dlRecommended: "Recommended",
      dlX64Desc: "Best for standard 64-bit Intel / AMD PCs. Includes every feature, including Rust MLS E2EE and LiveKit calls.",
      dlArm64Desc: "For Windows on ARM devices such as Snapdragon X / Surface Pro. Includes LiveKit calls (no native MLS library).",
      dlX86Desc: "For legacy 32-bit Windows systems. Basic browsing and messaging (no native MLS or LiveKit libraries).",
      dlMsix: "Download MSIX Package",
      dlPortable: "Download Portable ZIP",
      dlCer: "Download Self-Signed Cert (.cer)",
      dlChecksums: "Checksums: SHA256SUMS.txt",
      dlReq:
        "Requirements: Windows 10 1809+ (10.0.17763.0) or Windows 11. With .NET 11, x64/x86 builds require SSE4.2 (x86-64-v2). For unsigned/self-signed sideload MSIX builds, trust the paired .cer file first or extract the portable ZIP.",
      secKicker: "TRUST & PRIVACY",
      secTitle: "Code Signing Policy & Transparency",
      secDesc: "All release artifacts are built transparently from public source via GitHub Actions.",
      signingTitle: "Code Signing Policy",
      signingP1:
        "Free code signing provided by SignPath.io, certificate by SignPath Foundation. (Program application in progress; once enrolled, official GitHub Actions release artifacts will be signed through SignPath Foundation.)",
      signingP2:
        "Code review, release verification, and signing approval are handled by repository maintainer huangming774, strictly for builds produced by this public repository's workflows. Microsoft Store MSIX packages are automatically re-signed by Microsoft at no cost.",
      privacyCardTitle: "Privacy & Open Source License",
      privacyP1:
        "SolarWin has zero ads, zero trackers, and no developer telemetry. Tokens live in Windows PasswordVault; MLS keys, SQLCipher DB keys, and optional third-party API keys are encrypted with Windows DPAPI (CurrentUser).",
      privacyLink: "Read full Privacy Policy →",
      wikiLink: "Read Project Wiki →",
      footerDisclaimer:
        "Disclaimer: SolarWin is an unofficial, open-source third-party Windows client for Solar Network (api.solian.app). This website uses no cookies or analytics trackers.",
      privacyHeading: "Privacy Policy",
      privacyMeta: "Effective Date: 2027-01-02 · Application: SolarWin (AGPL-3.0)",
      privacyBody: `
        <p>SolarWin is an open-source (<strong>AGPL-3.0</strong>) native Windows desktop client for the Solar Network platform. This policy covers both the SolarWin desktop application and this official website.</p>
        <h2>1. No Developer Telemetry, Tracking, or Advertising</h2>
        <p>Neither the SolarWin app nor this website includes advertising SDKs, cookies, third-party analytics trackers, or developer-operated telemetry servers. The maintainer does <strong>not</strong> collect, sell, or receive your credentials, messages, media, or location data.</p>
        <h2>2. Local Storage & Encryption</h2>
        <ul>
          <li><strong>Account tokens</strong>: Isolated per account in Windows <strong>PasswordVault</strong>.</li>
          <li><strong>Local chat databases</strong>: Per-account SQLite / SQLCipher files under <code>%LOCALAPPDATA%\\SolarWin\\</code>. Database keys and OpenMLS Ed25519 identity keys are protected with <strong>Windows DPAPI</strong> (<code>CurrentUser</code>).</li>
          <li><strong>Third-party credentials</strong>: Optional AI API keys and Luckin Coffee MCP bearer tokens are protected with <strong>Windows DPAPI</strong> and never logged in plaintext.</li>
          <li><strong>Caches & logs</strong>: Media thumbnails, offline snapshots, wallpapers, and local exception logs (<code>unhandled-exceptions.log</code>) stay on your device and are never uploaded automatically.</li>
        </ul>
        <h2>3. Network Communications & Third-Party Services</h2>
        <ul>
          <li><strong>Solar Network (<code>api.solian.app</code> or user-configured host)</strong>: Auth, feeds, chat, MLS envelopes, files, wallet, notifications, and LiveKit calls. Governed by Solar Network's own privacy policy.</li>
          <li><strong>Weather & Geolocation</strong>: Accessed only when you open Weather or request automatic store/city lookup.</li>
          <li><strong>AI Chat & Post Translation (optional)</strong>: Connects directly from your device to your configured OpenAI-compatible endpoint. Read-only local chat tools are <strong>disabled by default</strong> behind an explicit privacy toggle.</li>
          <li><strong>Luckin Coffee MCP Ordering (optional)</strong>: Connects directly to your configured MCP endpoint using your own bearer token.</li>
          <li><strong>GitHub Releases Check (<code>api.github.com</code>)</strong>: Optionally fetches public latest-release metadata (no personal data sent). Can be disabled in Settings. This website also queries the same public endpoint to show latest download links.</li>
          <li><strong>Local Loopback MCP Bridge (optional, disabled by default)</strong>: Listens strictly on <code>127.0.0.1</code>, enforces a per-install bearer token, and rejects browser origins.</li>
        </ul>
        <h2>4. Device Permissions</h2>
        <ul>
          <li><strong>Microphone & Webcam</strong>: Used only during voice message recording or LiveKit calls initiated or answered by you.</li>
          <li><strong>Location</strong>: Used only when requesting automatic lookup for weather or nearby stores. You may deny it in Windows Settings and enter a city manually.</li>
        </ul>
        <h2>5. Data Control & Deletion</h2>
        <p>You can remove accounts, clear caches, delete local chat databases, or wipe third-party credentials anytime from <strong>Settings</strong>. Uninstalling SolarWin and deleting <code>%LOCALAPPDATA%\\SolarWin\\</code> removes all local data permanently.</p>
        <h2>6. Contact</h2>
        <p>For privacy inquiries or security reports, please open an issue at <a href="https://github.com/huangming774/SolarWin/issues" target="_blank" rel="noopener">GitHub Issues</a>.</p>
      `,
    },
  };

  function detectInitialLang() {
    const param = new URLSearchParams(window.location.search).get("lang");
    if (param === "zh" || param === "en") return param;
    try {
      const saved = localStorage.getItem(STORAGE_LANG);
      if (saved === "zh" || saved === "en") return saved;
    } catch {}
    return (navigator.language || "").toLowerCase().startsWith("zh") ? "zh" : "en";
  }

  function applyTheme(theme) {
    if (theme === "light" || theme === "dark") {
      document.documentElement.setAttribute("data-theme", theme);
    } else {
      document.documentElement.removeAttribute("data-theme");
    }
  }

  function currentResolvedTheme() {
    const attr = document.documentElement.getAttribute("data-theme");
    if (attr === "light" || attr === "dark") return attr;
    return window.matchMedia && window.matchMedia("(prefers-color-scheme: dark)").matches
      ? "dark"
      : "light";
  }

  function initTheme() {
    let saved = null;
    try {
      saved = localStorage.getItem(STORAGE_THEME);
    } catch {}
    // Default to dark Liquid Glass canvas for crisp white-on-glass contrast
    applyTheme(saved === "light" || saved === "dark" ? saved : "dark");

    const btn = document.getElementById("theme-toggle");
    if (btn) {
      btn.addEventListener("click", () => {
        const next = currentResolvedTheme() === "dark" ? "light" : "dark";
        applyTheme(next);
        try { localStorage.setItem(STORAGE_THEME, next); } catch {}
      });
    }
  }

  let currentLang = detectInitialLang();
  let lastRelease = null;

  function applyLang(lang) {
    currentLang = lang;
    document.documentElement.lang = lang === "zh" ? "zh-CN" : "en";
    const dict = I18N[lang];
    const isPrivacy = document.body.dataset.page === "privacy";
    document.title = isPrivacy ? dict.privacyTitle : dict.pageTitle;

    document.querySelectorAll("[data-i18n]").forEach((el) => {
      const key = el.getAttribute("data-i18n");
      if (dict[key] !== undefined) el.textContent = dict[key];
    });

    const langBtn = document.getElementById("lang-toggle");
    if (langBtn) langBtn.textContent = lang === "zh" ? "EN" : "中文";

    const privacyContainer = document.getElementById("privacy-content");
    if (privacyContainer) privacyContainer.innerHTML = dict.privacyBody;

    updateReleaseStatusText();
    try { localStorage.setItem(STORAGE_LANG, lang); } catch {}
  }

  function formatBytes(bytes) {
    if (!bytes || bytes <= 0) return "";
    if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
    if (bytes >= 1024) return `${Math.round(bytes / 1024)} KB`;
    return `${bytes} B`;
  }

  function updateReleaseStatusText() {
    const statusEl = document.getElementById("release-status-text");
    if (!statusEl) return;
    const dict = I18N[currentLang];
    if (!lastRelease) {
      statusEl.textContent = dict.dlLoading;
      return;
    }
    const prefix = lastRelease.isFallback ? dict.dlFallbackPrefix : dict.dlLatestPrefix;
    const datePart = lastRelease.publishedAt ? ` · ${lastRelease.publishedAt.slice(0, 10)}` : "";
    statusEl.textContent = `${prefix}: ${lastRelease.tag}${datePart}`;
  }

  function setAssetLink(id, asset, fallbackUrl) {
    const el = document.getElementById(id);
    if (!el) return;
    el.href = asset ? asset.browser_download_url : fallbackUrl;
    const sizeEl = el.querySelector(".dl-size");
    if (sizeEl) sizeEl.textContent = asset ? formatBytes(asset.size) : "";
  }

  function pickAsset(assets, arch, ext, isPortable) {
    const lowerArch = arch.toLowerCase();
    return assets.find((a) => {
      const n = a.name.toLowerCase();
      if (!n.includes(`win-${lowerArch}`)) return false;
      if (isPortable) return n.endsWith("-portable.zip");
      return n.endsWith(ext);
    });
  }

  function renderRelease(tag, publishedAt, assets, isFallback) {
    lastRelease = { tag, publishedAt, isFallback };
    const versionLabel = tag.replace(/^v/i, "");
    const releasePage = `${RELEASES_URL}/tag/${encodeURIComponent(tag)}`;

    const pill = document.getElementById("hero-version");
    if (pill) pill.textContent = tag;
    const mockVer = document.getElementById("mock-version");
    if (mockVer) mockVer.textContent = tag;

    const checksums = assets.find((a) => a.name.toLowerCase() === "sha256sums.txt");
    const checksumLink = document.getElementById("checksum-link");
    if (checksumLink) checksumLink.href = checksums ? checksums.browser_download_url : releasePage;

    const arches = ["x64", "arm64", "x86"];
    for (const arch of arches) {
      const msix = pickAsset(assets, arch, ".msix", false);
      const zip = pickAsset(assets, arch, ".zip", true);
      const cer = pickAsset(assets, arch, ".cer", false);
      setAssetLink(`dl-${arch}-msix`, msix, releasePage);
      setAssetLink(`dl-${arch}-zip`, zip, releasePage);
      setAssetLink(`dl-${arch}-cer`, cer, releasePage);
    }

    const heroBtn = document.getElementById("hero-download-btn");
    if (heroBtn) {
      const preferred = window.__solarPreferredArch || "x64";
      const primaryAsset = pickAsset(assets, preferred, ".msix", false) || pickAsset(assets, "x64", ".msix", false);
      if (primaryAsset) {
        heroBtn.href = primaryAsset.browser_download_url;
        heroBtn.dataset.version = versionLabel;
      } else {
        heroBtn.href = "#download";
      }
    }

    updateReleaseStatusText();
  }

  async function detectPreferredArch() {
    window.__solarPreferredArch = "x64";
    try {
      if (navigator.userAgentData && navigator.userAgentData.getHighEntropyValues) {
        const info = await navigator.userAgentData.getHighEntropyValues(["architecture", "bitness"]);
        if (info.architecture === "arm") window.__solarPreferredArch = "arm64";
        else if (info.bitness === "32") window.__solarPreferredArch = "x86";
      } else if (/arm64|aarch64/i.test(navigator.userAgent)) {
        window.__solarPreferredArch = "arm64";
      }
    } catch {}

    const pref = window.__solarPreferredArch;
    document.querySelectorAll(".dl-card[data-arch]").forEach((card) => {
      card.classList.toggle("recommended", card.dataset.arch === pref);
      const badge = card.querySelector(".rec-badge");
      if (badge) badge.style.display = card.dataset.arch === pref ? "inline-flex" : "none";
    });
  }

  async function loadLatestRelease() {
    if (!document.getElementById("download")) return;
    await detectPreferredArch();

    // Seed with known fallback links immediately so buttons always work
    const fallbackVer = FALLBACK_TAG.replace(/^v/i, "");
    const fallbackAssets = ["x64", "arm64", "x86"].flatMap((a) => [
      {
        name: `SolarWin-${fallbackVer}-win-${a}.msix`,
        browser_download_url: `${RELEASES_URL}/download/${FALLBACK_TAG}/SolarWin-${fallbackVer}-win-${a}.msix`,
        size: 0,
      },
      {
        name: `SolarWin-${fallbackVer}-win-${a}-portable.zip`,
        browser_download_url: `${RELEASES_URL}/download/${FALLBACK_TAG}/SolarWin-${fallbackVer}-win-${a}-portable.zip`,
        size: 0,
      },
      {
        name: `SolarWin-${fallbackVer}-win-${a}.cer`,
        browser_download_url: `${RELEASES_URL}/download/${FALLBACK_TAG}/SolarWin-${fallbackVer}-win-${a}.cer`,
        size: 0,
      },
    ]);
    fallbackAssets.push({
      name: "SHA256SUMS.txt",
      browser_download_url: `${RELEASES_URL}/download/${FALLBACK_TAG}/SHA256SUMS.txt`,
      size: 0,
    });
    renderRelease(FALLBACK_TAG, "", fallbackAssets, true);

    try {
      const res = await fetch(`https://api.github.com/repos/${REPO}/releases/latest`, {
        headers: { Accept: "application/vnd.github+json" },
      });
      if (!res.ok) return;
      const data = await res.json();
      if (data && data.tag_name && Array.isArray(data.assets)) {
        renderRelease(data.tag_name, data.published_at || "", data.assets, false);
      }
    } catch {
      // Offline or API rate limit — fallback links already populated
    }
  }

  function initReveal() {
    const els = document.querySelectorAll(".reveal");
    if (!els.length) return;
    if (!("IntersectionObserver" in window)) {
      els.forEach((el) => el.classList.add("is-visible"));
      return;
    }
    const io = new IntersectionObserver(
      (entries) => {
        for (const entry of entries) {
          if (entry.isIntersecting) {
            entry.target.classList.add("is-visible");
            io.unobserve(entry.target);
          }
        }
      },
      { threshold: 0.12 }
    );
    els.forEach((el) => io.observe(el));
  }

  function initSpotlight() {
    if (window.matchMedia && window.matchMedia("(prefers-reduced-motion: reduce)").matches) return;
    document.querySelectorAll(".spotlight").forEach((card) => {
      card.addEventListener("pointermove", (e) => {
        const rect = card.getBoundingClientRect();
        card.style.setProperty("--mx", `${((e.clientX - rect.left) / rect.width) * 100}%`);
        card.style.setProperty("--my", `${((e.clientY - rect.top) / rect.height) * 100}%`);
      }, { passive: true });
    });
  }

  initTheme();
  applyLang(currentLang);
  const langBtn = document.getElementById("lang-toggle");
  if (langBtn) {
    langBtn.addEventListener("click", () => applyLang(currentLang === "zh" ? "en" : "zh"));
  }
  initReveal();
  initSpotlight();
  loadLatestRelease();
})();
