namespace SolarWin.Helpers;

/// <summary>
/// Privacy gate for exposing local chat history to the AI endpoint.
/// Nothing is read from the local database and no tools are sent unless both flags allow it.
/// </summary>
public static class AiLocalChatPolicy
{
    public static bool CanExposeLocalChat(bool enabled, bool authenticated) => enabled && authenticated;

    /// <summary>One-line status shown permanently on the AI page.</summary>
    public static string DescribeStatus(bool enabled, bool authenticated)
    {
        if (!enabled)
        {
            return "本地聊天记录访问已关闭：AI 不会读取本机聊天记录，也不会收到检索工具。";
        }

        if (!authenticated)
        {
            return "未登录：登录后才能让 AI 检索本机聊天记录。";
        }

        return "本地聊天记录访问已开启：AI 可按需只读检索本机会话（未解密的消息不会发送）。";
    }
}

/// <summary>A local conversation the model may refer to by name or id.</summary>
public sealed record AiRoomRef(Guid RoomId, string Name);

/// <summary>
/// Turns a model-supplied reference (room name or room id) into a known room id.
/// Unknown ids are rejected instead of being queried, so a hallucinated id can never hit the database.
/// </summary>
public static class AiRoomResolver
{
    public static bool TryResolve(
        string? reference,
        IReadOnlyList<AiRoomRef> rooms,
        out Guid roomId,
        out string? error)
    {
        roomId = Guid.Empty;

        if (string.IsNullOrWhiteSpace(reference))
        {
            error = "缺少会话参数：请提供会话名称或会话 ID。";
            return false;
        }

        var trimmed = reference.Trim();

        if (Guid.TryParse(trimmed, out var parsedId))
        {
            foreach (var room in rooms)
            {
                if (room.RoomId == parsedId)
                {
                    roomId = room.RoomId;
                    error = null;
                    return true;
                }
            }

            error = $"未找到 ID 为 {trimmed} 的会话。{DescribeAvailable(rooms)}";
            return false;
        }

        var matches = rooms
            .Where(room => string.Equals(room.Name?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 1)
        {
            roomId = matches[0].RoomId;
            error = null;
            return true;
        }

        if (matches.Count > 1)
        {
            var candidates = string.Join("、", matches.Select(room => $"{room.Name}（{room.RoomId}）"));
            error = $"会话名「{trimmed}」对应多个会话，请改用会话 ID。候选：{candidates}";
            return false;
        }

        error = $"未找到名为「{trimmed}」的会话。{DescribeAvailable(rooms)}";
        return false;
    }

    private static string DescribeAvailable(IReadOnlyList<AiRoomRef> rooms)
    {
        var names = rooms
            .Where(room => !string.IsNullOrWhiteSpace(room.Name))
            .Select(room => room.Name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return names.Count == 0 ? "本机没有可用会话。" : $"可用会话：{string.Join("、", names)}";
    }
}
