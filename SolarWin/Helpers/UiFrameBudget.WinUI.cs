using Microsoft.UI.Dispatching;

namespace SolarWin.Helpers;

internal sealed partial class UiFrameBudget
{
    static partial void ScheduleOnUi(ref Task? pending)
    {
        if (DispatcherQueue.GetForCurrentThread() is not { } queue) return;
        var resumed = new TaskCompletionSource();
        if (queue.TryEnqueue(DispatcherQueuePriority.Low, () => resumed.TrySetResult()))
            pending = resumed.Task;
    }
}
