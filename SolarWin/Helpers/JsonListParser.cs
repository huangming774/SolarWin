using System.Text.Json;

namespace SolarWin.Helpers;

/// <summary>
/// Parse API list payloads that may be a bare array or wrapped object
/// (Solian web: data / items / rooms for /messager/chat).
/// Supports streaming UTF-8 <see cref="Stream"/> and <see cref="ReadOnlyMemory{T}"/> overloads
/// to avoid allocating large intermediate UTF-16 response strings.
/// </summary>
public static class JsonListParser
{
    private static readonly string[] ListEnvelopeProperties =
    [
        "data", "items", "rooms", "results", "content", "files", "messages",
        "notifications", "posts", "events",
    ];

    public static List<T> ParseList<T>(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        using var doc = JsonDocument.Parse(json);
        return ParseListFromRoot<T>(doc.RootElement);
    }

    public static List<T> ParseList<T>(ReadOnlyMemory<byte> utf8Json)
    {
        if (IsBlankUtf8(utf8Json.Span))
        {
            return [];
        }

        using var doc = JsonDocument.Parse(utf8Json);
        return ParseListFromRoot<T>(doc.RootElement);
    }

    public static async Task<List<T>> ParseListAsync<T>(
        Stream utf8Json,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(utf8Json);
        if (utf8Json.CanSeek && utf8Json.Length == 0)
        {
            return [];
        }

        try
        {
            using var doc = await JsonDocument.ParseAsync(utf8Json, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return ParseListFromRoot<T>(doc.RootElement);
        }
        catch (JsonException) when (utf8Json.CanSeek && utf8Json.Position == 0)
        {
            return [];
        }
    }

    public static List<T> ParseList<T>(JsonElement root)
        => ParseListFromRoot<T>(root);

    private static List<T> ParseListFromRoot<T>(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            // Lenient: one bad item must not drop the whole sticker/pack list.
            return DeserializeArrayLenient<T>(root);
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            for (var i = 0; i < ListEnvelopeProperties.Length; i++)
            {
                if (root.TryGetProperty(ListEnvelopeProperties[i], out var arr)
                    && arr.ValueKind == JsonValueKind.Array)
                {
                    return DeserializeArrayLenient<T>(arr);
                }
            }

            throw new JsonException("Expected an array or a supported list envelope; the object does not contain a recognized array property.");
        }

        if (root.ValueKind == JsonValueKind.Null) return [];
        throw new JsonException("Expected a list payload.");
    }

    /// <summary>
    /// Fast single-pass array deserialization with per-element lenient fallback so one bad item
    /// never drops the whole list while healthy payloads pay only a single serializer entry.
    /// </summary>
    public static List<T> DeserializeArrayLenient<T>(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var count = array.GetArrayLength();
        if (count == 0)
        {
            return [];
        }

        try
        {
            var fast = array.Deserialize<List<T>>(JsonDefaults.Options);
            if (fast is not null)
            {
                fast.RemoveAll(static item => item is null);
                return fast;
            }
        }
        catch (JsonException)
        {
            // Fall through to per-element lenient path.
        }
        catch (NotSupportedException)
        {
            // Fall through to per-element lenient path.
        }

        var list = new List<T>(count);
        foreach (var el in array.EnumerateArray())
        {
            try
            {
                var item = el.Deserialize<T>(JsonDefaults.Options);
                if (item is not null)
                {
                    list.Add(item);
                }
            }
            catch (JsonException)
            {
                // skip broken element
            }
            catch (NotSupportedException)
            {
                // converter / cycle issues — skip rather than empty the whole feed
            }
        }

        return list;
    }

    public static Dictionary<string, TValue> ParseStringKeyDictionary<TValue>(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new JsonException("Expected a non-empty summary response.");
        }

        using var doc = JsonDocument.Parse(json);
        return ParseStringKeyDictionaryFromRoot<TValue>(doc.RootElement);
    }

    public static Dictionary<string, TValue> ParseStringKeyDictionary<TValue>(ReadOnlyMemory<byte> utf8Json)
    {
        if (IsBlankUtf8(utf8Json.Span))
        {
            throw new JsonException("Expected a non-empty summary response.");
        }

        using var doc = JsonDocument.Parse(utf8Json);
        return ParseStringKeyDictionaryFromRoot<TValue>(doc.RootElement);
    }

    private static Dictionary<string, TValue> ParseStringKeyDictionaryFromRoot<TValue>(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Expected a summary object.");
        }

        // Some deployments wrap summary: { "data": { "uuid": {...} } }
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            root = data;
        }
        else if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
        {
            root = items;
        }

        var map = new Dictionary<string, TValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in root.EnumerateObject())
        {
            var value = prop.Value.Deserialize<TValue>(JsonDefaults.Options);
            if (value is null) throw new JsonException("A summary entry was empty.");
            map[prop.Name] = value;
        }

        return map;
    }

    private static bool IsBlankUtf8(ReadOnlySpan<byte> bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] > (byte)' ')
            {
                return false;
            }
        }

        return true;
    }
}
