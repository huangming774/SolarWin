# MLS 端到端加密

SolarWin 支持基于 **RFC 9420** 的群组/会话端到端加密，全部核心密码学运算在独立的 Rust 原生引擎 **`SolarWin.Mls.Native`** 内完成。

## 1. 引擎与密码套件

- **底层库**：Rust **OpenMLS `v0.8.1`**（含 `batch-ops.patch` 与 `member-add-outbox.patch` 两个本地补丁）
- **密码套件**：`MLS_128_DHKEMX25519_AES128GCM_SHA256_Ed25519`
- **传输格式**：密文信封以 `chat.mls.v2` 格式通过 WebSocket / REST 传输，不向服务器提交明文
- **平台支持**：目前仅 **x64** 包含 `SolarWin.Mls.Native.dll`；ARM64 与 x86 严格 **fail-closed**（绝不降级为明文发送）。

## 2. 纵深防御与本地密钥存储

- 每个账号拥有独立的 MLS 状态目录：`%LOCALAPPDATA%\SolarWin\mls\{accountId:N}\`（由 `MlsSecureStore` 管理）
- 设备标识由 `PersistentMlsDeviceIdProvider` 持久化至 `%LOCALAPPDATA%\SolarWin\device-id`
- Ed25519 身份私钥与每账号 SQLCipher 数据库密钥均通过 **Windows DPAPI（`CurrentUser` 作用域）** 加密保护，严禁明文落盘或写入日志。
- 解密失败时绝不回退展示或提交明文；密文字节存于独立 BLOB 列，避免混入 JSON 或日志。

## 3. 核心协同组件（`SolarWin/Services/`）

| 组件 | 职责 |
|---|---|
| `MlsClientService` | 会话加密生命周期编排：建群、加人、加解密、重置/重新引导、阻断与恢复 |
| `MlsNativeEngine` / `IMlsNativeEngine` | 对 `SolarWin.Mls.Native.dll` 的托管 P/Invoke 封装 |
| `MlsEnvelopeJournal` | 入站信封应用前后的确定性日志；若原生调用抛错则安全回滚，手动恢复时同步清理 |
| `MlsFanoutOutbox` | 成员变更 / Welcome 分发队列，避免网络失败丢失关键加密状态 |
| `MlsPendingInbox` | 尚未就绪或乱序到达的密文信封暂存队列 |
| `MlsRoomSendPolicy` | 房间加密模式与发送放行判定（本地就绪可即时解锁发送框） |

## 4. 全文检索与统计兼容性

- 解密成功后的明文消息会回写热表 `Content` 并自动纳入 `chat_messages_fts` 全文索引。
- 聊天数据中心的词云与文本流查询已兼容已解密的加密会话消息（不再无条件按 `IsEncrypted = 0` 丢弃已解密正文）。

## 5. 测试要求

运行测试时建议开启强制原生测试开关，确保 Rust FFI 集成测试不会被空跑跳过：

```powershell
$env:SOLARWIN_REQUIRE_NATIVE_MLS_TESTS = '1'
dotnet test SolarWin.Tests/SolarWin.Tests.csproj -c Release --arch x64 --nologo
```
