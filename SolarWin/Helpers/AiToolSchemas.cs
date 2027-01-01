using System.Globalization;
using System.Text.Json;

namespace SolarWin.Helpers;

/// <summary>One OpenAI-style function tool offered to the model.</summary>
public sealed record AiToolDefinition(string Name, string Description, string ParametersJsonSchema);

/// <summary>
/// Reads model-supplied tool arguments defensively: the model controls this JSON,
/// so anything unexpected degrades to a fallback instead of throwing.
/// </summary>
public static class AiToolArguments
{
    private static readonly JsonElement EmptyObject = ParseEmptyObject();

    /// <summary>Parses the arguments string; blank input is an empty object, anything non-object is rejected.</summary>
    public static bool TryParseObject(string? argumentsJson, out JsonElement root)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            root = EmptyObject;
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                root = default;
                return false;
            }

            // Clone so the element stays valid after the document is disposed.
            root = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            root = default;
            return false;
        }
    }

    /// <summary>String argument, or null when missing / not a string / blank.</summary>
    public static string? GetString(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    /// <summary>Integer argument clamped into [min, max]; missing or unparsable values use the fallback.</summary>
    public static int GetInt(JsonElement root, string name, int fallback, int min, int max)
    {
        var value = fallback;

        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var element))
        {
            if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number))
            {
                value = number;
            }
            else if (element.ValueKind == JsonValueKind.String
                     && int.TryParse(
                         element.GetString(),
                         NumberStyles.Integer,
                         CultureInfo.InvariantCulture,
                         out var parsed))
            {
                value = parsed;
            }
        }

        return Math.Clamp(value, min, max);
    }

    private static JsonElement ParseEmptyObject()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }
}

/// <summary>The read-only tools the model may call. Order is the order sent to the endpoint.</summary>
public static class AiLocalChatToolCatalog
{
    public const string ListConversations = "list_conversations";
    public const string GetRecentMessages = "get_recent_messages";
    public const string SearchMessages = "search_messages";

    public static IReadOnlyList<AiToolDefinition> All { get; } = (AiToolDefinition[])
    [
        new(
            ListConversations,
            "列出本机已保存的会话（名称、类型、最后活跃时间）。不知道有哪些会话、或需要确认会话名称时先调用它。",
            """
            {
              "type": "object",
              "properties": {},
              "additionalProperties": false
            }
            """),
        new(
            GetRecentMessages,
            "读取指定会话最近的若干条消息（仅明文，未解密的消息会跳过）。会话用名称或 ID 指定，count 为 1-100。",
            """
            {
              "type": "object",
              "properties": {
                "room": { "type": "string", "description": "会话名称或会话 ID" },
                "count": { "type": "integer", "description": "消息条数，1-100，默认 30" }
              },
              "required": ["room"],
              "additionalProperties": false
            }
            """),
        new(
            SearchMessages,
            "在本机已保存的聊天记录中全文搜索关键词，返回命中的消息片段；可限定单个会话，count 为 1-50。",
            """
            {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "搜索关键词" },
                "room": { "type": "string", "description": "可选：限定会话名称或会话 ID" },
                "count": { "type": "integer", "description": "返回条数，1-50，默认 20" }
              },
              "required": ["query"],
              "additionalProperties": false
            }
            """),
    ];
}
