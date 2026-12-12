using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SkiaSharp;
using SolarWin.Models.Analytics;

namespace SolarWin.Services;

/// <summary>
/// Deterministic center-out spiral placement with measured text collision boxes
/// accelerated by SoA (Structure-of-Arrays) <see cref="Vector{T}"/> SIMD AABB checks.
/// </summary>
public sealed class WordCloudLayoutService : IWordCloudLayoutService
{
    private const float BoxPadding = 3f;

    private static readonly string[] ColorKeys =
    [
        "AccentTextFillColorPrimaryBrush",
        "SystemFillColorSuccessBrush",
        "SystemFillColorCautionBrush",
        "SystemFillColorCriticalBrush",
        "TextFillColorPrimaryBrush",
    ];

    public IReadOnlyList<WordCloudItem> Layout(
        IReadOnlyList<WordFrequencyItem> words,
        double width,
        double height,
        CancellationToken cancellationToken = default)
    {
        if (words.Count == 0 || width < 80 || height < 60) return [];

        width = Math.Clamp(width, 240, 2400);
        height = Math.Clamp(height, 160, 1400);
        var maxWeight = words.Max(static x => x.Weight);
        var minWeight = words.Min(static x => x.Weight);

        // Structure-of-Arrays (SoA) bounding boxes for SIMD batch AABB intersection checks.
        var capacity = words.Count;
        var lefts = new float[capacity];
        var tops = new float[capacity];
        var rightsPad = new float[capacity];
        var bottomsPad = new float[capacity];
        var placedCount = 0;

        var result = new List<WordCloudItem>(capacity);
        var halfWidth = width * 0.5;
        var halfHeight = height * 0.5;
        var maxX = width - 2.0;
        var maxY = height - 2.0;

        using var paint = new SKPaint { IsAntialias = true };
        using var font = new SKFont();

        foreach (var word in words.OrderByDescending(static x => x.Count).ThenBy(static x => x.Word, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalized = maxWeight <= minWeight ? 1 : (word.Weight - minWeight) / (maxWeight - minWeight);
            var fontSize = 14 + normalized * 38;
            var hash = StableHash(word.Word);
            var rotation = hash % 7 == 0 ? 90d : 0d; // roughly 14%, deterministic
            var (boxWidth, boxHeight) = Measure(word.Word, fontSize, rotation, paint, font);
            var halfBoxWidth = boxWidth * 0.5;
            var halfBoxHeight = boxHeight * 0.5;
            var baseAngle = (hash % 360) * (Math.PI / 180d);
            var found = false;
            double placedLeft = 0;
            double placedTop = 0;

            for (var step = 0; step < 2200; step++)
            {
                if ((step & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
                var angle = step * 0.37 + baseAngle;
                var radius = 1.8 * Math.Sqrt(step);
                var (sin, cos) = Math.SinCos(angle);
                var x = halfWidth + cos * radius - halfBoxWidth;
                var y = halfHeight + sin * radius - halfBoxHeight;

                if (x < 2 || y < 2 || x + boxWidth > maxX || y + boxHeight > maxY)
                {
                    continue;
                }

                var candLeft = (float)x;
                var candTop = (float)y;
                var candRightPad = (float)(x + boxWidth) + BoxPadding;
                var candBottomPad = (float)(y + boxHeight) + BoxPadding;

                if (!HasCollisionSimd(
                    candLeft,
                    candTop,
                    candRightPad,
                    candBottomPad,
                    lefts,
                    tops,
                    rightsPad,
                    bottomsPad,
                    placedCount))
                {
                    placedLeft = x;
                    placedTop = y;
                    found = true;
                    break;
                }
            }

            if (!found) continue;

            lefts[placedCount] = (float)placedLeft;
            tops[placedCount] = (float)placedTop;
            rightsPad[placedCount] = (float)(placedLeft + boxWidth) + BoxPadding;
            bottomsPad[placedCount] = (float)(placedTop + boxHeight) + BoxPadding;
            placedCount++;

            result.Add(new WordCloudItem
            {
                Word = word.Word,
                Count = word.Count,
                FontSize = fontSize,
                X = placedLeft,
                Y = placedTop,
                Rotation = rotation,
                ColorKey = ColorKeys[(int)(hash % (uint)ColorKeys.Length)],
            });
        }

        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasCollisionSimd(
        float candLeft,
        float candTop,
        float candRightPad,
        float candBottomPad,
        float[] lefts,
        float[] tops,
        float[] rightsPad,
        float[] bottomsPad,
        int count)
    {
        var i = 0;
        var vecWidth = Vector<float>.Count;

        if (Vector.IsHardwareAccelerated && count >= vecWidth)
        {
            var vCandLeft = new Vector<float>(candLeft);
            var vCandRightPad = new Vector<float>(candRightPad);
            var vCandTop = new Vector<float>(candTop);
            var vCandBottomPad = new Vector<float>(candBottomPad);
            var zero = Vector<int>.Zero;

            for (; i <= count - vecWidth; i += vecWidth)
            {
                var vRightsPad = new Vector<float>(rightsPad, i);
                var mask = Vector.LessThan(vCandLeft, vRightsPad);
                if (Vector.EqualsAll(mask, zero)) continue;

                var vLefts = new Vector<float>(lefts, i);
                mask = Vector.BitwiseAnd(mask, Vector.GreaterThan(vCandRightPad, vLefts));
                if (Vector.EqualsAll(mask, zero)) continue;

                var vBottomsPad = new Vector<float>(bottomsPad, i);
                mask = Vector.BitwiseAnd(mask, Vector.LessThan(vCandTop, vBottomsPad));
                if (Vector.EqualsAll(mask, zero)) continue;

                var vTops = new Vector<float>(tops, i);
                mask = Vector.BitwiseAnd(mask, Vector.GreaterThan(vCandBottomPad, vTops));
                if (!Vector.EqualsAll(mask, zero))
                {
                    return true;
                }
            }
        }

        for (; i < count; i++)
        {
            if (candLeft < rightsPad[i]
                && candRightPad > lefts[i]
                && candTop < bottomsPad[i]
                && candBottomPad > tops[i])
            {
                return true;
            }
        }

        return false;
    }

    private static (double Width, double Height) Measure(
        string text,
        double fontSize,
        double rotation,
        SKPaint paint,
        SKFont font)
    {
        font.Size = (float)fontSize;
        var glyphs = MemoryMarshal.Cast<char, ushort>(text.AsSpan());
        var width = Math.Max(fontSize, font.MeasureText(glyphs, paint)) + 6;
        var height = fontSize * 1.35 + 4;
        return rotation == 90 ? (height, width) : (width, height);
    }

    private static uint StableHash(string value)
    {
        const uint offset = 2166136261;
        const uint prime = 16777619;
        var hash = offset;
        foreach (var c in value)
        {
            hash ^= c;
            hash *= prime;
        }

        return hash;
    }
}
