using System.Text.Json;

namespace SolarWin.Helpers;

internal static class MediaAspectRatio
{
    // Reserve a stable box before the image is downloaded. Unusual panoramas and
    // long screenshots still fit inside it with Stretch.Uniform.
    public static double Resolve(int? width, int? height, Dictionary<string, JsonElement>? meta, double fallback)
    {
        static int Read(Dictionary<string, JsonElement>? values, string key)
        {
            if (values is null || !values.TryGetValue(key, out var value)) return 0;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
            return value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number) ? number : 0;
        }

        var w = width.GetValueOrDefault();
        var h = height.GetValueOrDefault();
        if (w <= 0 || h <= 0)
        {
            w = Read(meta, "width");
            h = Read(meta, "height");
        }
        return w > 0 && h > 0 ? Math.Clamp((double)w / h, 0.5, 3.0) : fallback;
    }
}
