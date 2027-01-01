using System.Text.Json;
using SolarWin.Data;
using SolarWin.Data.Entities;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Services;

/// <summary>
/// The three read-only local chat tools offered to the model: list conversations, read recent
/// messages, search messages. Everything here reads the local SQLite cache — nothing writes,
/// and messages that could not be decrypted never leave the app (only plaintext is formatted).
/// </summary>
public sealed class AiLocalChatTools : IAiToolExecutor
{
    public const int MaxToolChars = 6000;
    public const int MaxRecentMessages = 100;
    public const int MaxSearchResults = 50;
    public const int DefaultRecentMessages = 30;
    public const int DefaultSearchResults = 20;
    public const int MaxListedRooms = 100;

    /// <summary>Room for the header line, so the transcript itself is never clipped by the cap.</summary>
    private const int HeaderReserve = 200;

    private readonly IRoomLocalStore _rooms;
    private readonly IChatLocalStore _messages;
    private readonly IChatSearchService _search;
    private readonly Func<bool> _isAllowed;
    private readonly Func<Guid?> _selfAccountId;

    public AiLocalChatTools(
        IRoomLocalStore rooms,
        IChatLocalStore messages,
        IChatSearchService search,
        Func<bool> isAllowed,
        Func<Guid?> selfAccountId)
    {
        _rooms = rooms;
        _messages = messages;
        _search = search;
        _isAllowed = isAllowed;
        _selfAccountId = selfAccountId;
    }

    public async Task<AiToolExecutionResult> ExecuteAsync(
        AiToolCall call,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);

        // Defence in depth: the caller decides whether tools may run at all, and we re-check here
        // so a closed privacy switch can never reach the local database.
        if (!_isAllowed())
        {
            return Error("本地聊天记录访问已关闭，未读取任何本地数据。", "已拒绝");
        }

        if (!AiToolArguments.TryParseObject(call.ArgumentsJson, out var args))
        {
            return Error("工具参数不是合法的 JSON 对象。", "参数错误");
        }

