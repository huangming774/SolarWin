using System.Text;
using System.Text.Json;

namespace SolarWin.Helpers;

/// <summary>A complete tool call requested by the model.</summary>
public sealed record AiToolCall(string Id, string Name, string ArgumentsJson);

/// <summary>
/// One streamed chunk of a tool call. OpenAI sends the id/name once and the arguments
/// as incremental deltas, all keyed by the same index.
/// </summary>
public readonly record struct AiToolCallFragment(int Index, string? Id, string? Name, string? ArgumentsDelta);

/// <summary>Merges streamed tool-call fragments (by index) into complete calls.</summary>
public sealed class AiToolCallAccumulator
{
    private readonly Dictionary<int, Entry> _entries = [];

    public void Add(AiToolCallFragment fragment)
    {
        if (!_entries.TryGetValue(fragment.Index, out var entry))
        {
            entry = new Entry();
            _entries[fragment.Index] = entry;
        }

        if (!string.IsNullOrEmpty(fragment.Id))
        {
            entry.Id = fragment.Id;
        }

        if (!string.IsNullOrEmpty(fragment.Name))
        {
            entry.Name = fragment.Name;
        }

        if (!string.IsNullOrEmpty(fragment.ArgumentsDelta))
        {
            entry.Arguments.Append(fragment.ArgumentsDelta);
        }
    }

    /// <summary>Completed calls ordered by index; fragments that never carried a function name are dropped.</summary>
    public IReadOnlyList<AiToolCall> Complete()
    {
        var calls = new List<AiToolCall>();

        foreach (var index in _entries.Keys.OrderBy(key => key))
        {
            var entry = _entries[index];
            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                continue;
            }

            var arguments = entry.Arguments.Length == 0 ? "{}" : entry.Arguments.ToString();
            var id = string.IsNullOrWhiteSpace(entry.Id) ? $"call_{index}" : entry.Id!;
            calls.Add(new AiToolCall(id, entry.Name!, arguments));
        }

        return calls;
    }

    private sealed class Entry
    {
        public string? Id { get; set; }

        public string? Name { get; set; }

        public StringBuilder Arguments { get; } = new();
    }
}

/// <summary>Reads tool calls out of OpenAI-compatible responses (non-streaming and streaming shapes).</summary>
public static class AiToolCallParser
{
    /// <summary>Reads <c>message.tool_calls</c>; malformed shapes yield an empty list.</summary>
    public static IReadOnlyList<AiToolCall> ParseToolCalls(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var calls = new List<AiToolCall>();
        var position = 0;

        foreach (var item in element.EnumerateArray())
        {
            var index = position++;

            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("function", out var function)
                || function.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = ReadString(function, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var id = ReadString(item, "id");
            var arguments = ReadString(function, "arguments");

            calls.Add(new AiToolCall(
                string.IsNullOrWhiteSpace(id) ? $"call_{index}" : id!,
                name!,
                string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments!));
        }

        return calls;
    }

    /// <summary>Reads one <c>delta.tool_calls[i]</c> fragment; null when the shape is not a tool-call fragment.</summary>
    public static AiToolCallFragment? ParseStreamFragment(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("index", out var indexElement)
            || indexElement.ValueKind != JsonValueKind.Number
            || !indexElement.TryGetInt32(out var index))
        {
            return null;
        }

        string? name = null;
        string? arguments = null;
        if (element.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
        {
            name = ReadString(function, "name");
            arguments = ReadString(function, "arguments");
        }

        return new AiToolCallFragment(index, ReadString(element, "id"), name, arguments);
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
