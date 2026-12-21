# 聊天通知分级设计（按会话静音 / 勿扰时段 / 关键词提醒）

- 日期：2026-12-21
- 状态：设计已逐段确认（判定规则、组件与数据流、界面与测试）
- 范围：仅 `ChatMessageNotifier` 的聊天消息弹窗（系统通知 / 托盘气泡 / 应用内横幅）

## 背景与现状

桌面端目前只有一个全局开关 `AppSettings.ChatMessageNotifications`（`SolarWin/Helpers/AppSettings.cs:42`），在 `SolarWin/Services/ChatMessageNotifier.cs:144` 之后决定是否弹窗。服务器已经按会话保存了通知级别（`ChatMemberNotify`：All / Mentions / None），聊天详情页也已经有「通知：全部 / 仅提及 / 关闭」入口，但**桌面弹窗完全不遵守该级别**。

已核实的实现事实：

1. 会话通知级别不在房间上：`SnChatRoom` 没有 `Notify` 字段，级别挂在成员记录上（`ChatMemberTransmissionObject.Notify`，`SolarWin/Models/SnChatRoom.cs:119`；`SnChatMember.Notify`，`SolarWin/Models/SnChatMessage.cs:241`）。要判定某个会话的级别，必须拿到「我在该房间的那条成员记录」。
2. 聊天详情页的级别来自 `GET /messager/chat/{roomId}/members/me`（`GetMyChatMembershipAsync`，`SolarWin/Services/SolarApiClient.cs:567`），切换走 `UpdateMyChatNotifyAsync`（`SolarWin/ViewModels/ChatDetailViewModel.cs:2004`）。
3. 房间列表的 `Members` 会随整包 JSON 落进 SQLite（`SolarWin/Data/ChatRoomMapper.cs:284` 序列化 `PayloadJson`，`ToRoomDto` 反序列化回来），所以 `IChatDataCache.TryGetRooms` 拿到的房间通常带有成员列表；但成员表本身不落库，`TryGetRoomMembers` 只有在打开过该房间后才有数据。
4. WS `messages.new` 的 `chat_room` 是否携带 `members` 无法从代码确认（现有代码只用 `msg.ChatRoom?.Name`），设计上不依赖它。
5. `SnChatMessage.MembersMentioned`（`SolarWin/Models/SnChatMessage.cs:63`）全项目没有任何消费方，是成员 id 还是账号 id 无法从代码确定。
6. `SettingsStore` 只有字符串键值（`SolarWin/Helpers/SettingsStore.cs`），新增设置一律用字符串存储。
7. 无循环依赖风险：`ChatDataCache` 只依赖写泵与房间存储，`SolarApiClient` 只依赖 HTTP 工厂、令牌存储、MLS 设备 id 与会话闸门，都不依赖 `IChatMessageNotifier`。

## 目标与非目标

**目标**

- 按会话静音：桌面弹窗遵守服务器会话通知级别（All / Mentions / None）。
- 勿扰时段：每日固定时段内不弹聊天消息，可跨零点。
- 关键词提醒：明文消息命中关键词就弹，优先级压过静音与勿扰。

**非目标**

- 不改 Rust 原生库 `SolarWin.Mls.Native`。
- 不新增本机静音名单：会话级别仍以服务器为准，跨设备一致。
- 不动现有去重（`MaxTrackedIds = 800`）、前台判断、单一呈现面（托盘 / 系统 toast / 应用内横幅三选一）逻辑。
- 不做加密消息的关键词匹配（需要先解密，本次不做）。
- 不改服务器侧推送与「通知偏好」页的云端同步项。

## 判定规则

`ChatNotificationPolicy.Evaluate` 是一个纯函数，按顺序判定，命中即返回：

1. 全局开关关 → 抑制（`GlobalOff`）。全局开关是总闸，关键词不越过。
2. 正在前台看该会话（`ActiveRoomId == roomId` 且窗口在前台）→ 抑制（`ViewingRoom`）。现状行为保留，关键词也不越过：人就在看这个会话，再弹是噪音。
3. 关键词命中 → **弹出**，压过勿扰与静音。
4. 勿扰时段内 → 抑制（`QuietHours`）。
5. 房间级别 `None` → 抑制（`RoomMuted`）。
6. 房间级别 `Mentions` 且未提及我 → 抑制（`MentionsOnly`）。
7. 其余（`All` 或级别未知）→ 弹出。

