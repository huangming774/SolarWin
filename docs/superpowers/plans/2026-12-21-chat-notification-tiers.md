# 聊天通知分级 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让桌面端聊天消息弹窗按会话静音（服务器级别）、每日勿扰时段、关键词提醒三级判定，取代现在的单一全局开关。

**Architecture:** 判定规则做成零 I/O 的纯函数（`ChatNotificationPolicy` + 关键词/勿扰/级别解析三个小纯类），会话级别放在一个进程内内存存储里（服务器仍是唯一事实来源），`ChatMessageNotifier` 只在现有链路里插入一次判定，去重、前台判断、单一呈现面逻辑保持不变。

**Tech Stack:** .NET 10 / C#（`net10.0-windows10.0.26100.0`）、WinUI 3、CommunityToolkit.Mvvm 8.4.2、xunit 2.9.3。

## Global Constraints

- 规格来源：`docs/superpowers/specs/2026-12-21-chat-notification-tiers-design.md`（判定顺序、勿扰语义、关键词规范、兜底策略以规格为准）。
- 只改托管 C#/XAML；**不要修改或重建 Rust 原生库 `SolarWin.Mls.Native`**。
- 纯逻辑一律 TDD：先写测试、运行确认失败（RED），再写实现、运行确认通过（GREEN）。
- 新增的纯逻辑源文件必须在 `SolarWin.Tests/SolarWin.Tests.csproj` 的第一个链接 ItemGroup 里加一行 `<Compile Include="..\SolarWin\...\" Link="..." />`，否则测试工程编译不到。
- 测试命令：`dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --nologo`；按类过滤加 `--filter "FullyQualifiedName~<类名>"`。
- 构建命令（本机缺 C++ 工具链，必须用 ARM64 绕过原生项目引用）：`dotnet build SolarWin\SolarWin.csproj -p:Platform=ARM64 -p:RuntimeIdentifier=win-arm64 -c Debug --nologo -v m`。
- 不改现有去重（`MaxTrackedIds = 800`）、前台判断、单一呈现面（托盘 / 系统 toast / 应用内横幅三选一）逻辑；不新增本机静音名单。
- 新增 XAML 不得使用径向渐变的 `Center`/`GradientOrigin`/`RadiusX`/`RadiusY`、`GradientStop.Opacity`、画刷上的 `x:Name`、`GradientStop.Color` 里的 `{ThemeResource}`——本 SDK 下 XAML 编译器会静默失败（退出码 1、无输出）。本计划的新增 XAML 不涉及渐变。
- 用 `edit` 工具改文件时，`old_string` 要把下一行一并纳入（或用唯一锚点），否则会把下一行合并进当前行。
- 删除文件只能用 `rm -- "<路径>"`；`Remove-Item` 会被本地安全策略拦截。
- **提交需用户明确批准**：工作区里已有未提交改动（AI 功能、介绍界面）。每个任务的提交步骤在执行前必须先跑 `git diff --cached --name-only` 复核暂存内容；凡是涉及已被改动的文件（`SolarWin.Tests/SolarWin.Tests.csproj`、`SolarWin/Helpers/AppSettings.cs`、`SolarWin/Services/ServiceCollectionExtensions.cs`、`SolarWin/Views/SettingsPage.xaml`）时，先向用户确认是否一并提交，未确认则跳过该提交步骤，改动留在工作区。

---

## File Structure

**新增（纯逻辑，可单测）**

- `SolarWin/Helpers/ChatNotificationKeywords.cs` — 多行关键词文本的规范化与明文匹配。
- `SolarWin/Helpers/ChatQuietHours.cs` — 每日勿扰时段判定（含跨零点与全天）。
- `SolarWin/Helpers/ChatNotificationPolicy.cs` — 七步判定规则；请求/结果/抑制原因类型。
- `SolarWin/Helpers/ChatRoomNotifyLevelResolver.cs` — 从三处成员数据里找「我的成员记录」。
- `SolarWin/Services/IChatRoomNotifyLevelStore.cs` + `SolarWin/Services/ChatRoomNotifyLevelStore.cs` — 会话内 `房间 → (级别, 我的成员 id)` 内存存储。

**修改**

- `SolarWin/Helpers/AppSettings.cs` — 四个新设置键。
- `SolarWin/Services/ChatMessageNotifier.cs` — 插入判定、级别解析、后台补齐、关键词标题前缀。
- `SolarWin/Services/ServiceCollectionExtensions.cs` — 注册级别存储。
- `SolarWin/ViewModels/ChatDetailViewModel.cs` — 加载 `me` 与切换级别后写入存储。
- `SolarWin/ViewModels/SettingsViewModel.cs` + `SolarWin/Views/SettingsPage.xaml` — 「通知分级」卡片。

**测试**

- `SolarWin.Tests/ChatNotificationKeywordsTests.cs`
- `SolarWin.Tests/ChatQuietHoursTests.cs`
- `SolarWin.Tests/ChatNotificationPolicyTests.cs`
- `SolarWin.Tests/ChatRoomNotifyLevelResolverTests.cs`
- `SolarWin.Tests/ChatRoomNotifyLevelStoreTests.cs`

---

### Task 1: 关键词解析与匹配

**Files:**
- Create: `SolarWin/Helpers/ChatNotificationKeywords.cs`
- Test: `SolarWin.Tests/ChatNotificationKeywordsTests.cs`
- Modify: `SolarWin.Tests/SolarWin.Tests.csproj`（在第一个链接 ItemGroup 末尾追加一行）

**Interfaces:**
- Consumes: 无。
- Produces:
  - `public static class ChatNotificationKeywords`（命名空间 `SolarWin.Helpers`）
  - `public const int MaxKeywords = 50;`
  - `public const int MaxKeywordLength = 64;`
  - `public static IReadOnlyList<string> Parse(string? raw)`
  - `public static string? Match(IReadOnlyList<string> keywords, string? plainText)`

- [ ] **Step 1: 写失败的测试**

创建 `SolarWin.Tests/ChatNotificationKeywordsTests.cs`：

```csharp
using SolarWin.Helpers;

namespace SolarWin.Tests;

public sealed class ChatNotificationKeywordsTests
{
    [Fact]
    public void NullOrBlankRawProducesEmptyList()
    {
        Assert.Empty(ChatNotificationKeywords.Parse(null));
        Assert.Empty(ChatNotificationKeywords.Parse(string.Empty));
        Assert.Empty(ChatNotificationKeywords.Parse("   \r\n \n"));
    }

    [Fact]
    public void LinesAreTrimmedAndBlankLinesDropped()
    {
        var keywords = ChatNotificationKeywords.Parse("  紧急 \r\n\r\n 部署\n");

        Assert.Equal(new[] { "紧急", "部署" }, keywords);
    }

    [Fact]
    public void DuplicatesAreDroppedIgnoringCaseKeepingFirst()
    {
        var keywords = ChatNotificationKeywords.Parse("Deploy\ndeploy\nDEPLOY\n发布");

        Assert.Equal(new[] { "Deploy", "发布" }, keywords);
    }

    [Fact]
    public void OverlongLinesAreDroppedNotTruncated()
    {
        var tooLong = new string('a', ChatNotificationKeywords.MaxKeywordLength + 1);

        var keywords = ChatNotificationKeywords.Parse($"{tooLong}\nok");

        Assert.Equal(new[] { "ok" }, keywords);
    }

    [Fact]
    public void ExactlyMaxLengthLineIsKept()
    {
        var exact = new string('b', ChatNotificationKeywords.MaxKeywordLength);

        var keywords = ChatNotificationKeywords.Parse(exact);

        Assert.Equal(new[] { exact }, keywords);
    }

    [Fact]
    public void ListIsCappedAtMaxKeywords()
    {
        var raw = string.Join('\n', Enumerable.Range(0, ChatNotificationKeywords.MaxKeywords + 10).Select(i => $"k{i}"));

        var keywords = ChatNotificationKeywords.Parse(raw);

        Assert.Equal(ChatNotificationKeywords.MaxKeywords, keywords.Count);
        Assert.Equal("k0", keywords[0]);
        Assert.Equal($"k{ChatNotificationKeywords.MaxKeywords - 1}", keywords[^1]);
    }

    [Fact]
    public void MatchIsCaseInsensitiveSubstringAndReturnsStoredKeyword()
    {
        var keywords = ChatNotificationKeywords.Parse("Deploy\n发布");

        Assert.Equal("Deploy", ChatNotificationKeywords.Match(keywords, "please deploy now"));
        Assert.Equal("发布", ChatNotificationKeywords.Match(keywords, "今晚发布版本"));
    }

    [Fact]
    public void MatchReturnsFirstKeywordInListOrder()
    {
        var keywords = ChatNotificationKeywords.Parse("b\na");

        Assert.Equal("b", ChatNotificationKeywords.Match(keywords, "ab"));
    }

    [Fact]
    public void MatchReturnsNullForEmptyInputs()
    {
        Assert.Null(ChatNotificationKeywords.Match([], "任意文本"));
        Assert.Null(ChatNotificationKeywords.Match(ChatNotificationKeywords.Parse("部署"), null));
        Assert.Null(ChatNotificationKeywords.Match(ChatNotificationKeywords.Parse("部署"), "   "));
    }
}
```

