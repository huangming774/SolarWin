using System.Diagnostics;

namespace SolarWin.Helpers;

/// <summary>Cooperatively slice work on the calling context. Allow time for input and layout
/// within the 4.17 ms interval of a 240 Hz display. A single binding can exceed the slice.</summary>
internal sealed partial class UiFrameBudget
{
    private static readonly TimeSpan Slice = TimeSpan.FromMilliseconds(2);
    private long _started = Stopwatch.GetTimestamp();
    private int _steps;

    internal ValueTask YieldIfNeededAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Layout may run after the collection notification, outside the measured interval.
        if (++_steps < 8 && Stopwatch.GetElapsedTime(_started) < Slice) return ValueTask.CompletedTask;
        return YieldAsync(token);
    }

    private async ValueTask YieldAsync(CancellationToken token)
    {
        Task? pending = null;
        ScheduleOnUi(ref pending);
        if (pending is null) await Task.Yield();
        else await pending;
        token.ThrowIfCancellationRequested();
        _started = Stopwatch.GetTimestamp();
        _steps = 0;
    }

    static partial void ScheduleOnUi(ref Task? pending);
}