### 勿扰时段语义

- 按本机时区的当天时刻判定（`DateTimeOffset.Now` 的本地时间部分）。
- 开关关 → 永不抑制。
- `开始 < 结束` → `[开始, 结束)`。
- `开始 > 结束` → 跨零点：`[开始, 24:00) ∪ [00:00, 结束)`。
- `开始 == 结束` → 全天勿扰；设置页必须明确提示这一含义。
- 边界：`t == 开始` 算在时段内，`t == 结束` 算不在。

### 关键词规范

- 存成多行文本，每行一个关键词。
- 规范化：按行拆分、去首尾空白、丢弃空行、忽略大小写去重（保留首次出现）、超过 64 字符的整行丢弃（不截断，避免半个词造成误匹配）、最多保留 50 个（超出部分丢弃）。
- 匹配：`plainText` 为空 → 不命中；关键词列表为空 → 不命中；否则按 `OrdinalIgnoreCase` 子串匹配，返回第一个命中的关键词。
- 只匹配明文正文 `msg.Content`；`msg.IsEncrypted` 为真时一律不参与匹配。

### 「提及我」的判定

`msg.MembersMentioned` 非空，且其中出现**我的成员 id 或我的账号 id** 任一即算命中。语义未验证，所以取并集，宁可多提醒一次。我的成员 id 与房间级别从同一条成员记录里一起取。

### 会话级别未知时的兜底

缓存里查不到我的成员记录时，按「全部」处理（与今天行为一致，不因数据缺失漏消息），同时后台补齐一次；后续消息遵守补齐后的级别。最差情况：已静音的房间在本次会话里多弹一条。

## 组件与职责

| 组件 | 位置 | 职责 | 依赖 |
|---|---|---|---|
| `ChatNotificationPolicy` | `SolarWin/Helpers/`（纯） | 判定规则；`Evaluate(request) → decision` | 无 |
| `ChatNotificationKeywords` | `SolarWin/Helpers/`（纯） | 多行文本 → 规范化关键词列表；匹配明文 | 无 |
| `ChatQuietHours` | `SolarWin/Helpers/`（纯） | 开关 + 起止时刻 → `IsActive(本机当天时刻)` | 无 |
| `ChatRoomNotifyLevelResolver` | `SolarWin/Helpers/`（纯） | 从三处成员数据里按我的账号 id 找成员记录 | 无 |
| `IChatRoomNotifyLevelStore` + 实现 | `SolarWin/Services/`（单例） | 内存字典 `房间 → (级别, 我的成员 id)` | 无 |
| `AppSettings` 新增 4 个键 | `SolarWin/Helpers/` | 勿扰开关、开始、结束、关键词原文 | `SettingsStore` |
| `ChatMessageNotifier` 改造 | `SolarWin/Services/` | 组装快照并调用判定；未知级别后台补齐 | 新增 `IChatDataCache`、`ISolarApiClient`、`IChatRoomNotifyLevelStore` |
| `ChatDetailViewModel` | `SolarWin/ViewModels/` | 加载 `me` 后、切换级别成功后写入级别存储 | 新增 `IChatRoomNotifyLevelStore` |
| 设置页卡片 | `SolarWin/Views/SettingsPage.xaml` + `SolarWin/ViewModels/SettingsViewModel.cs` | 勿扰开关、两个 `TimePicker`、关键词多行框、说明文字 | `AppSettings` |

### 关键签名

