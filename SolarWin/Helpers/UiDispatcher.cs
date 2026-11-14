using Microsoft.UI.Dispatching;

namespace SolarWin.Helpers;

internal static class UiDispatcher
{
    public static Task RunAsync(Action action)
    {
        var queue = App.DispatcherQueue;
        if (queue is null)
            return Task.FromCanceled(new CancellationToken(true));
        return RunAsync(queue, action);
    }

    public static Task RunAsync(DispatcherQueue queue, Action action)
    {
        if (queue.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(() =>
        {
            try { action(); completion.TrySetResult(); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }))
            completion.TrySetCanceled();
        return completion.Task;
    }
}
