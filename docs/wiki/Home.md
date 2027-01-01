# SolarWin Wiki

欢迎来到 **SolarWin** 项目 Wiki。SolarWin 是对接 [Solar Network](https://api.solian.app) 的开源（**AGPL-3.0**）原生 Windows 桌面客户端，基于 **WinUI 3 · .NET 11 · Windows App SDK 2.7 · DirectComposition · Win2D · Rust OpenMLS** 构建。

> 当前版本：**2.0.10** ｜ 运行时：`.NET 11`（`net11.0-windows10.0.26100.0`）｜ 自动化测试：**733** 项（Release x64，含 Rust OpenMLS 原生集成测试）

## 快速导航

| 页面 | 内容说明 |
|---|---|
| [快速开始与构建](Getting-Started) | 开发环境、完整构建、测试运行与本地发布 |
| [系统架构](Architecture) | 解决方案结构、分层架构、核心管线与 240Hz GPU / SIMD 设计 |
| [功能模块一览](Features) | 社交、聊天、通话、数据中心、AI/寻思、网盘、钱包、点餐等模块与对应源码 |
| [本地数据库与性能优化](Local-Database-and-Performance) | EF Core 11 SQLite 冷热拆表、迁移历史、索引设计、写泵与三大性能优化 |
| [MLS 端到端加密](MLS-Encryption) | Rust OpenMLS 原生引擎、DPAPI/SQLCipher 纵深防御与异常恢复机制 |
| [打包、代码签名与商店上架](Packaging-Signing-and-Store) | CI/CD 三端打包、PDB 瘦身、SignPath 开源签名与 Microsoft Store 过审清单 |
| [常见问题与排查](FAQ-and-Troubleshooting) | `.NET 11` 发布配置、CPU 指令集要求、平台差异、日志与数据目录 |

## 平台能力矩阵

| 架构 | 社交 / 聊天 / 网盘 / 钱包 / 点餐 | LiveKit 音视频通话 | Rust MLS 端到端加密 | ReadyToRun 预编译 |
|---|:---:|:---:|:---:|:---:|
| **x64** | 支持 | 支持 | 支持 | 开启 |
| **ARM64** | 支持 | 支持 | 不含原生库（严格 fail-closed） | 开启 |
| **x86** | 支持 | 不含原生库 | 不含原生库（严格 fail-closed） | 关闭 |

## 关键仓库链接

- 主仓库：<https://github.com/huangming774/SolarWin>
- 下载与版本发布：<https://github.com/huangming774/SolarWin/releases>
- 变更日志：[CHANGELOG.md](https://github.com/huangming774/SolarWin/blob/master/CHANGELOG.md)
- 隐私政策：[PRIVACY.md](https://github.com/huangming774/SolarWin/blob/master/PRIVACY.md)
- 开源许可证：[LICENSE.txt](https://github.com/huangming774/SolarWin/blob/master/LICENSE.txt)（AGPL-3.0）