- [ ] **Step 2: 把源文件链接进测试工程**

在 `SolarWin.Tests/SolarWin.Tests.csproj` 第一个链接 ItemGroup 的最后一行（`<Compile Include="..\SolarWin\Repositories\IChatSearchRepository.cs" Link="Repositories\IChatSearchRepository.cs" />`）之后追加：

```xml
    <Compile Include="..\SolarWin\Helpers\ChatNotificationKeywords.cs" Link="Helpers\ChatNotificationKeywords.cs" />
```

- [ ] **Step 3: 运行测试确认失败**

Run: `dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --filter "FullyQualifiedName~ChatNotificationKeywords" --nologo`
Expected: FAIL —— 编译错误 `CS0246: 未能找到类型或命名空间名“ChatNotificationKeywords”`（源文件还不存在）。

- [ ] **Step 4: 写最小实现**

创建 `SolarWin/Helpers/ChatNotificationKeywords.cs`：

```csharp
namespace SolarWin.Helpers;

/// <summary>
/// Keyword list for chat popup alerts: parse the multi-line setting into a normalized list
/// and match it against a plain-text message body. No I/O, no UI types.
/// </summary>
public static class ChatNotificationKeywords
{
    public const int MaxKeywords = 50;
    public const int MaxKeywordLength = 64;

    /// <summary>
    /// One keyword per line: trim, drop blank lines, drop lines longer than
    /// <see cref="MaxKeywordLength"/> (never truncate — half a word would misfire),
    /// drop case-insensitive duplicates keeping the first, keep at most <see cref="MaxKeywords"/>.
    /// </summary>
    public static IReadOnlyList<string> Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in raw.Split('\n'))
        {
            var keyword = line.Trim();
            if (keyword.Length == 0 || keyword.Length > MaxKeywordLength)
            {
                continue;
            }

            if (!seen.Add(keyword))
            {
                continue;
            }

            result.Add(keyword);
            if (result.Count == MaxKeywords)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>First keyword contained in <paramref name="plainText"/> (case-insensitive), or null.</summary>
    public static string? Match(IReadOnlyList<string> keywords, string? plainText)
    {
        if (keywords.Count == 0 || string.IsNullOrWhiteSpace(plainText))
        {
            return null;
        }

        foreach (var keyword in keywords)
        {
            if (plainText.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return keyword;
            }
        }

        return null;
    }
}
```

- [ ] **Step 5: 运行测试确认通过**

Run: `dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --filter "FullyQualifiedName~ChatNotificationKeywords" --nologo`
Expected: PASS —— 9 个用例全部通过。

- [ ] **Step 6: 提交（需用户明确批准；未批准则跳过）**

```powershell
git add -- "SolarWin/Helpers/ChatNotificationKeywords.cs" "SolarWin.Tests/ChatNotificationKeywordsTests.cs" "SolarWin.Tests/SolarWin.Tests.csproj"
git diff --cached --name-only
git commit -m "feat: add chat notification keyword parsing and matching"
```

`SolarWin.Tests.csproj` 已带未提交改动，提交前必须按 Global Constraints 复核并向用户确认。

---

### Task 2: 勿扰时段

**Files:**
- Create: `SolarWin/Helpers/ChatQuietHours.cs`
- Test: `SolarWin.Tests/ChatQuietHoursTests.cs`
- Modify: `SolarWin.Tests/SolarWin.Tests.csproj`（同一 ItemGroup 追加一行）

**Interfaces:**
- Consumes: 无。
- Produces:
  - `public readonly record struct ChatQuietHours(bool Enabled, TimeSpan Start, TimeSpan End)`（命名空间 `SolarWin.Helpers`）
  - `public bool IsActive(TimeSpan localTimeOfDay)`

- [ ] **Step 1: 写失败的测试**

创建 `SolarWin.Tests/ChatQuietHoursTests.cs`：

```csharp
using SolarWin.Helpers;

namespace SolarWin.Tests;

public sealed class ChatQuietHoursTests
{
    private static ChatQuietHours Window(int startHour, int startMinute, int endHour, int endMinute, bool enabled = true)
        => new(enabled, new TimeSpan(startHour, startMinute, 0), new TimeSpan(endHour, endMinute, 0));

    private static TimeSpan At(int hour, int minute) => new(hour, minute, 0);

    [Fact]
    public void DisabledWindowIsNeverActive()
    {
        var window = Window(23, 0, 8, 0, enabled: false);

        Assert.False(window.IsActive(At(23, 30)));
        Assert.False(window.IsActive(At(3, 0)));
        Assert.False(window.IsActive(At(12, 0)));
    }

    [Fact]
    public void SameDayWindowIsActiveFromStartUntilBeforeEnd()
    {
        var window = Window(9, 0, 18, 0);

        Assert.True(window.IsActive(At(9, 0)));    // 边界：等于开始算在时段内
        Assert.True(window.IsActive(At(17, 59)));
        Assert.False(window.IsActive(At(18, 0)));  // 边界：等于结束不算
        Assert.False(window.IsActive(At(8, 59)));
    }

    [Fact]
    public void OvernightWindowCoversEveningAndEarlyMorning()
    {
        var window = Window(23, 0, 8, 0);

        Assert.True(window.IsActive(At(23, 0)));
        Assert.True(window.IsActive(At(23, 59)));
        Assert.True(window.IsActive(At(0, 0)));
        Assert.True(window.IsActive(At(7, 59)));
        Assert.False(window.IsActive(At(8, 0)));
        Assert.False(window.IsActive(At(22, 59)));
    }

    [Fact]
    public void EqualStartAndEndMeansAllDay()
    {
        var window = Window(0, 0, 0, 0);

        Assert.True(window.IsActive(At(0, 0)));
        Assert.True(window.IsActive(At(12, 34)));
        Assert.True(window.IsActive(At(23, 59)));
    }
}
```

- [ ] **Step 2: 把源文件链接进测试工程**

在 `SolarWin.Tests/SolarWin.Tests.csproj` 第一个链接 ItemGroup 的末尾（该组的 `</ItemGroup>` 之前）追加一行：

```xml
    <Compile Include="..\SolarWin\Helpers\ChatQuietHours.cs" Link="Helpers\ChatQuietHours.cs" />
```

- [ ] **Step 3: 运行测试确认失败**

Run: `dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --filter "FullyQualifiedName~ChatQuietHours" --nologo`
Expected: FAIL —— 编译错误 `CS0246: 未能找到类型或命名空间名“ChatQuietHours”`。

- [ ] **Step 4: 写最小实现**

创建 `SolarWin/Helpers/ChatQuietHours.cs`：

```csharp
namespace SolarWin.Helpers;

/// <summary>
/// Daily quiet-hours window for chat popups, evaluated against the local time of day.
/// Equal start and end means all day; start later than end crosses midnight.
/// </summary>
public readonly record struct ChatQuietHours(bool Enabled, TimeSpan Start, TimeSpan End)
{
    public bool IsActive(TimeSpan localTimeOfDay)
    {
        if (!Enabled)
        {
            return false;
        }

        if (Start == End)
        {
            return true;
        }

        return Start < End
            ? localTimeOfDay >= Start && localTimeOfDay < End
            : localTimeOfDay >= Start || localTimeOfDay < End;
    }
}
```

- [ ] **Step 5: 运行测试确认通过**

Run: `dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --filter "FullyQualifiedName~ChatQuietHours" --nologo`
Expected: PASS —— 4 个用例全部通过。

- [ ] **Step 6: 提交（需用户明确批准；未批准则跳过）**

```powershell
git add -- "SolarWin/Helpers/ChatQuietHours.cs" "SolarWin.Tests/ChatQuietHoursTests.cs" "SolarWin.Tests/SolarWin.Tests.csproj"
git diff --cached --name-only
git commit -m "feat: add daily quiet hours window"
```

---

### Task 3: 判定器

**Files:**
- Create: `SolarWin/Helpers/ChatNotificationPolicy.cs`
- Test: `SolarWin.Tests/ChatNotificationPolicyTests.cs`
- Modify: `SolarWin.Tests/SolarWin.Tests.csproj`（同一 ItemGroup 追加一行）

