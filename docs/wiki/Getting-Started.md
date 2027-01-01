# 快速开始与构建

## 1. 环境要求

| 组件 | 要求 |
|---|---|
| 操作系统 | Windows 10 1809+（`10.0.17763.0`）或 Windows 11 |
| .NET SDK | **.NET 11 SDK**（`11.0.x`，支持 `net11.0-windows10.0.26100.0`） |
| IDE / 工具链 | **Visual Studio 2026（`18.12+`）**，需勾选 **.NET 桌面开发** 与 **使用 C++ 的桌面开发** |
| CPU 基线（运行时） | x64/x86 需支持 `x86-64-v2`（SSE4.2+）；R2R 默认目标为 `x86-64-v3`（AVX2） |
| Rust 工具链（可选） | 仅在重新编译 `SolarWin.Mls.Native` 时需要（CI 固定 `1.89.0-x86_64-pc-windows-msvc` + Perl + NASM） |

## 2. 克隆与还原

```powershell
git clone https://github.com/huangming774/SolarWin.git
cd SolarWin
```

由于解决方案 `SolarWin.slnx` 包含 C++ 原生工程 `SolarWin.Native.vcxproj`，**请使用 Visual Studio 或 Developer PowerShell for VS 中的 `msbuild` 构建完整应用**（不要只用 `dotnet build SolarWin.slnx`）。

## 3. 构建主程序（x64）

```powershell
# 还原并编译 Debug x64（含 C++ SolarWin.Native.dll）
msbuild SolarWin.slnx /t:Restore /p:Configuration=Debug /p:Platform=x64
msbuild SolarWin.slnx /t:Build /p:Configuration=Debug /p:Platform=x64
```

如需构建 `ARM64`（无 C++ 原生库与 MLS 原生库）或 `x86`：

```powershell
msbuild SolarWin/SolarWin.csproj /t:Restore /p:Configuration=Release /p:Platform=ARM64
```

## 4. 运行单元测试

`SolarWin.Tests` 通过源文件链接复用纯逻辑、SQLite、API 契约及 MLS 原生 FFI 层，无需拉起 WinUI 宿主：

```powershell
# 常规运行
dotnet test SolarWin.Tests/SolarWin.Tests.csproj -c Release --arch x64 --nologo

# 强制要求原生 Rust OpenMLS FFI 测试真实执行（缺 DLL 时直接失败而非跳过）
$env:SOLARWIN_REQUIRE_NATIVE_MLS_TESTS = '1'
dotnet test SolarWin.Tests/SolarWin.Tests.csproj -c Release --arch x64 --nologo
```

## 5. 发布与打包

```powershell
# 单文件自包含 Release 发布（便携版建议通过 CI 脚本目录发布以保留原生依赖）
msbuild SolarWin/SolarWin.csproj /t:Publish /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64

# 使用 CI 同款脚本生成便携 ZIP + 未签名 MSIX（自动排除 .pdb）
pwsh .github/scripts/package-windows.ps1 -Platform x64 -OutputDirectory ./dist
```

更多打包、签名与商店上架细节见 [打包、代码签名与商店上架](Packaging-Signing-and-Store)。

## 6. 编译 Rust OpenMLS 原生库（可选）

仅在修改 `SolarWin.Mls.Native` 源码或更新 OpenMLS 补丁时需要：

```powershell
pwsh ./SolarWin.Mls.Native/build-native.ps1
```

产物输出至 `SolarWin.Mls.Native/target/win-x64/SolarWin.Mls.Native.dll`，主工程 `SolarWin.csproj` 会在 x64 构建时自动将其作为内容文件复制到输出/发布目录。
