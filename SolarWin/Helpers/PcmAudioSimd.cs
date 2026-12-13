using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SolarWin.Helpers;

/// <summary>
/// Hardware-vectorized (<see cref="Vector{T}"/>) PCM-16 audio utilities for realtime calls:
/// zero-allocation sidetone attenuation and normalized RMS energy metering (VAD / speaking level).
/// </summary>
internal static class PcmAudioSimd
{
    /// <summary>
    /// Attenuates signed 16-bit PCM bytes by 1/6 using fixed-point SIMD multiply-shift
    /// <c>(sample * 5461) &gt;&gt; 15</c> (<c>32768 / 6 = 5461.33</c>).
    /// </summary>
    internal static void AttenuatePcm16BySixth(ReadOnlySpan<byte> sourceBytes, Span<byte> destinationBytes)
    {
        var byteCount = Math.Min(sourceBytes.Length, destinationBytes.Length) & ~1;
        if (byteCount <= 0)
        {
            return;
        }

        var source = MemoryMarshal.Cast<byte, short>(sourceBytes[..byteCount]);
        var destination = MemoryMarshal.Cast<byte, short>(destinationBytes[..byteCount]);
        var i = 0;
        var vecWidth = Vector<short>.Count;

        if (Vector.IsHardwareAccelerated && source.Length >= vecWidth)
        {
            var scale = new Vector<int>(5461);
            for (; i <= source.Length - vecWidth; i += vecWidth)
            {
                var samples = new Vector<short>(source.Slice(i, vecWidth));
                Vector.Widen(samples, out var low, out var high);
                low = Vector.ShiftRightArithmetic(low * scale, 15);
                high = Vector.ShiftRightArithmetic(high * scale, 15);
                Vector.Narrow(low, high).CopyTo(destination.Slice(i, vecWidth));
            }
        }

        for (; i < source.Length; i++)
        {
            destination[i] = (short)(source[i] / 6);
        }
    }

    /// <summary>
    /// Computes normalized RMS amplitude in <c>[0, 1]</c> over signed 16-bit PCM samples
    /// with SIMD widening into 64-bit accumulators (overflow-free for arbitrarily long frames).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float ComputeRmsLevelPcm16(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty)
        {
            return 0f;
        }

        long sumSquares = 0;
        var i = 0;
        var vecWidth = Vector<short>.Count;

        if (Vector.IsHardwareAccelerated && samples.Length >= vecWidth)
        {
            var acc = Vector<long>.Zero;
            for (; i <= samples.Length - vecWidth; i += vecWidth)
            {
                var vec = new Vector<short>(samples.Slice(i, vecWidth));
                Vector.Widen(vec, out var low, out var high);

                // (-32768)^2 = 1_073_741_824 <= int.MaxValue (2_147_483_647), so int square never overflows.
                var sqLow = low * low;
                var sqHigh = high * high;

                Vector.Widen(sqLow, out var ll0, out var ll1);
                Vector.Widen(sqHigh, out var lh0, out var lh1);
                acc += ll0 + ll1 + lh0 + lh1;
            }

            sumSquares = Vector.Sum(acc);
        }

        for (; i < samples.Length; i++)
        {
            long s = samples[i];
            sumSquares += s * s;
        }

        var rms = MathF.Sqrt((float)(sumSquares / (double)samples.Length)) / 32768f;
        return Math.Clamp(rms, 0f, 1f);
    }

    /// <summary>
    /// Byte-exact SIMD frame equality check used to skip static screen-capture frames
    /// until the keepalive interval elapses.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ShouldSkipStaticFrame(
        ReadOnlySpan<byte> currentFrame,
        ReadOnlySpan<byte> previousFrame,
        bool hasPreviousFrame,
        long nowTick,
        long lastSentTick,
        long keepAliveIntervalMs)
        => hasPreviousFrame
           && nowTick - lastSentTick < keepAliveIntervalMs
           && currentFrame.SequenceEqual(previousFrame);
}