**Interfaces:**
- Consumes: `ChatNotificationKeywords.Parse/Match`（Task 1）、`ChatQuietHours.IsActive`（Task 2）、`SolarWin.Models.ChatMemberNotify`（已链接在测试工程里）。
- Produces（命名空间 `SolarWin.Helpers`）：
  - `public enum ChatNotificationSuppressReason { GlobalOff, ViewingRoom, QuietHours, RoomMuted, MentionsOnly }`
  - `public sealed record ChatNotificationRequest(bool GlobalEnabled, bool IsViewingRoom, ChatMemberNotify? RoomNotify, bool IsMentioningMe, bool IsEncrypted, string? PlainText, IReadOnlyList<string> Keywords, ChatQuietHours QuietHours, TimeSpan LocalTimeOfDay)`
  - `public readonly record struct ChatNotificationDecision(bool ShouldShow, ChatNotificationSuppressReason? Reason, string? MatchedKeyword)`
  - `public static class ChatNotificationPolicy { public static ChatNotificationDecision Evaluate(ChatNotificationRequest request); }`

- [ ] **Step 1: 写失败的测试**

创建 `SolarWin.Tests/ChatNotificationPolicyTests.cs`：

```csharp
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Tests;

public sealed class ChatNotificationPolicyTests
{
    private static readonly IReadOnlyList<string> NoKeywords = [];
    private static readonly ChatQuietHours NoQuietHours = new(false, new TimeSpan(23, 0, 0), new TimeSpan(8, 0, 0));
    private static readonly TimeSpan Noon = new(12, 0, 0);

    private static ChatNotificationRequest Request(
        bool globalEnabled = true,
        bool isViewingRoom = false,
        ChatMemberNotify? roomNotify = ChatMemberNotify.All,
        bool isMentioningMe = false,
        bool isEncrypted = false,
        string? plainText = "普通消息",
        IReadOnlyList<string>? keywords = null,
        ChatQuietHours? quietHours = null,
        TimeSpan? localTimeOfDay = null)
        => new(
            globalEnabled,
            isViewingRoom,
            roomNotify,
            isMentioningMe,
            isEncrypted,
            plainText,
            keywords ?? NoKeywords,
            quietHours ?? NoQuietHours,
            localTimeOfDay ?? Noon);

    [Fact]
    public void GlobalSwitchOffSuppressesEverythingIncludingKeywords()
    {
        var decision = ChatNotificationPolicy.Evaluate(Request(
            globalEnabled: false,
            keywords: new[] { "紧急" },
            plainText: "紧急情况"));

        Assert.False(decision.ShouldShow);
        Assert.Equal(ChatNotificationSuppressReason.GlobalOff, decision.Reason);
        Assert.Null(decision.MatchedKeyword);
    }

    [Fact]
    public void ViewingRoomSuppressesEvenOnKeywordHit()
    {
        var decision = ChatNotificationPolicy.Evaluate(Request(
            isViewingRoom: true,
            keywords: new[] { "紧急" },
            plainText: "紧急情况"));

        Assert.False(decision.ShouldShow);
        Assert.Equal(ChatNotificationSuppressReason.ViewingRoom, decision.Reason);
    }

    [Fact]
    public void KeywordHitBeatsQuietHoursAndMutedRoom()
    {
        var decision = ChatNotificationPolicy.Evaluate(Request(
            roomNotify: ChatMemberNotify.None,
            keywords: new[] { "紧急" },
            plainText: "这里有个紧急问题",
            quietHours: new ChatQuietHours(true, new TimeSpan(9, 0, 0), new TimeSpan(18, 0, 0)),
            localTimeOfDay: new TimeSpan(12, 0, 0)));

        Assert.True(decision.ShouldShow);
        Assert.Null(decision.Reason);
        Assert.Equal("紧急", decision.MatchedKeyword);
    }

    [Fact]
    public void KeywordMatchIsCaseInsensitiveAndEncryptedMessagesNeverMatch()
    {
        var hit = ChatNotificationPolicy.Evaluate(Request(
            roomNotify: ChatMemberNotify.None,
            keywords: new[] { "Deploy" },
            plainText: "please deploy now"));

        Assert.True(hit.ShouldShow);
        Assert.Equal("Deploy", hit.MatchedKeyword);

        var encrypted = ChatNotificationPolicy.Evaluate(Request(
            roomNotify: ChatMemberNotify.None,
            keywords: new[] { "Deploy" },
            isEncrypted: true,
            plainText: "please deploy now"));

        Assert.False(encrypted.ShouldShow);
        Assert.Equal(ChatNotificationSuppressReason.RoomMuted, encrypted.Reason);
        Assert.Null(encrypted.MatchedKeyword);
    }

    [Fact]
    public void QuietHoursSuppressWhenNoKeywordHit()
    {
        var decision = ChatNotificationPolicy.Evaluate(Request(
            quietHours: new ChatQuietHours(true, new TimeSpan(23, 0, 0), new TimeSpan(8, 0, 0)),
            localTimeOfDay: new TimeSpan(2, 0, 0)));

        Assert.False(decision.ShouldShow);
        Assert.Equal(ChatNotificationSuppressReason.QuietHours, decision.Reason);
    }

    [Fact]
    public void MutedRoomSuppressesWhenNoKeywordHit()
    {
        var decision = ChatNotificationPolicy.Evaluate(Request(roomNotify: ChatMemberNotify.None));

        Assert.False(decision.ShouldShow);
        Assert.Equal(ChatNotificationSuppressReason.RoomMuted, decision.Reason);
    }

    [Fact]
    public void MentionsOnlyRoomShowsOnlyWhenMentioningMe()
    {
        var mentioned = ChatNotificationPolicy.Evaluate(Request(
            roomNotify: ChatMemberNotify.Mentions,
            isMentioningMe: true));

        Assert.True(mentioned.ShouldShow);
        Assert.Null(mentioned.MatchedKeyword);

        var notMentioned = ChatNotificationPolicy.Evaluate(Request(
            roomNotify: ChatMemberNotify.Mentions,
            isMentioningMe: false));

        Assert.False(notMentioned.ShouldShow);
        Assert.Equal(ChatNotificationSuppressReason.MentionsOnly, notMentioned.Reason);
    }

    [Fact]
    public void AllAndUnknownRoomLevelsShow()
    {
        var all = ChatNotificationPolicy.Evaluate(Request(roomNotify: ChatMemberNotify.All));
        Assert.True(all.ShouldShow);
        Assert.Null(all.Reason);

        var unknown = ChatNotificationPolicy.Evaluate(Request(roomNotify: null));
        Assert.True(unknown.ShouldShow);
        Assert.Null(unknown.Reason);
    }
}
```

- [ ] **Step 2: 把源文件链接进测试工程**

在 `SolarWin.Tests/SolarWin.Tests.csproj` 第一个链接 ItemGroup 的末尾（该组的 `</ItemGroup>` 之前）追加一行：

```xml
    <Compile Include="..\SolarWin\Helpers\ChatNotificationPolicy.cs" Link="Helpers\ChatNotificationPolicy.cs" />
```

- [ ] **Step 3: 运行测试确认失败**

Run: `dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --filter "FullyQualifiedName~ChatNotificationPolicy" --nologo`
Expected: FAIL —— 编译错误 `CS0246: 未能找到类型或命名空间名“ChatNotificationPolicy”`。

- [ ] **Step 4: 写最小实现**

创建 `SolarWin/Helpers/ChatNotificationPolicy.cs`：

```csharp
using SolarWin.Models;

namespace SolarWin.Helpers;

/// <summary>Why a chat popup was suppressed (first matching rule wins).</summary>
public enum ChatNotificationSuppressReason
{
    GlobalOff,
    ViewingRoom,
    QuietHours,
    RoomMuted,
    MentionsOnly,
}

/// <summary>Immutable snapshot of everything the popup decision depends on.</summary>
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
    string? MatchedKeyword)
{
    public static ChatNotificationDecision Show(string? matchedKeyword = null) => new(true, null, matchedKeyword);

    public static ChatNotificationDecision Suppress(ChatNotificationSuppressReason reason) => new(false, reason, null);
}

/// <summary>
/// Pure decision for chat message popups. Order: global switch → viewing this room →
/// keyword hit (beats quiet hours and room mute) → quiet hours → room level.
/// </summary>
public static class ChatNotificationPolicy
{
    public static ChatNotificationDecision Evaluate(ChatNotificationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!request.GlobalEnabled)
        {
            return ChatNotificationDecision.Suppress(ChatNotificationSuppressReason.GlobalOff);
        }

        if (request.IsViewingRoom)
        {
            return ChatNotificationDecision.Suppress(ChatNotificationSuppressReason.ViewingRoom);
        }

        if (!request.IsEncrypted)
        {
            var keyword = ChatNotificationKeywords.Match(request.Keywords, request.PlainText);
            if (keyword is not null)
            {
                return ChatNotificationDecision.Show(keyword);
            }
        }

        if (request.QuietHours.IsActive(request.LocalTimeOfDay))
        {
            return ChatNotificationDecision.Suppress(ChatNotificationSuppressReason.QuietHours);
        }

        switch (request.RoomNotify)
        {
            case ChatMemberNotify.None:
                return ChatNotificationDecision.Suppress(ChatNotificationSuppressReason.RoomMuted);
            case ChatMemberNotify.Mentions when !request.IsMentioningMe:
                return ChatNotificationDecision.Suppress(ChatNotificationSuppressReason.MentionsOnly);
            default:
                return ChatNotificationDecision.Show();
        }
    }
}
```