```csharp
// Helpers/ChatNotificationKeywords.cs
public static class ChatNotificationKeywords
{
    public const int MaxKeywords = 50;
    public const int MaxKeywordLength = 64;

    public static IReadOnlyList<string> Parse(string? raw);
    public static string? Match(IReadOnlyList<string> keywords, string? plainText);
}

// Helpers/ChatQuietHours.cs
public readonly record struct ChatQuietHours(bool Enabled, TimeSpan Start, TimeSpan End)
{
    public bool IsActive(TimeSpan localTimeOfDay);
}

// Helpers/ChatNotificationPolicy.cs
public enum ChatNotificationSuppressReason { GlobalOff, ViewingRoom, QuietHours, RoomMuted, MentionsOnly }

public sealed record ChatNotificationRequest(
    bool GlobalEnabled,
    bool IsViewingRoom,
    ChatMemberNotify? RoomNotify,
    bool IsMentioningMe,
    bool IsEncrypted,
    string? PlainText,
    IReadOnlyList<string> Keywords,
    ChatQuietHours QuietHours,
    TimeSpan LocalTimeOfDay);

public readonly record struct ChatNotificationDecision(
    bool ShouldShow,
    ChatNotificationSuppressReason? Reason,
    string? MatchedKeyword);

public static class ChatNotificationPolicy
{
    public static ChatNotificationDecision Evaluate(ChatNotificationRequest request);
}

// Helpers/ChatRoomNotifyLevelResolver.cs
public readonly record struct ChatRoomMembership(ChatMemberNotify Notify, Guid MemberId);

public static class ChatRoomNotifyLevelResolver
{
    public static ChatRoomMembership? Resolve(
        Guid accountId,
        IEnumerable<ChatMemberTransmissionObject>? payloadMembers,
        IEnumerable<ChatMemberTransmissionObject>? cachedRoomMembers,
        IEnumerable<SnChatMember>? cachedMembers);
}

// Services/IChatRoomNotifyLevelStore.cs
public interface IChatRoomNotifyLevelStore
{
    bool TryGet(Guid roomId, out ChatRoomMembership membership);
    void Set(Guid roomId, ChatRoomMembership membership);
    void SetNotify(Guid roomId, ChatMemberNotify notify); // 保留已有 MemberId；无记录时忽略
    void Clear();
}
```

解析器的查找顺序：`payloadMembers`（WS 包里的 `msg.ChatRoom?.Members`）→ `cachedRoomMembers`（`IChatDataCache.TryGetRooms` 里该房间的 `Members`）→ `cachedMembers`（`IChatDataCache.TryGetRoomMembers`）。按 `AccountId == accountId` 匹配；`accountId` 为空或三处都没有 → 返回 null。级别存储用锁保证线程安全。

### 设置键与默认值

| 键 | 形式 | 默认 |
|---|---|---|
| `ChatQuietHoursEnabled` | `"1"` / `"0"` | `"0"`（关） |
| `ChatQuietHoursStart` | `"HH:mm"` | `"23:00"` |
| `ChatQuietHoursEnd` | `"HH:mm"` | `"08:00"` |
| `ChatNotificationKeywords` | 多行原文 | 空 |

时间解析失败回退默认值；关键词原文原样保存，规范化只在读取与匹配时做。

## 数据流

一条新消息的处理顺序：

1. 事件类型过滤（`messages.new` / `message.new` / `messages.created` / `message.created`）——不变。
2. 反序列化为 `SnChatMessage`——不变。
3. 自身消息过滤——不变。
4. 去重（每条消息 id 最多一次）——不变，且保持在判定之前。
5. 取会话级别：先查级别存储；未命中则用解析器从 `msg.ChatRoom?.Members`、缓存房间成员、缓存成员表解析并写入存储；仍为 null 则按未知处理并触发一次后台补齐。
6. 组装快照：全局开关、`IsViewingRoom`（`ActiveRoomId == roomId` 且窗口在前台）、级别、是否提及我、是否加密、明文正文、关键词列表（每次从 `AppSettings` 读并规范化）、勿扰设置、本机当天时刻。
7. `Evaluate`：抑制则到此为止，不做任何呈现；弹出则走原有标题 / 正文 / 单一呈现面逻辑，命中关键词时标题加 `【关键词】` 前缀。

**级别存储的写入点**（三处，保证不读到过期值）：

- 通知器解析成功后写入。**存储命中即直接使用，不再重新解析**，避免缓存里的旧级别覆盖详情页刚写入的新值。
- 聊天详情页加载 `me` 成功后写入 `(me.Notify, me.Id)`，并把 `me.Id` 记在字段里供切换时复用。
- 聊天详情页切换级别成功后写入完整记录 `Set(roomId, new ChatRoomMembership(next, 最近一次 me.Id))`；只有在拿不到成员 id 时才退回 `SetNotify`（无记录则忽略，此时该房间的新级别在下一次解析或重新进入会话后生效）。

账号切换时 `Clear()`（沿用现有 `OnAuthChanged` 的清理时机），同时清空后台补齐的已尝试集合。

