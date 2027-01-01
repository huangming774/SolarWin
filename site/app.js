/* ============================================================================
   SolarWin Minimalist Liquid Glass Site — Theme, i18n, Live Release Links
   ============================================================================ */

(() => {
  const REPO = "huangming774/SolarWin";
  const FALLBACK_TAG = "v2.0.10";
  const RELEASES_URL = `https://github.com/${REPO}/releases`;
  const STORAGE_THEME = "solarwin-site-theme";
  const STORAGE_LANG = "solarwin-site-lang";

  const I18N = {
    zh: {
      pageTitle: "SolarWin — 每一句，说到就到",
      privacyPageTitle: "隐私政策 — SolarWin",
      navFeatures: "功能",
      navPricing: "定价",
      navDownload: "下载",
      navPrivacy: "隐私政策",
      navHome: "返回首页",
      sloganLead: "每一句",
      sloganTail: "，说到就到",
      heroSubtitle: "原生加密即时通讯，融合高刷渲染与高清音视频，让沟通纯粹自由。",
      btnStore: "MSIX 安装包",
      btnDirect: "官网便携版下载",
      trustTag: "端到端加密 · 开源零追踪",
      msg1: "语音房已开好，进群直接连麦？",
      msg2: "收到，端到端加密通道已就绪。",
      msg3: "秒收，画面很稳 ✨",
      inputHint: "发送加密消息…",
      f1Title: "端到端加密",
      f1Desc: "Rust OpenMLS 原生加密，密钥仅留本机。",
      f2Title: "多端云同步",
      f2Desc: "消息与网盘实时同步，离线记录秒级检索。",
      f3Title: "毫秒级送达",
      f3Desc: "240Hz 硬件合成与实时长连，气泡瞬时触达。",
      ctaTitle: "即刻开启纯粹沟通",
      qrCaption: "扫码获取最新发行版",
      colProduct: "产品",
      colDownload: "下载",
      colDev: "开发者",
      colSecurity: "安全",
      linkChangelog: "更新日志",
      privacyHeading: "隐私政策",
      privacyMeta: "生效日期：2027-01-02 · SolarWin（AGPL-3.0）",
      privacyBody: `
        <p>SolarWin 是一款基于 <strong>AGPL-3.0</strong> 开源的原生 Windows 桌面客户端（对接 Solar Network 平台）。本隐私政策同时适用于 SolarWin 客户端与本网站。</p>
        <h2>1. 无开发者遥测、追踪与广告</h2>
        <p>客户端与本网站均<strong>不内置</strong>广告 SDK、Cookie、第三方统计脚本或开发者遥测服务器。维护者不会收集、出售或接收你的账号凭证、聊天记录、媒体文件或位置信息。</p>
        <h2>2. 本地存储与加密保护</h2>
        <ul>
          <li><strong>账号令牌</strong>：按账号隔离存储于 Windows <strong>PasswordVault</strong>。</li>
          <li><strong>本地聊天数据库</strong>：每账号独立 SQLite / SQLCipher 文件（<code>%LOCALAPPDATA%\\SolarWin\\</code>）；密钥与 OpenMLS 私钥经 <strong>Windows DPAPI</strong>（CurrentUser）保护。</li>
          <li><strong>第三方密钥与缓存</strong>：可选 AI 与瑞幸 MCP 密钥经 <strong>Windows DPAPI</strong> 加密保存；缓存与本地异常日志仅存本机，不会自动上传。</li>
        </ul>
        <h2>3. 网络请求与设备权限</h2>
        <ul>
          <li><strong>Solar Network（<code>api.solian.app</code>）</strong>：登录、聊天、MLS 密文交换、网盘、钱包及 LiveKit 通话。</li>
          <li><strong>可选直连服务</strong>：AI 对话（本地聊天只读工具默认关闭）、瑞幸 MCP 点餐、天气定位，以及可关闭的 GitHub Release 公开版本检查。</li>
          <li><strong>麦克风 / 摄像头 / 位置</strong>：仅在你主动录制语音、发起/接听通话或请求自动定位时使用。</li>
        </ul>
        <h2>4. 代码签名与数据删除</h2>
        <p>Free code signing provided by <a href="https://signpath.io/" target="_blank" rel="noopener">SignPath.io</a>, certificate by <a href="https://signpath.org/" target="_blank" rel="noopener">SignPath Foundation</a>。你可随时在应用设置中移除账号、清空本地数据库与缓存，或卸载并删除 <code>%LOCALAPPDATA%\\SolarWin\\</code>。</p>
      `,
    },
    en: {
      pageTitle: "SolarWin — Every word, there in an instant",
      privacyPageTitle: "Privacy Policy — SolarWin",
      navFeatures: "Features",
      navPricing: "Pricing",
      navDownload: "Download",
      navPrivacy: "Privacy",
      navHome: "Home",
      sloganLead: "Every word",
      sloganTail: ", instant.",
      heroSubtitle: "Native encrypted messaging with 240Hz GPU rendering and crystal-clear calls.",
      btnStore: "MSIX Installer",
      btnDirect: "Portable ZIP",
      trustTag: "End-to-End Encrypted · Open Source · Zero Tracking",
      msg1: "Voice room is up — hop in?",
      msg2: "In. OpenMLS encrypted channel active.",
      msg3: "Instant delivery, super smooth ✨",
      inputHint: "Send an encrypted message…",
      f1Title: "E2E Encrypted",
      f1Desc: "Native Rust OpenMLS keeps keys strictly on your device.",
      f2Title: "Cloud Sync",
      f2Desc: "Real-time chat and drive sync with instant offline search.",
      f3Title: "Instant Delivery",
      f3Desc: "240Hz GPU compositing and live sockets deliver in milliseconds.",
      ctaTitle: "Start pure conversations today",
      qrCaption: "Scan for latest release",
      colProduct: "Product",
      colDownload: "Download",
      colDev: "Developers",
      colSecurity: "Security",
      linkChangelog: "Changelog",
      privacyHeading: "Privacy Policy",
      privacyMeta: "Effective Date: 2027-01-02 · SolarWin (AGPL-3.0)",
      privacyBody: `
        <p>SolarWin is an open-source (<strong>AGPL-3.0</strong>) native Windows client for Solar Network. This policy covers both the desktop app and this website.</p>
        <h2>1. Zero Telemetry, Tracking, or Ads</h2>
        <p>Neither the app nor this website includes ad SDKs, cookies, analytics scripts, or developer telemetry servers. The maintainer never collects or receives your credentials, messages, media, or location.</p>
        <h2>2. Local Storage & Encryption</h2>
        <ul>
          <li><strong>Account tokens</strong>: Isolated per account in Windows <strong>PasswordVault</strong>.</li>
          <li><strong>Local chat databases</strong>: Per-account SQLCipher databases under <code>%LOCALAPPDATA%\\SolarWin\\</code>; DB keys and OpenMLS keys are protected via <strong>Windows DPAPI</strong> (<code>CurrentUser</code>).</li>
          <li><strong>Optional keys & caches</strong>: Optional AI and Luckin MCP keys use <strong>Windows DPAPI</strong>; caches and local crash logs never leave your PC.</li>
        </ul>
        <h2>3. Network & Permissions</h2>
        <ul>
          <li><strong>Solar Network (<code>api.solian.app</code>)</strong>: Auth, messaging, MLS envelopes, drive, wallet, and LiveKit calls.</li>
          <li><strong>Optional services</strong>: User-configured AI endpoint (local chat tools off by default), Luckin MCP, weather lookup, and public GitHub Releases check.</li>
          <li><strong>Mic / Webcam / Location</strong>: Used only when you record voice clips, join calls, or trigger location lookup.</li>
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
    document.documentElement.setAttribute("data-theme", theme === "light" ? "light" : "dark");
  }

  function initTheme() {
    let saved = null;
    try { saved = localStorage.getItem(STORAGE_THEME); } catch {}
    applyTheme(saved === "light" ? "light" : "dark");

    const btn = document.getElementById("theme-toggle");
    if (btn) {
      btn.addEventListener("click", () => {
        const next = document.documentElement.getAttribute("data-theme") === "light" ? "dark" : "light";
        applyTheme(next);
        try { localStorage.setItem(STORAGE_THEME, next); } catch {}
      });
    }
  }

  let currentLang = detectInitialLang();

  function applyLang(lang) {
    currentLang = lang;
    document.documentElement.lang = lang === "zh" ? "zh-CN" : "en";
    const dict = I18N[lang];
    document.title = document.body.dataset.page === "privacy" ? dict.privacyPageTitle : dict.pageTitle;

    document.querySelectorAll("[data-i18n]").forEach((el) => {
      const key = el.getAttribute("data-i18n");
      if (dict[key] !== undefined) el.textContent = dict[key];
    });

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
    const ver = tag.replace(/^v/i, "");
    const mockVer = document.getElementById("mock-version");
    if (mockVer) mockVer.textContent = `OpenMLS · ${tag}`;

    const msix = pickAsset(assets, preferredArch, false) || pickAsset(assets, "x64", false);
    const zip = pickAsset(assets, preferredArch, true) || pickAsset(assets, "x64", true);
    const x64Zip = pickAsset(assets, "x64", true);
    const armZip = pickAsset(assets, "arm64", true);
    const sums = assets.find((a) => a.name.toLowerCase() === "sha256sums.txt");

    const msixUrl = msix ? msix.browser_download_url : `${RELEASES_URL}/download/${tag}/SolarWin-${ver}-win-${preferredArch}.msix`;
    const zipUrl = zip ? zip.browser_download_url : `${RELEASES_URL}/download/${tag}/SolarWin-${ver}-win-${preferredArch}-portable.zip`;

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
  initSpotlight();
  loadLatestRelease();
})();