- [ ] **Step 5: 运行测试确认通过**

Run: `dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --filter "FullyQualifiedName~ChatNotificationPolicy" --nologo`
Expected: PASS —— 8 个用例全部通过。

- [ ] **Step 6: 提交（需用户明确批准；未批准则跳过）**

```powershell
git add -- "SolarWin/Helpers/ChatNotificationPolicy.cs" "SolarWin.Tests/ChatNotificationPolicyTests.cs" "SolarWin.Tests/SolarWin.Tests.csproj"
git diff --cached --name-only
git commit -m "feat: add chat notification tier decision policy"
```

---

### Task 4: 会话级别解析器

**Files:**
- Create: `SolarWin/Helpers/ChatRoomNotifyLevelResolver.cs`
- Test: `SolarWin.Tests/ChatRoomNotifyLevelResolverTests.cs`
- Modify: `SolarWin.Tests/SolarWin.Tests.csproj`（同一 ItemGroup 追加一行）

**Interfaces:**
- Consumes: `SolarWin.Models.ChatMemberTransmissionObject`、`SolarWin.Models.SnChatMember`、`SolarWin.Models.ChatMemberNotify`（均已链接在测试工程里）。
- Produces（命名空间 `SolarWin.Helpers`）：
  - `public readonly record struct ChatRoomMembership(ChatMemberNotify Notify, Guid MemberId)`
  - `public static class ChatRoomNotifyLevelResolver { public static ChatRoomMembership? Resolve(Guid accountId, IEnumerable<ChatMemberTransmissionObject>? payloadMembers, IEnumerable<ChatMemberTransmissionObject>? cachedRoomMembers, IEnumerable<SnChatMember>? cachedMembers); }`

- [ ] **Step 1: 写失败的测试**

创建 `SolarWin.Tests/ChatRoomNotifyLevelResolverTests.cs`：

```csharp
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Tests;

public sealed class ChatRoomNotifyLevelResolverTests
{
    private static readonly Guid Me = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid MyMemberId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid OtherMemberId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static ChatMemberTransmissionObject Projection(Guid accountId, Guid memberId, ChatMemberNotify notify)
        => new() { AccountId = accountId, Id = memberId, Notify = notify };

    private static SnChatMember Member(Guid accountId, Guid memberId, ChatMemberNotify notify)
        => new() { AccountId = accountId, Id = memberId, Notify = notify };

    [Fact]
    public void PayloadMembersWinOverCachedSources()
    {
        var resolved = ChatRoomNotifyLevelResolver.Resolve(
            Me,
            new[] { Projection(Me, MyMemberId, ChatMemberNotify.None) },
            new[] { Projection(Me, MyMemberId, ChatMemberNotify.All) },
            new[] { Member(Me, MyMemberId, ChatMemberNotify.Mentions) });

        Assert.NotNull(resolved);
        Assert.Equal(ChatMemberNotify.None, resolved!.Value.Notify);
        Assert.Equal(MyMemberId, resolved.Value.MemberId);
    }

    [Fact]
    public void CachedRoomMembersUsedWhenPayloadHasNoEntry()
    {
        var resolved = ChatRoomNotifyLevelResolver.Resolve(
            Me,
            new[] { Projection(Other, OtherMemberId, ChatMemberNotify.None) },
            new[] { Projection(Other, OtherMemberId, ChatMemberNotify.None), Projection(Me, MyMemberId, ChatMemberNotify.Mentions) },
            null);

        Assert.NotNull(resolved);
        Assert.Equal(ChatMemberNotify.Mentions, resolved!.Value.Notify);
        Assert.Equal(MyMemberId, resolved.Value.MemberId);
    }

    [Fact]
    public void CachedMemberListUsedLastAndCarriesMemberId()
    {
        var resolved = ChatRoomNotifyLevelResolver.Resolve(
            Me,
            null,
            null,
            new[] { Member(Other, OtherMemberId, ChatMemberNotify.All), Member(Me, MyMemberId, ChatMemberNotify.None) });

        Assert.NotNull(resolved);
        Assert.Equal(ChatMemberNotify.None, resolved!.Value.Notify);
        Assert.Equal(MyMemberId, resolved.Value.MemberId);
    }

    [Fact]
    public void ReturnsNullWhenMyRecordIsMissing()
    {
        Assert.Null(ChatRoomNotifyLevelResolver.Resolve(
            Me,
            null,
            new[] { Projection(Other, OtherMemberId, ChatMemberNotify.All) },
            new[] { Member(Other, OtherMemberId, ChatMemberNotify.All) }));
    }

    [Fact]
    public void ReturnsNullWhenAccountIdIsEmpty()
    {
        Assert.Null(ChatRoomNotifyLevelResolver.Resolve(
            Guid.Empty,
            new[] { Projection(Me, MyMemberId, ChatMemberNotify.All) },
            null,
            null));
    }
}
```

- [ ] **Step 2: 把源文件链接进测试工程**

在 `SolarWin.Tests/SolarWin.Tests.csproj` 第一个链接 ItemGroup 的末尾（该组的 `</ItemGroup>` 之前）追加一行：

```xml
    <Compile Include="..\SolarWin\Helpers\ChatRoomNotifyLevelResolver.cs" Link="Helpers\ChatRoomNotifyLevelResolver.cs" />
```

- [ ] **Step 3: 运行测试确认失败**

Run: `dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --filter "FullyQualifiedName~ChatRoomNotifyLevelResolver" --nologo`
Expected: FAIL —— 编译错误 `CS0246: 未能找到类型或命名空间名“ChatRoomNotifyLevelResolver”`。

- [ ] **Step 4: 写最小实现**

创建 `SolarWin/Helpers/ChatRoomNotifyLevelResolver.cs`：

```csharp
using SolarWin.Models;

namespace SolarWin.Helpers;

/// <summary>My membership in one chat room: server notify level + my member id.</summary>
public readonly record struct ChatRoomMembership(ChatMemberNotify Notify, Guid MemberId);

/// <summary>
/// Finds my member record for a room from the sources available on the notification path:
/// WS payload room members → cached room list members → cached per-room member list.
/// The level lives on the member record (rooms have no notify field).
/// </summary>
public static class ChatRoomNotifyLevelResolver
{
    public static ChatRoomMembership? Resolve(
        Guid accountId,
        IEnumerable<ChatMemberTransmissionObject>? payloadMembers,
        IEnumerable<ChatMemberTransmissionObject>? cachedRoomMembers,
        IEnumerable<SnChatMember>? cachedMembers)
    {
        if (accountId == Guid.Empty)
        {
            return null;
        }

        var projection = FindProjection(payloadMembers, accountId)
                         ?? FindProjection(cachedRoomMembers, accountId);
        if (projection is not null)
        {
            return new ChatRoomMembership(projection.Notify, projection.Id);
        }

        if (cachedMembers is null)
        {
            return null;
        }

        foreach (var member in cachedMembers)
        {
            if (member.AccountId == accountId)
            {
                return new ChatRoomMembership(member.Notify, member.Id);
            }
        }

        return null;
    }

    private static ChatMemberTransmissionObject? FindProjection(
        IEnumerable<ChatMemberTransmissionObject>? members,
        Guid accountId)
    {
        if (members is null)
        {
            return null;
        }

        foreach (var member in members)
        {
            if (member.AccountId == accountId)
            {
                return member;
            }
        }

        return null;
    }
}
```

- [ ] **Step 5: 运行测试确认通过**

Run: `dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --filter "FullyQualifiedName~ChatRoomNotifyLevelResolver" --nologo`
Expected: PASS —— 5 个用例全部通过。

- [ ] **Step 6: 提交（需用户明确批准；未批准则跳过）**

```powershell
git add -- "SolarWin/Helpers/ChatRoomNotifyLevelResolver.cs" "SolarWin.Tests/ChatRoomNotifyLevelResolverTests.cs" "SolarWin.Tests/SolarWin.Tests.csproj"
git diff --cached --name-only
git commit -m "feat: add per-room notify level resolver"
```