        return call.Name switch
        {
            AiLocalChatToolCatalog.ListConversations =>
                await ListConversationsAsync(cancellationToken).ConfigureAwait(false),
            AiLocalChatToolCatalog.GetRecentMessages =>
                await GetRecentMessagesAsync(args, cancellationToken).ConfigureAwait(false),
            AiLocalChatToolCatalog.SearchMessages =>
                await SearchMessagesAsync(args, cancellationToken).ConfigureAwait(false),
            _ => Error($"未知工具：{call.Name}", "未知工具"),
        };
    }

    private async Task<AiToolExecutionResult> ListConversationsAsync(CancellationToken cancellationToken)
    {
        var rooms = await LoadRoomsAsync(cancellationToken).ConfigureAwait(false);
        if (rooms.Count == 0)
        {
            return new AiToolExecutionResult(
                "本机没有已保存的会话。",
                IsError: false,
                ItemCount: 0,
                Summary: "没有会话");
        }

        var lines = rooms.Take(MaxListedRooms)
            .Select(room =>
            {
                var name = string.IsNullOrWhiteSpace(room.Name) ? "（未命名会话）" : room.Name.Trim();
                var type = room.Type == (int)ChatRoomType.Group ? "群聊" : "私聊";
                var lastActive = room.LastActivity.ToLocalTime().ToString("MM-dd HH:mm");
                return $"- {name}（ID: {room.RoomId}）· {type} · 最后活跃 {lastActive}";
            })
            .ToList();

        return new AiToolExecutionResult(
            Clamp($"本机共有 {rooms.Count} 个会话：\n{string.Join("\n", lines)}"),
            IsError: false,
            ItemCount: lines.Count,
            Summary: $"列出 {lines.Count} 个会话");
    }

    private async Task<AiToolExecutionResult> GetRecentMessagesAsync(
        JsonElement args,
        CancellationToken cancellationToken)
    {
        var reference = AiToolArguments.GetString(args, "room");
        if (reference is null)
        {
            return Error("缺少 room 参数：请提供会话名称或会话 ID。", "缺少参数");
        }

        var rooms = await LoadRoomsAsync(cancellationToken).ConfigureAwait(false);
        if (!AiRoomResolver.TryResolve(reference, ToRefs(rooms), out var roomId, out var resolveError))
        {
            return Error(resolveError ?? "无法解析会话。", "会话不存在");
        }

        var roomName = DisplayRoomName(rooms, roomId, reference);
        var count = AiToolArguments.GetInt(args, "count", DefaultRecentMessages, 1, MaxRecentMessages);
        var stored = await _messages.GetNewestMessagesAsync(roomId, count, cancellationToken).ConfigureAwait(false);
        var selfId = _selfAccountId();

        var block = LocalChatContextBuilder.Build(
            stored.Select(message => AiContextMessageFactory.FromMessage(message, selfId)),
            MaxToolChars - HeaderReserve);

        if (block.IncludedCount == 0)
        {
            return new AiToolExecutionResult(
                $"会话「{roomName}」最近 {count} 条消息里没有可读取的明文内容（可能尚未解密，或都是附件/系统消息）。",
                IsError: false,
                ItemCount: 0,
                Summary: $"读取「{roomName}」→ 0 条");
        }

        var header = $"会话「{roomName}」最近的消息（时间升序，共 {block.IncludedCount} 条"
                     + (block.SkippedCount > 0 ? $"，另有 {block.SkippedCount} 条无文本/未解密已跳过" : string.Empty)
                     + (block.Truncated ? "，超出长度上限已截断" : string.Empty)
                     + "）：";

        return new AiToolExecutionResult(
            Clamp(header + Environment.NewLine + block.Text),
            IsError: false,
            ItemCount: block.IncludedCount,
            Summary: $"读取「{roomName}」最近 {block.IncludedCount} 条");
    }

    private async Task<AiToolExecutionResult> SearchMessagesAsync(
        JsonElement args,
        CancellationToken cancellationToken)
    {
        var query = AiToolArguments.GetString(args, "query");
        if (query is null)
        {
            return Error("缺少 query 参数：请提供搜索关键词。", "缺少参数");
        }

        Guid? roomFilter = null;
        string? roomLabel = null;
        var reference = AiToolArguments.GetString(args, "room");
        if (reference is not null)
        {
            var rooms = await LoadRoomsAsync(cancellationToken).ConfigureAwait(false);
            if (!AiRoomResolver.TryResolve(reference, ToRefs(rooms), out var roomId, out var resolveError))
            {
                return Error(resolveError ?? "无法解析会话。", "会话不存在");
            }

            roomFilter = roomId;
            roomLabel = DisplayRoomName(rooms, roomId, reference);
        }

        var count = AiToolArguments.GetInt(args, "count", DefaultSearchResults, 1, MaxSearchResults);
        var page = await _search
            .SearchAsync(
                new ChatSearchRequest(query, new ChatSearchFilter(roomFilter, Take: count, Offset: 0)),
                cancellationToken)
            .ConfigureAwait(false);

        if (page.Rows.Count == 0)
        {
            return new AiToolExecutionResult(
                $"没有找到包含「{query}」的消息。",
                IsError: false,
                ItemCount: 0,
                Summary: $"搜索「{query}」→ 0 条");
        }

        var lines = page.Rows.Select(result =>
        {
            var row = result.Row;
            var snippet = string.Concat(result.Snippet.Select(segment => segment.Text));
            if (string.IsNullOrWhiteSpace(snippet))
            {
                snippet = row.Content ?? string.Empty;
            }

            var time = row.CreatedAt is { } created ? created.ToLocalTime().ToString("MM-dd HH:mm") : "--";
            var room = string.IsNullOrWhiteSpace(row.RoomName) ? "（未知会话）" : row.RoomName.Trim();
            var sender = string.IsNullOrWhiteSpace(row.SenderName) ? "成员" : row.SenderName.Trim();
            return $"[{time}] {room} · {sender}: {Flatten(snippet)}";
        }).ToList();

        var scope = roomLabel is null ? "全部会话" : $"会话「{roomLabel}」";
        return new AiToolExecutionResult(
            Clamp($"{scope}中搜索「{query}」命中 {lines.Count} 条：\n{string.Join("\n", lines)}"),
            IsError: false,
            ItemCount: lines.Count,
            Summary: $"搜索「{query}」");
    }

    private async Task<IReadOnlyList<ChatRoomSummaryProjection>> LoadRoomsAsync(CancellationToken cancellationToken)
        => await _rooms.GetRoomSummariesOrderedAsync(cancellationToken, _selfAccountId()).ConfigureAwait(false);

    private static IReadOnlyList<AiRoomRef> ToRefs(IReadOnlyList<ChatRoomSummaryProjection> rooms)
        => rooms.Select(room => new AiRoomRef(room.RoomId, room.Name ?? string.Empty)).ToList();

    private static string DisplayRoomName(IReadOnlyList<ChatRoomSummaryProjection> rooms, Guid roomId, string fallback)
    {
        var name = rooms.FirstOrDefault(room => room.RoomId == roomId).Name;
        return string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
    }

    private static string Clamp(string text) =>
        text.Length <= MaxToolChars ? text : text[..(MaxToolChars - 1)] + "…";

    private static string Flatten(string text) =>
        text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ').Trim();

    private static AiToolExecutionResult Error(string message, string summary) =>
        new(message, IsError: true, ItemCount: 0, Summary: summary);
}
