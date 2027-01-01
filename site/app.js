/* ============================================================================
   SolarWin Editorial Official Website — Cream-Default Theme, Bilingual i18n,
   and Live GitHub Releases Architecture-Aware Download Binder
   ============================================================================ */

(() => {
  const REPO = "huangming774/SolarWin";
  const FALLBACK_TAG = "v2.0.10";
  const RELEASES_URL = `https://github.com/${REPO}/releases`;
  const STORAGE_THEME = "solarwin-editorial-theme";
  const STORAGE_LANG = "solarwin-site-lang";

  let latestTag = FALLBACK_TAG;

  const I18N = {
    zh: {
      pageTitle: "SolarWin — 纯粹、克制的加密即时通讯",
      privacyPageTitle: "隐私安全 — SolarWin",
      navFeatures: "核心功能",
      navNetwork: "连接覆盖",
      navReviews: "用户评价",
      navPrivacy: "隐私安全",
      navHome: "返回首页",
      navDownload: "立即下载",

      heroBadgePrefix: "RFC 9420 端到端加密",
      heroTitle: "纯粹、克制的\n新一代即时通讯",
      heroSlogan: "每一句，说到就到",
      heroDesc: "基于 OpenMLS 原生密码学构建，密钥仅驻留你的本地设备。桌面与移动端实时无感同步，为重要沟通提供安静、迅速且值得托付的空间。",
      btnPrimary: "下载桌面客户端",
      btnSecondary: "便携版 ZIP",
      trust1: "端到端默认加密",
      trust2: "AGPL-3.0 开源可审计",
      trust3: "零广告与零追踪",

      mockLock: "OpenMLS · 密钥已核验",
      room1Name: "设计系统评审",
      room1Sub: "28ms 压测已通过",
      room2Name: "核心架构组",
      room2Sub: "RFC 9420 密钥轮换",
      room3Name: "林岚",
      room3Sub: "语音通话 · 14:20",
      mockOnline: "6 位成员在线 · E2EE",
      deskMsg1: "新版密文同步压测已通过，桌面与手机端往返延迟稳定在 28ms 以内。",
      deskFileMeta: "2.4 MB · SHA-256 已校验",
      deskMsg2: "收到，密钥指纹核对无误，今晚正式发布。",
      deskInput: "发送端到端加密消息…",
      phoneSync: "0.02s 已同步",
      phoneMsg: "收到，密钥指纹核对无误。",
      phoneFp: "指纹 8F3A · 已验证",

      logoWallLabel: "构建于经严格审计的开放密码学标准与原生桌面工程体系之上",

      featEyebrow: "CORE CAPABILITIES",
      featHeading: "把复杂留给底层，把安静还给对话",
      featDesc: "不堆砌冗余社交噪音，专注于安全、同步与响应速度三项核心体验。",
      f1Title: "端到端默认加密",
      f1Desc: "内置 Rust OpenMLS 引擎与本机 DPAPI 硬件隔离密钥库，群聊与私聊均具备前向安全性，服务端全程仅中继密文。",
      f1Tag: "零明文上云",
      f2Title: "多端无感同步",
      f2Desc: "桌面与移动端消息流、已读游标及云盘附件实时一致；本地 SQLCipher 全文索引支持数十万条历史消息断网秒搜。",
      f2Tag: "离线秒级检索",
      f3Title: "毫秒级极速送达",
      f3Desc: "持久全双工信令通道配合 240Hz 原生 DirectComposition 硬件合成管线与 SIMD 文本解析，高频群聊依然丝滑跟手。",
      f3Tag: "< 35ms 触达",

      netEyebrow: "CONNECTION COVERAGE",
      netHeading: "跨时区低延迟直连，如在咫尺",
      netDesc: "智能多路复用长连接与分布式 LiveKit 音视频边缘节点协同调度，无论文字信令还是高清连麦，始终保持稳定低抖动。",
      m1Label: "骨干节点信令往返延迟",
      m2Label: "原生 GPU 合成渲染帧率",
      m3Label: "前向安全与后向自愈密钥",
      m4Label: "全天候长连在线可用率",
      mapTitle: "全球加密信令中继拓扑",
      mapLegendLeft: "边缘节点零明文落盘 · 自动择优路由",
      mapLegendRight: "断网重连增量补偿",

      revEyebrow: "TRUSTED BY BUILDERS",
      revHeading: "来自深度使用者的真实反馈",
      revDesc: "每天承载开发团队、安全研究者与创作者的高频私密协作。",
      r1Quote: "“难得见到在 Windows 上不用 Electron 套壳、真正用原生渲染和 Rust OpenMLS 做端到端加密的通讯软件，内存占用低且滚动极其跟手。”",
      r1Name: "周予安",
      r1Role: "系统安全工程师",
      r2Quote: "“界面克制干净，没有弹窗广告和杂乱红点。跨时区同步几十兆的设计稿和语音连麦都很稳，本地离线搜索几万条历史记录几乎瞬间出结果。”",
      r2Name: "陈栖迟",
      r2Role: "跨国产品设计负责人",
      r3Quote: "“多账号数据库与密钥完全物理隔离，代码全部在 GitHub 开源且构建流水线透明可查，是少数真正让我放心托付核心团队沟通的客户端。”",
      r3Name: "陆明远",
      r3Role: "独立开源开发者",

      ctaEyebrow: "GET SOLARWIN",
      ctaHeading: "即刻开启安静、可信的每一次对话",
      ctaSub: "免费开源，支持 Windows 11 x64 与 ARM64 原生架构，安装包均附 SHA-256 完整性校验。",
      linkSha: "SHA-256 校验值",
      qrCaption: "扫码访问发行版下载页",

      footerTagline: "克制、可靠、端到端加密的原生即时通讯客户端。",
      colProduct: "产品",
      colDownload: "下载",
      colDev: "开源生态",
      colSecurity: "安全与信任",
      linkChangelog: "更新日志",
      footerMeta: "SolarWin · AGPL-3.0 开源软件",

      privacyHeading: "隐私政策",
      privacyMeta: "生效日期：2027-01-02 · SolarWin（AGPL-3.0）",
      privacyBody: `
        <p>SolarWin 是一款基于 <strong>AGPL-3.0</strong> 开源的原生桌面即时通讯客户端（对接 Solar Network 平台）。本隐私政策同时适用于 SolarWin 客户端与本官方网站。</p>
        <h2>1. 无开发者遥测、追踪与广告</h2>
        <p>客户端与本网站均<strong>不内置</strong>广告 SDK、追踪 Cookie、第三方统计脚本或开发者遥测服务器。维护者不会收集、出售或接收你的账号凭证、聊天记录、媒体文件或位置信息。</p>
        <h2>2. 本地加密存储与账号隔离</h2>
        <ul>
          <li><strong>身份令牌</strong>：按账号独立存储于系统级 <strong>Windows PasswordVault</strong> 凭据保险库。</li>
          <li><strong>本地聊天数据库</strong>：每账号独立 SQLite / SQLCipher 加密数据库（<code>%LOCALAPPDATA%\\SolarWin\\</code>）；数据库密钥与 OpenMLS 私钥均由 <strong>Windows DPAPI</strong>（CurrentUser）硬件绑定保护。</li>
          <li><strong>可选服务密钥与缓存</strong>：用户自配 AI 或外部 MCP 密钥经 <strong>Windows DPAPI</strong> 加密保存；媒体缓存与崩溃诊断日志仅驻留本地。</li>
        </ul>
        <h2>3. 网络通信与设备权限</h2>
        <ul>
          <li><strong>Solar Network（<code>api.solian.app</code>）</strong>：仅用于账号鉴权、MLS 端到端加密信封交换、云盘同步及 LiveKit 实时音视频通话。</li>
          <li><strong>设备权限</strong>：麦克风、摄像头与地理位置仅在你主动发起语音录制、音视频通话或天气定位时按需调用。</li>
        </ul>
        <h2>4. 代码签名与数据清除</h2>
        <p>Free code signing provided by <a href="https://signpath.io/" target="_blank" rel="noopener">SignPath.io</a>, certificate by <a href="https://signpath.org/" target="_blank" rel="noopener">SignPath Foundation</a>。你可随时在应用设置中移除账号、清空本地加密数据库，或直接删除 <code>%LOCALAPPDATA%\\SolarWin\\</code>。</p>
      `,
    },
    en: {
      pageTitle: "SolarWin — Restrained, High-Trust Encrypted Messaging",
      privacyPageTitle: "Privacy & Security — SolarWin",
      navFeatures: "Capabilities",
      navNetwork: "Coverage",
      navReviews: "Reviews",
      navPrivacy: "Privacy",
      navHome: "Back to Home",
      navDownload: "Download",

      heroBadgePrefix: "RFC 9420 End-to-End Encrypted",
      heroTitle: "Pure, restrained\ninstant messaging",
      heroSlogan: "Every word, delivered the moment it’s spoken",
      heroDesc: "Built on native Rust OpenMLS cryptography with keys confined strictly to your devices. Seamless desktop and mobile sync in a calm, trustworthy workspace.",
      btnPrimary: "Download for Windows",
      btnSecondary: "Portable ZIP",
      trust1: "Default E2E Encryption",
      trust2: "AGPL-3.0 Auditable OSS",
      trust3: "Zero Ads · Zero Telemetry",

      mockLock: "OpenMLS · Key Verified",
      room1Name: "Design System Review",
      room1Sub: "28ms stress test passed",
      room2Name: "Core Architecture",
      room2Sub: "RFC 9420 epoch rotated",
      room3Name: "Lin Lan",
      room3Sub: "Voice call · 14:20",
      mockOnline: "6 members online · E2EE",
      deskMsg1: "Ciphertext sync benchmark passed — desktop-to-mobile round-trip stays under 28ms.",
      deskFileMeta: "2.4 MB · SHA-256 verified",
      deskMsg2: "Confirmed. Key fingerprints match — shipping tonight.",
      deskInput: "Write an encrypted message…",
      phoneSync: "0.02s synced",
      phoneMsg: "Confirmed. Key fingerprints match.",
      phoneFp: "Key 8F3A · Verified",

      logoWallLabel: "Engineered upon audited cryptographic standards and native desktop foundations",

      featEyebrow: "CORE CAPABILITIES",
      featHeading: "Complexity underneath. Calm on the surface.",
      featDesc: "Free from social clutter — focused relentlessly on cryptographic trust, seamless sync, and tactile speed.",
      f1Title: "End-to-End Encrypted",
      f1Desc: "Powered by a native Rust OpenMLS core and hardware-bound DPAPI keystores. Forward-secure group and direct chats where servers relay ciphertext only.",
      f1Tag: "Zero Plaintext Cloud",
      f2Title: "Seamless Multi-Device Sync",
      f2Desc: "Messages, read cursors, and drive attachments stay aligned across desktop and mobile, backed by local SQLCipher full-text search that works offline.",
      f2Tag: "Instant Offline Search",
      f3Title: "Millisecond Delivery",
      f3Desc: "Full-duplex persistent sockets paired with a 240Hz DirectComposition GPU pipeline and SIMD text scanning keep high-volume rooms effortless.",
      f3Tag: "< 35ms Latency",

      netEyebrow: "CONNECTION COVERAGE",
      netHeading: "Low-latency reach across time zones",
      netDesc: "Multiplexed persistent sockets coordinate with distributed LiveKit edge relays to keep text signaling and HD voice crisp and jitter-free.",
      m1Label: "Backbone signaling RTT",
      m2Label: "Native GPU compositing rate",
      m3Label: "Forward & post-compromise keys",
      m4Label: "Persistent socket availability",
      mapTitle: "Global Encrypted Relay Topology",
      mapLegendLeft: "Zero plaintext at edge relays · Smart routing",
      mapLegendRight: "Gapless reconnect replay",

      revEyebrow: "TRUSTED BY BUILDERS",
      revHeading: "Trusted for conversations that matter",
      revDesc: "Relied upon daily by security engineers, distributed product teams, and independent creators.",
      r1Quote: "“A rare Windows messenger built without Electron bloat — real native GPU compositing paired with Rust OpenMLS encryption. Featherweight memory footprint and remarkably responsive.”",
      r1Name: "Yu’an Zhou",
      r1Role: "Systems Security Engineer",
      r2Quote: "“Quiet, disciplined interface with zero promotional noise. Syncing large design specs across time zones and searching tens of thousands of offline messages feels instantaneous.”",
      r2Name: "Qichi Chen",
      r2Role: "Head of Product Design",
      r3Quote: "“Per-account SQLCipher isolation, hardware-protected keys, and a transparent open-source build pipeline on GitHub make this an easy choice for core team comms.”",
      r3Name: "Mingyuan Lu",
      r3Role: "Independent Open-Source Developer",

      ctaEyebrow: "GET SOLARWIN",
      ctaHeading: "Start calm, trustworthy conversations today",
      ctaSub: "Free and open source for Windows 11 x64 & ARM64, with published SHA-256 checksums on every release.",
      linkSha: "SHA-256 Checksums",
      qrCaption: "Scan for latest release",

      footerTagline: "Restrained, dependable, end-to-end encrypted native instant messaging.",
      colProduct: "Product",
      colDownload: "Download",
      colDev: "Open Source",
      colSecurity: "Trust & Safety",
      linkChangelog: "Changelog",
      footerMeta: "SolarWin · AGPL-3.0 Open Source",

      privacyHeading: "Privacy Policy",
      privacyMeta: "Effective Date: 2027-01-02 · SolarWin (AGPL-3.0)",
      privacyBody: `
        <p>SolarWin is an open-source (<strong>AGPL-3.0</strong>) native desktop messaging client for Solar Network. This policy covers both the desktop application and this website.</p>
        <h2>1. Zero Telemetry, Tracking, or Ads</h2>
        <p>Neither the app nor this website includes ad SDKs, tracking cookies, third-party analytics, or developer telemetry servers. The maintainer never collects or receives your credentials, messages, files, or location.</p>
        <h2>2. Local Encrypted Storage & Account Isolation</h2>
        <ul>
          <li><strong>Session tokens</strong>: Isolated per account in Windows <strong>PasswordVault</strong>.</li>
          <li><strong>Local databases</strong>: Per-account SQLCipher encrypted databases under <code>%LOCALAPPDATA%\\SolarWin\\</code>; database keys and OpenMLS private keys are bound via <strong>Windows DPAPI</strong> (<code>CurrentUser</code>).</li>
          <li><strong>Optional keys & caches</strong>: User-configured AI or MCP keys are encrypted via <strong>Windows DPAPI</strong>; caches and crash logs never leave your machine.</li>
        </ul>
        <h2>3. Network & Permissions</h2>
        <ul>
          <li><strong>Solar Network (<code>api.solian.app</code>)</strong>: Used solely for authentication, MLS ciphertext exchange, cloud drive sync, and LiveKit calls.</li>
          <li><strong>Device permissions</strong>: Microphone, camera, and location are accessed only when you actively record voice notes, join calls, or request weather lookup.</li>
        </ul>
        <h2>4. Code Signing & Data Deletion</h2>
        <p>Free code signing provided by <a href="https://signpath.io/" target="_blank" rel="noopener">SignPath.io</a>, certificate by <a href="https://signpath.org/" target="_blank" rel="noopener">SignPath Foundation</a>. Remove accounts or wipe local databases anytime in Settings, or delete <code>%LOCALAPPDATA%\\SolarWin\\</code>.</p>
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
    const isDark = theme === "dark";
    document.documentElement.setAttribute("data-theme", isDark ? "dark" : "light");
    const meta = document.querySelector('meta[name="theme-color"]');
    if (meta) meta.setAttribute("content", isDark ? "#141311" : "#FAF8F5");
  }

  function initTheme() {
    let saved = null;
    try { saved = localStorage.getItem(STORAGE_THEME); } catch {}
    // Default strictly to Cream White (#FAF8F5) light palette unless user explicitly toggled dark
    applyTheme(saved === "dark" ? "dark" : "light");

    const btn = document.getElementById("theme-toggle");
    if (btn) {
      btn.addEventListener("click", () => {
        const next = document.documentElement.getAttribute("data-theme") === "dark" ? "light" : "dark";
        applyTheme(next);
        try { localStorage.setItem(STORAGE_THEME, next); } catch {}
      });
    }
  }

  let currentLang = detectInitialLang();

  function updateReleaseBadge() {
    const badge = document.getElementById("hero-release-badge");
    if (badge) {
      badge.textContent = `${I18N[currentLang].heroBadgePrefix} · ${latestTag}`;
    }
  }

  function applyLang(lang) {
    currentLang = lang;
    document.documentElement.lang = lang === "zh" ? "zh-CN" : "en";
    const dict = I18N[lang];
    document.title = document.body.dataset.page === "privacy" ? dict.privacyPageTitle : dict.pageTitle;

    document.querySelectorAll("[data-i18n]").forEach((el) => {
      const key = el.getAttribute("data-i18n");
      if (key === "heroBadge") return;
      if (dict[key] !== undefined) {
        if (dict[key].includes("\n")) el.style.whiteSpace = "pre-line";
        el.textContent = dict[key];
      }
    });

    updateReleaseBadge();

    const langBtn = document.getElementById("lang-toggle");
    if (langBtn) langBtn.textContent = lang === "zh" ? "EN" : "中文";

    const privacyContainer = document.getElementById("privacy-content");
    if (privacyContainer) privacyContainer.innerHTML = dict.privacyBody;

    try { localStorage.setItem(STORAGE_LANG, lang); } catch {}
  }

  function pickAsset(assets, arch, isPortable) {
    const lowerArch = arch.toLowerCase();
    return assets.find((a) => {
      const n = a.name.toLowerCase();
      if (!n.includes(`win-${lowerArch}`)) return false;
      return isPortable ? n.endsWith("-portable.zip") : n.endsWith(".msix");
    });
  }

  async function detectPreferredArch() {
    try {
      if (navigator.userAgentData && navigator.userAgentData.getHighEntropyValues) {
        const info = await navigator.userAgentData.getHighEntropyValues(["architecture", "bitness"]);
        if (info.architecture === "arm") return "arm64";
        if (info.bitness === "32") return "x86";
      } else if (/arm64|aarch64/i.test(navigator.userAgent)) {
        return "arm64";
      }
    } catch {}
    return "x64";
  }

  function bindReleaseLinks(tag, assets, preferredArch) {
    latestTag = tag;
    updateReleaseBadge();

    const ver = tag.replace(/^v/i, "");
    const msix = pickAsset(assets, preferredArch, false) || pickAsset(assets, "x64", false);
    const zip = pickAsset(assets, preferredArch, true) || pickAsset(assets, "x64", true);
    const x64Zip = pickAsset(assets, "x64", true);
    const armZip = pickAsset(assets, "arm64", true);
    const sums = assets.find((a) => a.name.toLowerCase() === "sha256sums.txt");

    const msixUrl = msix
      ? msix.browser_download_url
      : `${RELEASES_URL}/download/${tag}/SolarWin-${ver}-win-${preferredArch}.msix`;
    const zipUrl = zip
      ? zip.browser_download_url
      : `${RELEASES_URL}/download/${tag}/SolarWin-${ver}-win-${preferredArch}-portable.zip`;

    for (const id of ["hero-msix-btn", "cta-msix-btn"]) {
      const el = document.getElementById(id);
      if (el) el.href = msixUrl;
    }
    for (const id of ["hero-zip-btn", "cta-zip-btn"]) {
      const el = document.getElementById(id);
      if (el) el.href = zipUrl;
    }
    const footX64 = document.getElementById("foot-x64-link");
    if (footX64 && x64Zip) footX64.href = x64Zip.browser_download_url;
    const footArm = document.getElementById("foot-arm64-link");
    if (footArm && armZip) footArm.href = armZip.browser_download_url;
    const checksumLink = document.getElementById("checksum-link");
    if (checksumLink && sums) checksumLink.href = sums.browser_download_url;
  }

  async function loadLatestRelease() {
    if (document.body.dataset.page !== "home") return;
    const arch = await detectPreferredArch();
    bindReleaseLinks(FALLBACK_TAG, [], arch);

    try {
      const res = await fetch(`https://api.github.com/repos/${REPO}/releases/latest`, {
        headers: { Accept: "application/vnd.github+json" },
      });
      if (!res.ok) return;
      const data = await res.json();
      if (data && data.tag_name && Array.isArray(data.assets)) {
        bindReleaseLinks(data.tag_name, data.assets, arch);
      }
    } catch {}
  }

  initTheme();
  applyLang(currentLang);
  const langBtn = document.getElementById("lang-toggle");
  if (langBtn) {
    langBtn.addEventListener("click", () => applyLang(currentLang === "zh" ? "en" : "zh"));
  }
  loadLatestRelease();
})();