---

### Task 5: 级别存储与 DI 注册

**Files:**
- Create: `SolarWin/Services/IChatRoomNotifyLevelStore.cs`
- Create: `SolarWin/Services/ChatRoomNotifyLevelStore.cs`
- Test: `SolarWin.Tests/ChatRoomNotifyLevelStoreTests.cs`
- Modify: `SolarWin.Tests/SolarWin.Tests.csproj`（同一 ItemGroup 追加两行）
- Modify: `SolarWin/Services/ServiceCollectionExtensions.cs`（在 `services.AddSingleton<IChatMessageNotifier, ChatMessageNotifier>();` 之后追加一行）

**Interfaces:**
- Consumes: `ChatRoomMembership`（Task 4）、`SolarWin.Models.ChatMemberNotify`。
- Produces（命名空间 `SolarWin.Services`）：
  - `public interface IChatRoomNotifyLevelStore { bool TryGet(Guid roomId, out ChatRoomMembership membership); void Set(Guid roomId, ChatRoomMembership membership); void SetNotify(Guid roomId, ChatMemberNotify notify); void Clear(); }`
  - `public sealed class ChatRoomNotifyLevelStore : IChatRoomNotifyLevelStore`

- [ ] **Step 1: 写失败的测试**

创建 `SolarWin.Tests/ChatRoomNotifyLevelStoreTests.cs`：

```csharp
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class ChatRoomNotifyLevelStoreTests
{
    private static readonly Guid RoomId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid MemberId = Guid.Parse("66666666-6666-6666-6666-666666666666");

    [Fact]
    public void SetThenTryGetReturnsStoredMembership()
    {
        var store = new ChatRoomNotifyLevelStore();
        store.Set(RoomId, new ChatRoomMembership(ChatMemberNotify.Mentions, MemberId));

        Assert.True(store.TryGet(RoomId, out var membership));
        Assert.Equal(ChatMemberNotify.Mentions, membership.Notify);
        Assert.Equal(MemberId, membership.MemberId);
    }

    [Fact]
    public void UnknownRoomReturnsFalse()
    {
        var store = new ChatRoomNotifyLevelStore();

        Assert.False(store.TryGet(RoomId, out _));
    }

    [Fact]
    public void SetNotifyKeepsMemberIdAndIgnoresUnknownRoom()
    {
        var store = new ChatRoomNotifyLevelStore();
        store.Set(RoomId, new ChatRoomMembership(ChatMemberNotify.All, MemberId));

        store.SetNotify(RoomId, ChatMemberNotify.None);

        Assert.True(store.TryGet(RoomId, out var updated));
        Assert.Equal(ChatMemberNotify.None, updated.Notify);
        Assert.Equal(MemberId, updated.MemberId);

        var unknown = Guid.NewGuid();
        store.SetNotify(unknown, ChatMemberNotify.None);
        Assert.False(store.TryGet(unknown, out _));
    }

    [Fact]
    public void ClearDropsEverythingAndEmptyRoomIdIsIgnored()
    {
        var store = new ChatRoomNotifyLevelStore();
        store.Set(RoomId, new ChatRoomMembership(ChatMemberNotify.All, MemberId));
        store.Set(Guid.Empty, new ChatRoomMembership(ChatMemberNotify.None, MemberId));

        store.Clear();

        Assert.False(store.TryGet(RoomId, out _));
        Assert.False(store.TryGet(Guid.Empty, out _));
    }

    [Fact]
    public void ConcurrentWritesAndReadsDoNotThrow()
    {
        var store = new ChatRoomNotifyLevelStore();

        Parallel.For(0, 500, i =>
        {
            var roomId = Guid.NewGuid();
            store.Set(roomId, new ChatRoomMembership(ChatMemberNotify.Mentions, MemberId));
            store.TryGet(roomId, out _);
            store.SetNotify(roomId, ChatMemberNotify.None);
        });

        store.Clear();
        Assert.False(store.TryGet(RoomId, out _));
    }
}
```

- [ ] **Step 2: 把两个源文件链接进测试工程**

在 `SolarWin.Tests/SolarWin.Tests.csproj` 第一个链接 ItemGroup 的末尾（该组的 `</ItemGroup>` 之前）追加两行：

```xml
    <Compile Include="..\SolarWin\Services\IChatRoomNotifyLevelStore.cs" Link="Services\IChatRoomNotifyLevelStore.cs" />
    <Compile Include="..\SolarWin\Services\ChatRoomNotifyLevelStore.cs" Link="Services\ChatRoomNotifyLevelStore.cs" />
```

- [ ] **Step 3: 运行测试确认失败**

Run: `dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --filter "FullyQualifiedName~ChatRoomNotifyLevelStore" --nologo`
Expected: FAIL —— 编译错误 `CS0246: 未能找到类型或命名空间名“ChatRoomNotifyLevelStore”`。

- [ ] **Step 4: 写最小实现**

创建 `SolarWin/Services/IChatRoomNotifyLevelStore.cs`：

```csharp
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Services;

/// <summary>
/// Session-scoped cache of my per-room notify level. The server stays the source of truth;
/// this only avoids re-resolving on every incoming message.
/// </summary>
public interface IChatRoomNotifyLevelStore
{
    bool TryGet(Guid roomId, out ChatRoomMembership membership);

    void Set(Guid roomId, ChatRoomMembership membership);

    /// <summary>Update only the level, keeping the known member id. No-op when the room is unknown.</summary>
    void SetNotify(Guid roomId, ChatMemberNotify notify);

    void Clear();
}
```

创建 `SolarWin/Services/ChatRoomNotifyLevelStore.cs`：

```csharp
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Services;

public sealed class ChatRoomNotifyLevelStore : IChatRoomNotifyLevelStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ChatRoomMembership> _byRoom = [];

    public bool TryGet(Guid roomId, out ChatRoomMembership membership)
    {
        lock (_gate)
        {
            return _byRoom.TryGetValue(roomId, out membership);
        }
    }

    public void Set(Guid roomId, ChatRoomMembership membership)
    {
        if (roomId == Guid.Empty)
        {
            return;
        }

        lock (_gate)
        {
            _byRoom[roomId] = membership;
        }
    }

    public void SetNotify(Guid roomId, ChatMemberNotify notify)
    {
        lock (_gate)
        {
            if (_byRoom.TryGetValue(roomId, out var existing))
            {
                _byRoom[roomId] = existing with { Notify = notify };
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _byRoom.Clear();
        }
    }
}
```

- [ ] **Step 5: 运行测试确认通过**

Run: `dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --filter "FullyQualifiedName~ChatRoomNotifyLevelStore" --nologo`
Expected: PASS —— 5 个用例全部通过。

- [ ] **Step 6: 注册到 DI**

在 `SolarWin/Services/ServiceCollectionExtensions.cs` 里，把下面这行

```csharp
        services.AddSingleton<IChatMessageNotifier, ChatMessageNotifier>();
```

改成（在其后追加一行）：

```csharp
        services.AddSingleton<IChatMessageNotifier, ChatMessageNotifier>();
        services.AddSingleton<IChatRoomNotifyLevelStore, ChatRoomNotifyLevelStore>();
```

- [ ] **Step 7: 提交（需用户明确批准；未批准则跳过）**

```powershell
git add -- "SolarWin/Services/IChatRoomNotifyLevelStore.cs" "SolarWin/Services/ChatRoomNotifyLevelStore.cs" "SolarWin.Tests/ChatRoomNotifyLevelStoreTests.cs" "SolarWin.Tests/SolarWin.Tests.csproj" "SolarWin/Services/ServiceCollectionExtensions.cs"
git diff --cached --name-only
git commit -m "feat: add per-room notify level store"
```

`SolarWin.Tests.csproj` 与 `ServiceCollectionExtensions.cs` 都带未提交改动，提交前必须复核并向用户确认。

---

### Task 6: 设置键与通知器接入

**Files:**
- Modify: `SolarWin/Helpers/AppSettings.cs`（文件末尾追加四个属性 + 两个私有辅助方法）
- Modify: `SolarWin/Services/ChatMessageNotifier.cs`（构造依赖、`OnAuthChanged`、`OnPacket`、新增三个私有方法）

