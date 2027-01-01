using System.Text.Json;
using System.Text.Json.Serialization;

namespace SolarWin.Services;

/// <summary>
/// Self-contained snake_case JSON options (supporting both Base64 strings and Rust serde byte arrays)
/// used by <see cref="MlsNativeEngine"/> so the standalone <c>SolarWin.Mls.Native</c> NuGet package
/// has zero external dependencies beyond the .NET base class library.
/// </summary>
internal static class MlsNativeJsonOptions
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        };
        options.Converters.Add(new MlsFlexibleByteArrayConverter());
        return options;
    }

    private sealed class MlsFlexibleByteArrayConverter : JsonConverter<byte[]?>
    {
        public override byte[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.Null:
                    return null;
                case JsonTokenType.String:
                {
                    if (!reader.HasValueSequence && reader.ValueSpan.IsEmpty)
                    {
                        return null;
                    }

                    if (reader.TryGetBytesFromBase64(out var fastBytes))
                    {
                        return fastBytes.Length == 0 ? null : fastBytes;
                    }

                    var s = reader.GetString();
                    if (string.IsNullOrWhiteSpace(s))
                    {
                        return null;
                    }

                    try
                    {
                        return Convert.FromBase64String(s);
                    }
                    catch
                    {
                        return null;
                    }
                }
                case JsonTokenType.StartArray:
                {
                    var list = new List<byte>();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType == JsonTokenType.Number && reader.TryGetByte(out var b))
                        {
                            list.Add(b);
                        }
                    }

                    return list.Count == 0 ? null : list.ToArray();
                }
                default:
                    reader.Skip();
                    return null;
            }
        }

        public override void Write(Utf8JsonWriter writer, byte[]? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteBase64StringValue(value);
            }
        }
    }
}
