namespace SolarWin.Helpers;

/// <summary>
/// Pure DPI-aware decode width bucketing and higher-resolution cache-reuse helpers.
/// Keeps cache keys quantized to standard tiers so minor layout variations share
/// GPU surfaces instead of fragmenting VRAM.
/// </summary>
internal static class ImageDecodePolicy
{
    /// <summary>Canonical ascending decode-width tiers (pixels).</summary>
    internal static readonly int[] StandardBuckets = [96, 160, 256, 480, 640, 960, 1440];

    /// <summary>
    /// Resolves an optimal quantized decode width from the caller's upper-bound
    /// <paramref name="requestedDecodeWidth"/>, the control's layout width in DIPs,
    /// and the current monitor <paramref name="rasterizationScale"/>.
    /// </summary>
    internal static int ResolveDecodeWidth(
        int requestedDecodeWidth,
        double layoutWidthDip,
        double rasterizationScale)
    {
        if (requestedDecodeWidth <= 0)
        {
            return 0;
        }

        if (!double.IsFinite(layoutWidthDip) || layoutWidthDip <= 0
            || !double.IsFinite(rasterizationScale) || rasterizationScale <= 0)
        {
            return SnapToBucket(requestedDecodeWidth, requestedDecodeWidth);
        }

        var scale = Math.Clamp(rasterizationScale, 1.0, 4.0);

        var physicalPixels = (int)Math.Ceiling(layoutWidthDip * scale);
        var minBucket = Math.Min(requestedDecodeWidth, StandardBuckets[0]);
        var effective = Math.Min(requestedDecodeWidth, Math.Max(minBucket, physicalPixels));
        return SnapToBucket(effective, requestedDecodeWidth);
    }

    // BGRA8, including portrait screenshots. Limit both allocation size and texture dimensions.
    internal const int MaxSide = 8192;
    internal const int MaxPixels = 4 * 1024 * 1024;

    internal static (uint Width, uint Height) Fit(uint width, uint height, int requestedWidth)
    {
        if (width == 0 || height == 0) throw new InvalidDataException("Empty image.");
        var scale = Math.Min(1d, Math.Max(1, requestedWidth) / (double)width);
        scale = Math.Min(scale, MaxSide / (double)Math.Max(width, height));
        if (width * (double)height * scale * scale > MaxPixels)
            scale = Math.Sqrt(MaxPixels / (width * (double)height));

        var w = Math.Clamp((uint)Math.Round(width * scale), 1u, (uint)MaxSide);
        var h = Math.Clamp((uint)Math.Round(height * scale), 1u, (uint)MaxSide);
        // Rounding either axis up must not exceed the pixel budget.
        if ((long)w * h > MaxPixels)
        {
            if (w >= h) w = MaxPixels / h;
            else h = MaxPixels / w;
        }
        return (w, h);
    }

    internal static int SnapToBucket(int width)
    {
        for (var i = 0; i < StandardBuckets.Length; i++)
        {
            if (width <= StandardBuckets[i])
            {
                return StandardBuckets[i];
            }
        }

        return width;
    }

    internal static int SnapToBucket(int width, int maxWidth)
        => Math.Min(maxWidth, SnapToBucket(width));

    /// <summary>
    /// Returns true only when the newly resolved decode bucket strictly exceeds
    /// the currently active bucket, preventing churn on minor layout jitter or shrinking.
    /// </summary>
    internal static bool ShouldUpgradeDecodeBucket(int currentEffectiveWidth, int candidateEffectiveWidth)
        => currentEffectiveWidth > 0 && candidateEffectiveWidth > currentEffectiveWidth;

    /// <summary>
    /// Enumerates candidate cache tiers to probe: exact <paramref name="requestedWidth"/> first,
    /// followed by higher standard tiers so an already-decoded larger GPU surface can be reused
    /// immediately without a redundant download or decode pass.
    /// </summary>
    internal static void GetLookupTiers(int requestedWidth, Span<int> destination, out int count)
    {
        count = 0;
        if (requestedWidth <= 0 || destination.IsEmpty)
        {
            return;
        }

        destination[count++] = requestedWidth;
        for (var i = 0; i < StandardBuckets.Length && count < destination.Length; i++)
        {
            var bucket = StandardBuckets[i];
            if (bucket > requestedWidth)
            {
                destination[count++] = bucket;
            }
        }
    }
}