**Interfaces:**
- Consumes: `ChatNotificationKeywords.Parse/Match`（Task 1）、`ChatQuietHours`（Task 2）、`ChatNotificationPolicy.Evaluate` + `ChatNotificationRequest` + `ChatNotificationDecision`（Task 3）、`ChatRoomNotifyLevelResolver.Resolve` + `ChatRoomMembership`（Task 4）、`IChatRoomNotifyLevelStore`（Task 5）。
- Produces（`AppSettings` 新增）：
  - `public static bool ChatQuietHoursEnabled { get; set; }`
  - `public static TimeSpan ChatQuietHoursStart { get; set; }`（默认 23:00）
  - `public static TimeSpan ChatQuietHoursEnd { get; set; }`（默认 08:00）
  - `public static string ChatNotificationKeywordsText { get; set; }`
  - 存储键：`ChatQuietHoursEnabled`、`ChatQuietHoursStart`、`ChatQuietHoursEnd`、`ChatNotificationKeywords`

> 属性名故意带 `Text` 后缀：同命名空间里已有静态类 `ChatNotificationKeywords`，属性若同名会在阅读和后续改动中遮蔽类型名。存储键名不变。

- [ ] **Step 1: 加四个设置键**

在 `SolarWin/Helpers/AppSettings.cs` 的最后一个属性之后、类的右花括号之前追加（文件顶部已有 `namespace SolarWin.Helpers;`，无需新 using）：

```csharp
    // —— Chat notification tiers (quiet hours + keywords) ——
    private const string ChatQuietHoursEnabledKey = "ChatQuietHoursEnabled";
    private const string ChatQuietHoursStartKey = "ChatQuietHoursStart";
    private const string ChatQuietHoursEndKey = "ChatQuietHoursEnd";
    private const string ChatNotificationKeywordsKey = "ChatNotificationKeywords";

    /// <summary>Daily quiet hours for chat popups (default off).</summary>
    public static bool ChatQuietHoursEnabled
    {
        get => SettingsStore.GetString(ChatQuietHoursEnabledKey) == "1";
        set => SettingsStore.SetString(ChatQuietHoursEnabledKey, value ? "1" : "0");
    }

    /// <summary>Quiet hours start as local time of day. Invalid stored values fall back to 23:00.</summary>
    public static TimeSpan ChatQuietHoursStart
    {
        get => ParseClock(SettingsStore.GetString(ChatQuietHoursStartKey), new TimeSpan(23, 0, 0));
        set => SettingsStore.SetString(ChatQuietHoursStartKey, FormatClock(value));
    }

    /// <summary>Quiet hours end as local time of day. Invalid stored values fall back to 08:00.</summary>
    public static TimeSpan ChatQuietHoursEnd
    {
        get => ParseClock(SettingsStore.GetString(ChatQuietHoursEndKey), new TimeSpan(8, 0, 0));
        set => SettingsStore.SetString(ChatQuietHoursEndKey, FormatClock(value));
    }

    /// <summary>Raw multi-line keyword list (one keyword per line).</summary>
    public static string ChatNotificationKeywordsText
    {
        get => SettingsStore.GetString(ChatNotificationKeywordsKey) ?? string.Empty;
        set => SettingsStore.SetString(ChatNotificationKeywordsKey, value ?? string.Empty);
    }

    private static TimeSpan ParseClock(string? raw, TimeSpan fallback)
    {
        if (raw is { Length: 5 }
            && raw[2] == ':'
            && int.TryParse(raw[..2], out var hours)
            && int.TryParse(raw[3..], out var minutes)
            && hours is >= 0 and <= 23
            && minutes is >= 0 and <= 59)
        {
            return new TimeSpan(hours, minutes, 0);
        }

        return fallback;
    }

    private static string FormatClock(TimeSpan value)
        => $"{Math.Clamp(value.Hours, 0, 23):00}:{Math.Clamp(value.Minutes, 0, 59):00}";
```

- [ ] **Step 2: 通知器加依赖与状态**

在 `SolarWin/Services/ChatMessageNotifier.cs` 里，把字段区

```csharp
    private readonly IChatWebSocketService _ws;
    private readonly IAuthService _auth;
    private readonly ISystemNotificationService _system;
    private readonly ITrayService _tray;
    private readonly IToastService _inAppToast;

    private readonly object _sync = new();
    private readonly HashSet<Guid> _notifiedMessageIds = [];
    private readonly Queue<Guid> _notifiedOrder = new();
```

改成

```csharp
    private readonly IChatWebSocketService _ws;
    private readonly IAuthService _auth;
    private readonly ISystemNotificationService _system;
    private readonly ITrayService _tray;
    private readonly IToastService _inAppToast;
    private readonly IChatDataCache _cache;
    private readonly ISolarApiClient _api;
    private readonly IChatRoomNotifyLevelStore _notifyLevels;

    private readonly object _sync = new();
    private readonly HashSet<Guid> _notifiedMessageIds = [];
    private readonly Queue<Guid> _notifiedOrder = new();
    private readonly HashSet<Guid> _backfillAttempted = [];
```

并把构造函数

```csharp
    public ChatMessageNotifier(
        IChatWebSocketService ws,
        IAuthService auth,
        ISystemNotificationService system,
        ITrayService tray,
        IToastService inAppToast)
    {
        _ws = ws;
        _auth = auth;
        _system = system;
        _tray = tray;
        _inAppToast = inAppToast;
    }
```

改成

```csharp
    public ChatMessageNotifier(
        IChatWebSocketService ws,
        IAuthService auth,
        ISystemNotificationService system,
        ITrayService tray,
        IToastService inAppToast,
        IChatDataCache cache,
        ISolarApiClient api,
        IChatRoomNotifyLevelStore notifyLevels)
    {
        _ws = ws;
        _auth = auth;
        _system = system;
        _tray = tray;
        _inAppToast = inAppToast;
        _cache = cache;
        _api = api;
        _notifyLevels = notifyLevels;
    }
```

- [ ] **Step 3: 账号切换时清空级别存储**

把 `OnAuthChanged` 里的

```csharp
        lock (_sync)
        {
            // New session → allow fresh ids; drop old account noise.
            _notifiedMessageIds.Clear();
            _notifiedOrder.Clear();
        }
```

改成

```csharp
        lock (_sync)
        {
            // New session → allow fresh ids; drop old account noise.
            _notifiedMessageIds.Clear();
            _notifiedOrder.Clear();
            _backfillAttempted.Clear();
        }

        _notifyLevels.Clear();
```

- [ ] **Step 4: 用判定替换全局开关与前台判断**

把 `OnPacket` 里从「去重之后」到「标题/正文之前」的这段

```csharp
        if (!AppSettings.ChatMessageNotifications)
        {
            return;
        }

        var roomId = msg.ChatRoomId;
        // Viewing this conversation in the foreground → no OS/in-app popup.
        if (ActiveRoomId is { } active && active != Guid.Empty && roomId == active && IsWindowForeground())
        {
            return;
        }

        var senderName = msg.Sender?.Nick
```

改成

```csharp
        var roomId = msg.ChatRoomId;
        var isViewingRoom = ActiveRoomId is { } active && active != Guid.Empty
                            && roomId == active && IsWindowForeground();

        ChatNotificationDecision decision;
        try
        {
            decision = Evaluate(msg, roomId, isViewingRoom);
        }
        catch
        {
            // 判定链路异常：宁可不弹，也不能影响 WS 收包。
            return;
        }

        if (!decision.ShouldShow)
        {
            return;
        }

        var senderName = msg.Sender?.Nick
```

- [ ] **Step 5: 关键词命中时给标题加前缀**

把 `OnPacket` 里生成标题的这段

```csharp
        var roomName = msg.ChatRoom?.Name;
        var title = string.IsNullOrWhiteSpace(roomName)
            ? senderName
            : $"{senderName} · {roomName}";
```

改成

```csharp
        var roomName = msg.ChatRoom?.Name;
        var title = string.IsNullOrWhiteSpace(roomName)
            ? senderName
            : $"{senderName} · {roomName}";
        if (decision.MatchedKeyword is { } matchedKeyword)
        {
            title = $"【关键词】{title}";
        }
```

- [ ] **Step 6: 新增三个私有方法**

在 `TryMarkNotified` 方法之前插入：