**后台补齐**：`GetMyChatMembershipAsync(roomId, ct)`，10 秒超时；成功则写入 `(me.Notify, me.Id)`；失败或超时静默忽略。每个会话每个房间最多尝试一次，失败不重试，避免请求风暴。

## 错误处理

- 解析器任何异常 → 视为未知（按「全部」），不影响收包。
- 后台补齐失败或超时 → 静默忽略，本次会话该房间不再重试。
- 设置值解析失败 → 回退默认（勿扰关、23:00、08:00、空关键词），UI 仍可编辑。
- 判定器是纯函数，不抛异常；通知器侧沿用现有「失败即忽略」风格，任何异常都不得影响 WS 收包。

## 界面

设置页「外观与常规」新增一张卡片「通知分级」，与现有两个桌面开关同组：

- 勿扰时段开关（`ToggleSwitch`）。
- 开始 / 结束两个 `TimePicker`，`Time` 双向绑 `TimeSpan`。
- 关键词多行 `TextBox`（`AcceptsReturn`，高度约 96，`UpdateSourceTrigger=LostFocus`，避免每敲一个键就写一次设置）。
- 三行说明文字：
  - 「开始与结束相同 = 全天勿扰；开始晚于结束 = 跨零点」
  - 「关键词每行一个，忽略大小写；命中时优先于勿扰与会话静音；加密消息不参与匹配」
  - 「按会话静音：打开会话 → 菜单 → 通知：全部/仅提及/关闭（与账号云端同步）」
- 不新增会话级界面，按会话静音直接复用聊天详情页现有入口。

`SettingsViewModel` 增加四个属性（勿扰开关、开始、结束、关键词文本），构造时从 `AppSettings` 读、变更时写回。

## 测试

纯逻辑走 TDD（先写测试观察 RED，再实现到 GREEN）：

- `ChatNotificationPolicyTests`：七步优先级矩阵全覆盖——全局关优先于关键词、正在看优先于关键词、关键词压过勿扰与静音、勿扰、`None`、`Mentions` + 提及我、`Mentions` + 未提及、`All`、未知级别照弹。
- `ChatNotificationKeywordsTests`：解析（空行、首尾空白、去重、大小写、50 个上限、64 字符上限）与匹配（子串、大小写不敏感、空文本与加密消息不匹配）。
- `ChatQuietHoursTests`：正常区间、跨零点、边界（等于开始 → 抑制、等于结束 → 不抑制）、起止相同 = 全天、开关关。
- `ChatRoomNotifyLevelResolverTests`：WS 成员优先于缓存、缓存房间成员、缓存成员表、三处都没有 → null、按账号 id 命中我的记录、同时返回我的成员 id。
- `ChatRoomNotifyLevelStoreTests`：`Set` / `TryGet`、`SetNotify` 保留成员 id、`Clear`、并发读写不抛。
- 新增源文件必须在 `SolarWin.Tests.csproj` 里加 `<Compile Include="..\SolarWin\...\" Link="..." />`。
- 改完通知器后跑全量测试（当前 585 项）确认无回归。

构建与手工验证（本机无 C++ 工具链，用 ARM64 平台跳过原生项目引用）：

```powershell
dotnet build SolarWin\SolarWin.csproj -p:Platform=ARM64 -p:RuntimeIdentifier=win-arm64 -c Debug --nologo -v m
dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --nologo
```

手工四场景：跨零点勿扰生效、关键词命中压过静音、已静音会话不弹、「仅提及」会话只有提及我才弹。

## 已知风险与未验证点

- `members_mentioned` 的 id 语义未验证 → 取成员 id 与账号 id 的并集。
- WS `chat_room.members` 是否存在未验证 → 不依赖，靠缓存与后台补齐。
- 级别存储是内存态，重启后靠房间列表、聊天详情页、后台补齐重建；极端情况下首条消息级别未知 → 按「全部」。
- 级别存储在会话内优先于缓存与服务器：在其它设备上改了某个会话的级别，本机要等重新进入该会话（详情页重新加载 `me`）或重启后才生效。
- 若某个房间的成员 id 始终拿不到（存储里 `MemberId` 为空），「仅提及」判定退化为只按账号 id 匹配。
- 关键词只匹配明文；加密会话的关键词提醒需要先解密，本次不做。
- 后台补齐每会话每房间一次，失败不重试，因此「未知 → 全部」的最差情况是每会话每房间多弹一条。
