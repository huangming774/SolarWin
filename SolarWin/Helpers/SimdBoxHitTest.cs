using System.Numerics;
using System.Runtime.CompilerServices;

namespace SolarWin.Helpers;

/// <summary>
/// Structure-of-Arrays (SoA) SIMD 2D bounding-box hit-tester.
/// Evaluates 8 (AVX2) or 16 (AVX-512) / 4 (SSE2/NEON) boxes per vector pass
/// in reverse draw order so overlapping boxes always return the topmost index.
/// </summary>
internal static class SimdBoxHitTest
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int FindTopmostContaining(
        float x,
        float y,
        ReadOnlySpan<float> lefts,
        ReadOnlySpan<float> tops,
        ReadOnlySpan<float> rights,
        ReadOnlySpan<float> bottoms,
        int count)
    {
        if (count <= 0)
        {
            return -1;
        }

        var vecWidth = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && count >= vecWidth)
        {
            var alignedEnd = count - (count % vecWidth);

            // Check unaligned topmost tail first so reverse draw order is preserved.
            for (var i = count - 1; i >= alignedEnd; i--)
            {
                if (x >= lefts[i] && x <= rights[i] && y >= tops[i] && y <= bottoms[i])
                {
                    return i;
                }
            }

            var vx = new Vector<float>(x);
            var vy = new Vector<float>(y);
            var zero = Vector<int>.Zero;

            for (var blockStart = alignedEnd - vecWidth; blockStart >= 0; blockStart -= vecWidth)
            {
                var vLefts = new Vector<float>(lefts.Slice(blockStart, vecWidth));
                var mask = Vector.GreaterThanOrEqual(vx, vLefts);
                if (Vector.EqualsAll(mask, zero)) continue;

                var vRights = new Vector<float>(rights.Slice(blockStart, vecWidth));
                mask = Vector.BitwiseAnd(mask, Vector.LessThanOrEqual(vx, vRights));
                if (Vector.EqualsAll(mask, zero)) continue;

                var vTops = new Vector<float>(tops.Slice(blockStart, vecWidth));
                mask = Vector.BitwiseAnd(mask, Vector.GreaterThanOrEqual(vy, vTops));
                if (Vector.EqualsAll(mask, zero)) continue;

                var vBottoms = new Vector<float>(bottoms.Slice(blockStart, vecWidth));
                mask = Vector.BitwiseAnd(mask, Vector.LessThanOrEqual(vy, vBottoms));
                if (Vector.EqualsAll(mask, zero)) continue;

                for (var lane = vecWidth - 1; lane >= 0; lane--)
                {
                    if (mask[lane] != 0)
                    {
                        return blockStart + lane;
                    }
                }
            }

            return -1;
        }

        for (var i = count - 1; i >= 0; i--)
        {
            if (x >= lefts[i] && x <= rights[i] && y >= tops[i] && y <= bottoms[i])
            {
                return i;
            }
        }

        return -1;
    }
}