```csharp
    private ChatNotificationDecision Evaluate(SnChatMessage msg, Guid roomId, bool isViewingRoom)
    {
        var membership = ResolveMembership(msg, roomId);
        var keywords = ChatNotificationKeywords.Parse(AppSettings.ChatNotificationKeywordsText);

        return ChatNotificationPolicy.Evaluate(new ChatNotificationRequest(
            GlobalEnabled: AppSettings.ChatMessageNotifications,
            IsViewingRoom: isViewingRoom,
            RoomNotify: membership?.Notify,
            IsMentioningMe: IsMentioningMe(msg, membership),
            IsEncrypted: msg.IsEncrypted,
            PlainText: msg.Content,
            Keywords: keywords,
            QuietHours: new ChatQuietHours(
                AppSettings.ChatQuietHoursEnabled,
                AppSettings.ChatQuietHoursStart,
                AppSettings.ChatQuietHoursEnd),
            LocalTimeOfDay: DateTimeOffset.Now.TimeOfDay));
    }

    /// <summary>
    /// Store hit wins (never re-resolve over a value the detail page just wrote);
    /// otherwise resolve from payload + caches and remember it. Unknown level → null (treated as All)
    /// plus one background backfill per room per session.
    /// </summary>
    private ChatRoomMembership? ResolveMembership(SnChatMessage msg, Guid roomId)
    {
        if (roomId == Guid.Empty)
        {
            return null;
        }

        if (_notifyLevels.TryGet(roomId, out var cached))
        {
            return cached;
        }

        SnChatRoom? cachedRoom = null;
        if (_cache.TryGetRooms(out var rooms))
        {
            foreach (var room in rooms)
            {
                if (room.Id == roomId)
                {
                    cachedRoom = room;
                    break;
                }
            }
        }

        IReadOnlyList<SnChatMember>? cachedMembers = null;
        if (_cache.TryGetRoomMembers(roomId, out var members, out _))
        {
            cachedMembers = members;
        }

        ChatRoomMembership? resolved;
        try
        {
            resolved = ChatRoomNotifyLevelResolver.Resolve(
                _auth.CurrentAccount?.Id ?? Guid.Empty,
                msg.ChatRoom?.Members,
                cachedRoom?.Members,
                cachedMembers);
        }
        catch
        {
            resolved = null;
        }

        if (resolved is { } value)
        {
            _notifyLevels.Set(roomId, value);
            return value;
        }

        _ = BackfillNotifyLevelAsync(roomId);
        return null;
    }

    /// <summary>
    /// members_mentioned semantics are unverified (member id vs account id), so accept either.
    /// </summary>
    private bool IsMentioningMe(SnChatMessage msg, ChatRoomMembership? membership)
    {
        if (msg.MembersMentioned is not { Count: > 0 } mentioned)
        {
            return false;
        }

        var accountId = _auth.CurrentAccount?.Id ?? Guid.Empty;
        var memberId = membership?.MemberId ?? Guid.Empty;

        foreach (var id in mentioned)
        {
            if (id == Guid.Empty)
            {
                continue;
            }

            if ((memberId != Guid.Empty && id == memberId)
                || (accountId != Guid.Empty && id == accountId))
            {
                return true;
            }
        }

        return false;
    }

    private async Task BackfillNotifyLevelAsync(Guid roomId)
    {
        lock (_sync)
        {
            if (!_backfillAttempted.Add(roomId))
            {
                return;
            }
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var me = await _api.GetMyChatMembershipAsync(roomId, cts.Token).ConfigureAwait(false);
            if (me is null)
            {
                return;
            }

            _notifyLevels.Set(roomId, new ChatRoomMembership(me.Notify, me.Id));
        }
        catch
        {
            // 补齐失败静默忽略：本次会话该房间不再重试，级别按未知（= 全部）处理。
        }
    }
```

- [ ] **Step 7: 构建确认无错误**

Run: `dotnet build SolarWin\SolarWin.csproj -p:Platform=ARM64 -p:RuntimeIdentifier=win-arm64 -c Debug --nologo -v m`
Expected: 0 错误（`MlsClientService.cs` 里既有的 2 个警告与本次改动无关）。

- [ ] **Step 8: 跑全量测试确认无回归**

Run: `dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --nologo`
Expected: 全部通过（原有 585 项 + Task 1–5 新增用例），无失败。

- [ ] **Step 9: 提交（需用户明确批准；未批准则跳过）**

```powershell
git add -- "SolarWin/Helpers/AppSettings.cs" "SolarWin/Services/ChatMessageNotifier.cs"
git diff --cached --name-only
git commit -m "feat: apply notification tiers in chat message notifier"
```

`AppSettings.cs` 带未提交改动（AI 功能），提交前必须复核并向用户确认。

---

### Task 7: 聊天详情页写入级别存储

**Files:**
- Modify: `SolarWin/ViewModels/ChatDetailViewModel.cs`（字段区、构造函数、`LoadRoomMetaAsync` 约 1816–1837 行、`CycleNotifyAsync` 约 1988–2021 行）

**Interfaces:**
- Consumes: `IChatRoomNotifyLevelStore`（Task 5）、`ChatRoomMembership`（Task 4）、`SolarWin.Models.ChatMemberNotify`。
- Produces: 构造函数新增末尾参数 `IChatRoomNotifyLevelStore notifyLevels`；新增私有字段 `private Guid _myMemberId;`

- [ ] **Step 1: 加字段与构造参数**

把字段区里的

```csharp
    private readonly ChatViewModel _chatList;
```

改成

```csharp
    private readonly ChatViewModel _chatList;
    private readonly IChatRoomNotifyLevelStore _notifyLevels;
```

并在 `private readonly Dictionary<Guid, string> _typingNames = [];` 之后追加

```csharp
    /// <summary>My member id in the current room (from the last /members/me load).</summary>
    private Guid _myMemberId;
```

把构造函数签名与赋值

```csharp
        DysonFileImageLoader imageLoader,
        ChatViewModel chatList)
    {
```

改成

```csharp
        DysonFileImageLoader imageLoader,
        ChatViewModel chatList,
        IChatRoomNotifyLevelStore notifyLevels)
    {
```

并在

```csharp
        _chatList = chatList;
```

之后追加

```csharp
        _notifyLevels = notifyLevels;
```

- [ ] **Step 2: 加载 `me` 后写入存储**

把 `LoadRoomMetaAsync` 里的

```csharp
            var me = await _api.GetMyChatMembershipAsync(roomId, cancellationToken).ConfigureAwait(false);
            if (IsStaleLoad(generation, roomId, cancellationToken))
            {
                return;
            }

            var notify = me.Notify switch
```

改成

```csharp
            var me = await _api.GetMyChatMembershipAsync(roomId, cancellationToken).ConfigureAwait(false);
            if (IsStaleLoad(generation, roomId, cancellationToken))
            {
                return;
            }

            _myMemberId = me.Id;
            _notifyLevels.Set(roomId, new ChatRoomMembership(me.Notify, me.Id));

            var notify = me.Notify switch
```

- [ ] **Step 3: 切换级别成功后写入存储**

把 `CycleNotifyAsync` 里的

```csharp
            await _api.UpdateMyChatNotifyAsync(RoomId, new ChatMemberNotifyRequest
            {
                NotifyLevel = next,
            }).ConfigureAwait(true);

            NotifyModeText = next switch
```

改成

```csharp
            await _api.UpdateMyChatNotifyAsync(RoomId, new ChatMemberNotifyRequest
            {
                NotifyLevel = next,
            }).ConfigureAwait(true);

            var nextLevel = (ChatMemberNotify)next;
            if (_myMemberId != Guid.Empty)
            {
                _notifyLevels.Set(RoomId, new ChatRoomMembership(nextLevel, _myMemberId));
            }
            else
            {
                _notifyLevels.SetNotify(RoomId, nextLevel);
            }

            NotifyModeText = next switch
```

- [ ] **Step 4: 构建确认无错误**

Run: `dotnet build SolarWin\SolarWin.csproj -p:Platform=ARM64 -p:RuntimeIdentifier=win-arm64 -c Debug --nologo -v m`
Expected: 0 错误（`ChatDetailViewModel` 只通过 DI 构造，仓库里没有手工 `new ChatDetailViewModel(...)`）。

- [ ] **Step 5: 提交（需用户明确批准；未批准则跳过）**

```powershell
git add -- "SolarWin/ViewModels/ChatDetailViewModel.cs"
git diff --cached --name-only
git commit -m "feat: keep notifier level store in sync from chat detail page"
```

---

### Task 8: 设置页「通知分级」卡片

**Files:**
- Modify: `SolarWin/ViewModels/SettingsViewModel.cs`（构造函数约 103–105 行、属性区约 199–202 行、`On...Changed` 区约 382–384 行）
- Modify: `SolarWin/Views/SettingsPage.xaml`（「桌面与系统」卡片的 `</Border>` 之后，约第 435 行）

**Interfaces:**
- Consumes: `AppSettings.ChatQuietHoursEnabled/ChatQuietHoursStart/ChatQuietHoursEnd/ChatNotificationKeywordsText`（Task 6）。
- Produces（`SettingsViewModel` 新增可绑定属性）：
  - `public bool QuietHoursEnabled { get; set; }`
  - `public TimeSpan QuietHoursStart { get; set; }`
  - `public TimeSpan QuietHoursEnd { get; set; }`
  - `public string NotificationKeywordsText { get; set; }`

- [ ] **Step 1: ViewModel 加属性与初始化**

在 `SettingsViewModel` 的属性区，把

```csharp
    [ObservableProperty]
    public partial bool ChatMessageNotifications { get; set; }
```

