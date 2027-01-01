# 常见问题与排查

## 1. Visual Studio 发布下拉框里只能选 `net10.0`、看不到 `net11.0`

原因通常是本地被 `.gitignore` 忽略的发布配置文件 `SolarWin/Properties/PublishProfiles/win-*.pubxml` 中仍写死了旧的 `<TargetFramework>`，或 VS 缓存了旧项目信息。

处理方式：
1. 检查 `win-x64.pubxml`、`win-x86.pubxml`、`win-arm64.pubxml`，将 `<TargetFramework>` 改为 `net11.0-windows10.0.26100.0`；
2. 关闭发布弹窗与标签页，右键 `SolarWin` 重新加载项目（或重启 VS 2026）；
3. 确认已安装 `.NET 11 SDK` 且 VS 2026 版本为 `18.12+`。

## 2. 命令行直接带 `/p:WindowsPackageType=MSIX` 编译失败

`SolarWin.csproj` 引用了 C++ 工程 `SolarWin.Native.vcxproj`，全局传 `/p:WindowsPackageType=MSIX` 会透传到 C++ 工程触发 `/ZW` 与 `/std:c++20` 冲突。请按 `.github/scripts/package-windows.ps1` 的做法先单独编译 `SolarWin.Native.vcxproj`，再对 `SolarWin.csproj` 传 `/p:BuildProjectReferences=false /p:WindowsPackageType=MSIX`。

## 3. 旧电脑无法启动 `.NET 11` 版本

`.NET 11` 已将 x64/x86 最低 CPU 指令集基线提升至 **`x86-64-v2`（要求 SSE4.2 等）**，且 Windows 默认 ReadyToRun 目标为 **`x86-64-v3`（AVX2）**：
- 不支持 `x86-64-v3` 但支持 `x86-64-v2` 的处理器仍可正常启动（回退 JIT）；
- 不支持 SSE4.2 的极老处理器无法运行 `.NET 11` 构建。

## 4. 为什么 ARM64 / x86 不能使用 MLS 端到端加密？

当前 Rust 原生库 `SolarWin.Mls.Native.dll` 仅针对 `win-x64` 构建与分发。为保证安全性，ARM64 与 x86 在加密群上严格执行 **fail-closed**，不会静默降级为明文发送。

## 5. 本地数据与崩溃日志在哪？

- 根目录：`%LOCALAPPDATA%\SolarWin\`
  - 每账号 SQLCipher 数据库：`db\{accountId:N}.db`
  - MLS 加密状态：`mls\{accountId:N}\`
  - 设备 ID：`device-id`
  - 缓存与离线快照：`cache\`（可在设置页一键清理）
  - 壁纸缓存：`wallpaper\`
  - 未处理异常日志：`unhandled-exceptions.log`（仅存本机，不会自动上传）

## 6. 升级到 v2.0.10 后建议重点关注的功能

- **标题栏拖拽与窗口控制**（Windows App SDK `2.7.2` 调整了 `ExtendsContentIntoTitleBar` 交互控件排除规则）
- **来电响铃、语音录制与 LiveKit 通话收发声**（`NAudio 3.4.0` + `Livekit.Rtc.Dotnet 1.0.0`）
- **瑞幸点餐与本机 MCP 桥接**（`ModelContextProtocol.AspNetCore 2.5.0`）
- **本地发布目录残留旧 `.pdb`**：升级前若本机曾发布到 `SolarWin\bin\win-x64\publish\`，重新发布前清空该目录即可清除旧版本留下的第三方 `.pdb`。
