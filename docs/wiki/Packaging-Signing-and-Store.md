# 打包、代码签名与商店上架

## 1. GitHub Actions CI/CD 流水线

定义于 [`.github/workflows/dotnet-desktop.yml`](https://github.com/huangming774/SolarWin/blob/master/.github/workflows/dotnet-desktop.yml)，在推送 `master`、提交 PR 或推送 `v*` 标签时运行：

1. **`test`**：在 `windows-2025-vs2026` 上安装 `.NET 11.0.x` 与 Rust `1.89.0`（+ Perl + NASM），从源码构建 `SolarWin.Mls.Native.dll`，并带 `SOLARWIN_REQUIRE_NATIVE_MLS_TESTS=1` 跑通全量单元测试。
2. **`package`**：并行构建 `x86` / `x64` / `ARM64` 三个架构，调用 `.github/scripts/package-windows.ps1` 生成自包含便携 ZIP 与 MSIX（`v*` 标签推送时自动签名并生成 `.cer` 与 `SHA256SUMS`）。
3. **`smoke`**：在对应架构 runner 上启动便携包并校验 SQLite 可用性（ARM64 使用 `windows-11-arm`）。
4. **`release`**：仅在 `v*` 标签时汇总三端资产、生成 `SHA256SUMS.txt` 并发布 GitHub Release。

## 2. 发布体积瘦身（排除 `.pdb`）

`LiveChartsCore.SkiaSharpView.WinUI` 带入的 `SkiaSharp` / `HarfBuzzSharp` / `ANGLE` 原生包内附带约 **240 MB** 的 `.pdb` 调试符号。

- 在 `SolarWin.csproj` 的 `Release` 配置下设置了 `<CopyOutputSymbolsToPublishDirectory>false</CopyOutputSymbolsToPublishDirectory>`，并通过 `ExcludePdbsFromReleasePublish` 与 `ExcludePdbsFromReleaseMsix` 两个 MSBuild Target 剔除所有 `*.pdb`。
- 在 `.github/scripts/package-windows.ps1` 中增加了压缩前兜底清理与 MSIX 包内零 `.pdb` 断言。
- 实测 x64 Release 产物：`portable.zip` 约 **165.7 MB**（解压 `429.2 MB`，`pdbs=0`），`msix` 约 **181.6 MB**（解压 `459.3 MB`，`pdbs=0`）。Debug 构建不受影响。

## 3. 代码签名路线对比

| 场景 | 方案 | 说明 |
|---|---|---|
| **Microsoft Store 分发** | **微软自动重签名（免费）** | 上传 `.msixupload` 过审后微软自动用官方证书签名，无需自购证书 |
| **GitHub Releases 站外分发** | **SignPath Foundation（免费）** | 开源 AGPL-3.0 符合资格；需公开仓库、README 致谢、隐私政策、全员 2FA 与手动审批 |
| **Azure Artifact Signing** | 地区受限 | 个人仅支持美国/加拿大，组织暂不含中国大陆 |
| **商业 OV / EV 证书** | 第三方 CA 年费 | 数千元/年，适合商业软件 |

详见 [`README.md`](https://github.com/huangming774/SolarWin#下载与代码签名download--code-signing) 中的代码签名政策。

## 4. Microsoft Store 上架准备清单

1. **免费注册个人开发者账号**：前往 <https://storedeveloper.microsoft.com> 选择 **Individual developer (free)**，通过手机证件与实时自拍核验身份（无需国际信用卡）。
2. **关联真实包身份**：在 Partner Center 创建应用后，通过 Visual Studio 右键 `SolarWin` → **发布 → 将应用程序与 Microsoft Store 关联**，将 `Package.appxmanifest` 中的占位 `Name` / `Publisher` / `PublisherDisplayName` 替换为正式标识。
3. **权限核查**：未使用的 `systemAIModels` 已移除；`runFullTrust` 在提交备注中写明桌面聊天与原生组件用途；`microphone` / `webcam` / `location` 已在 [`PRIVACY.md`](https://github.com/huangming774/SolarWin/blob/master/PRIVACY.md) 披露。
4. **商店版更新策略**：提交商店前建议在检测到 `PackageSignatureKind.Store` 时默认关闭/隐藏 GitHub 启动更新检查（避免触发 Policy 10.2.5）。
5. **架构与审核材料**：
   - 首版建议先提交 `x64`（完整包含 MLS 加密与 LiveKit 通话），或注明平台差异；
   - 隐私政策 URL 填写 `https://github.com/huangming774/SolarWin/blob/master/PRIVACY.md`；
   - 认证备注提供可用测试账号（并说明 AI / 瑞幸需用户自填密钥）；
   - 上传前先跑一遍 VS 向导自带的 **Windows App Certification Kit (WACK)**；
   - 如非官方发行，在标题/说明中明确标注“第三方/非官方客户端”。