改成

```csharp
    [ObservableProperty]
    public partial bool ChatMessageNotifications { get; set; }

    [ObservableProperty]
    public partial bool QuietHoursEnabled { get; set; }

    [ObservableProperty]
    public partial TimeSpan QuietHoursStart { get; set; }

    [ObservableProperty]
    public partial TimeSpan QuietHoursEnd { get; set; }

    [ObservableProperty]
    public partial string NotificationKeywordsText { get; set; } = string.Empty;
```

在构造函数里，把

```csharp
        ChatMessageNotifications = AppSettings.ChatMessageNotifications;
```

改成

```csharp
        ChatMessageNotifications = AppSettings.ChatMessageNotifications;
        QuietHoursEnabled = AppSettings.ChatQuietHoursEnabled;
        QuietHoursStart = AppSettings.ChatQuietHoursStart;
        QuietHoursEnd = AppSettings.ChatQuietHoursEnd;
        NotificationKeywordsText = AppSettings.ChatNotificationKeywordsText;
```

- [ ] **Step 2: ViewModel 写回设置**

把

```csharp
    partial void OnChatMessageNotificationsChanged(bool value) => AppSettings.ChatMessageNotifications = value;
```

改成

```csharp
    partial void OnChatMessageNotificationsChanged(bool value) => AppSettings.ChatMessageNotifications = value;

    partial void OnQuietHoursEnabledChanged(bool value) => AppSettings.ChatQuietHoursEnabled = value;

    partial void OnQuietHoursStartChanged(TimeSpan value) => AppSettings.ChatQuietHoursStart = value;

    partial void OnQuietHoursEndChanged(TimeSpan value) => AppSettings.ChatQuietHoursEnd = value;

    partial void OnNotificationKeywordsTextChanged(string value) => AppSettings.ChatNotificationKeywordsText = value;
```

- [ ] **Step 3: 插入卡片 XAML**

在 `SolarWin/Views/SettingsPage.xaml` 里，「桌面与系统」卡片结尾的 `</Border>`（第 435 行）之后、其外层 `</StackPanel>`（第 436 行）之前插入。用 `edit` 时把 `</Border>` 与下一行 `</StackPanel>` 一起作为 `old_string`，避免把外层 `</StackPanel>` 合并掉：

```xml
                    </Border>

                    <!-- Chat notification tiers (quiet hours + keywords) -->
                    <Border Style="{StaticResource SettingsCardStyle}">
                        <StackPanel Spacing="14">
                            <StackPanel Orientation="Horizontal" Spacing="8">
                                <FontIcon Glyph="&#xEA8F;" Style="{StaticResource SettingsIconStyle}" />
                                <TextBlock Style="{StaticResource SettingsSectionTitleStyle}" Text="通知分级" />
                            </StackPanel>

                            <Grid ColumnSpacing="16">
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width="*" />
                                    <ColumnDefinition Width="Auto" />
                                </Grid.ColumnDefinitions>
                                <StackPanel VerticalAlignment="Center" Spacing="2">
                                    <TextBlock FontWeight="SemiBold" Text="勿扰时段" />
                                    <TextBlock Style="{StaticResource SettingsDescriptionStyle}" Text="每天固定时段内不弹聊天消息提醒" />
                                </StackPanel>
                                <ToggleSwitch
                                    Grid.Column="1"
                                    MinWidth="0"
                                    Margin="0,0,-12,0"
                                    HorizontalAlignment="Right"
                                    VerticalAlignment="Center"
                                    IsOn="{x:Bind ViewModel.QuietHoursEnabled, Mode=TwoWay}"
                                    OffContent=""
                                    OnContent="" />
                            </Grid>

                            <Grid ColumnSpacing="16">
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width="*" />
                                    <ColumnDefinition Width="Auto" />
                                    <ColumnDefinition Width="Auto" />
                                </Grid.ColumnDefinitions>
                                <StackPanel VerticalAlignment="Center" Spacing="2">
                                    <TextBlock FontWeight="SemiBold" Text="时段" />
                                    <TextBlock Style="{StaticResource SettingsDescriptionStyle}" Text="开始与结束相同 = 全天勿扰；开始晚于结束 = 跨零点" />
                                </StackPanel>
                                <TimePicker
                                    Grid.Column="1"
                                    MinWidth="120"
                                    VerticalAlignment="Center"
                                    MinuteIncrement="5"
                                    Time="{x:Bind ViewModel.QuietHoursStart, Mode=TwoWay}" />
                                <TimePicker
                                    Grid.Column="2"
                                    MinWidth="120"
                                    VerticalAlignment="Center"
                                    MinuteIncrement="5"
                                    Time="{x:Bind ViewModel.QuietHoursEnd, Mode=TwoWay}" />
                            </Grid>

                            <Rectangle Style="{StaticResource SettingsDividerStyle}" />

                            <StackPanel Spacing="6">
                                <TextBlock FontWeight="SemiBold" Text="关键词提醒" />
                                <TextBox
                                    Height="96"
                                    AcceptsReturn="True"
                                    PlaceholderText="每行一个关键词"
                                    Text="{x:Bind ViewModel.NotificationKeywordsText, Mode=TwoWay, UpdateSourceTrigger=LostFocus}"
                                    TextWrapping="Wrap" />
                                <TextBlock Style="{StaticResource SettingsDescriptionStyle}" Text="关键词每行一个，忽略大小写；命中时优先于勿扰与会话静音；加密消息不参与匹配" />
                                <TextBlock Style="{StaticResource SettingsDescriptionStyle}" Text="按会话静音：打开会话 → 菜单 → 通知：全部/仅提及/关闭（与账号云端同步）" />
                            </StackPanel>
                        </StackPanel>
                    </Border>
```

插入后该处结构应为：`</Border>`（桌面与系统卡片）→ 新卡片 `<Border>…</Border>` → `</StackPanel>` → `</Grid>`。

- [ ] **Step 4: 构建确认 XAML 编译通过**

Run: `dotnet build SolarWin\SolarWin.csproj -p:Platform=ARM64 -p:RuntimeIdentifier=win-arm64 -c Debug --nologo -v m`
Expected: 0 错误。若 XAML 编译器以退出码 1 且无任何输出失败，先检查是否误用了 Global Constraints 里列出的渐变写法（本卡片不含渐变）。

- [ ] **Step 5: 提交（需用户明确批准；未批准则跳过）**

```powershell
git add -- "SolarWin/ViewModels/SettingsViewModel.cs" "SolarWin/Views/SettingsPage.xaml"
git diff --cached --name-only
git commit -m "feat: add notification tier settings card"
```

`SettingsPage.xaml` 带未提交改动，提交前必须复核并向用户确认。

---

### Task 9: 全量回归与手工验证

**Files:**
- 无代码改动；本任务只做验证。

**Interfaces:**
- Consumes: Task 1–8 的全部产物。
- Produces: 验证结论（通过 / 失败项与原因）。

- [ ] **Step 1: 全量测试**

Run: `dotnet test SolarWin.Tests\SolarWin.Tests.csproj -p:Platform=AnyCPU --nologo`
Expected: 全部通过，无失败、无跳过新增。

- [ ] **Step 2: 应用构建**

Run: `dotnet build SolarWin\SolarWin.csproj -p:Platform=ARM64 -p:RuntimeIdentifier=win-arm64 -c Debug --nologo -v m`
Expected: 0 错误。

- [ ] **Step 3: 手工验证四个场景**

启动应用（ARM64 Debug 产物），逐项确认：

1. **跨零点勿扰**：设置 → 外观与常规 → 通知分级，打开勿扰，设开始 23:00、结束 08:00；让另一个账号在 23:30 发消息 → 不弹；在 09:00 发消息 → 弹。
2. **关键词压过静音**：把某会话设为「通知：关闭」，在关键词框里加一个词，让对方发一条包含该词的明文消息 → 弹，标题带 `【关键词】`；发一条不含该词的消息 → 不弹。
3. **已静音会话不弹**：会话设为「通知：关闭」，无关键词命中 → 不弹。
4. **仅提及**：会话设为「通知：仅提及」，对方发普通消息 → 不弹；发一条提及我的消息 → 弹。

- [ ] **Step 4: 回归确认**

确认既有行为未变：自己发的消息不弹；同一条消息 id 只弹一次；窗口在前台且正在看该会话时不弹；仍只有一个呈现面（托盘 / 系统 toast / 应用内横幅不叠加）；全局开关关闭时一条都不弹（含关键词命中）。

- [ ] **Step 5: 记录验证结论**

把四个场景与回归项的实际结果（通过 / 未验证 / 失败及原因）写进最终回复；未验证的项要明确说明未验证，不要写成通过。
