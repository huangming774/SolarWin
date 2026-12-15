using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace SolarWin.Helpers;

/// <summary>
/// Shared <see cref="JsonSerializerOptions"/> for Solar Network API payloads (snake_case).
/// Includes flexible Instant / Guid / enum converters used by Messager & Passport,
/// backed by source-generated metadata (<see cref="SolarJsonContext"/>) for hot-path DTOs.
/// </summary>
public static class JsonDefaults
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
            // Prefer skipping bad nested properties when possible (STJ still fails on wrong root type).
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
            TypeInfoResolver = JsonTypeInfoResolver.Combine(
                SolarJsonContext.Default,
                new DefaultJsonTypeInfoResolver()),
        };

        options.Converters.Add(new FlexibleDateTimeOffsetConverter());
        options.Converters.Add(new FlexibleBoolConverter());
        options.Converters.Add(new FlexibleInt32Converter());
        options.Converters.Add(new FlexibleGuidConverter());
        options.Converters.Add(new FlexibleNullableGuidConverter());
        options.Converters.Add(new FlexibleByteArrayConverter());
        options.Converters.Add(new FlexibleEnumConverterFactory());

        return options;
    }
}
