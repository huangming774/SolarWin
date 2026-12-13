namespace SolarWin.Helpers;

/// <summary>
/// Independent ordered lanes for local echo and network submission. The latter may
/// stall without blocking typing, echoing the next line, or sending in another room.
/// </summary>
internal sealed class RoomSendQueue(int capacity = 32)
{
    private readonly object _gate = new();
    private readonly Dictionary<Key, Lane> _lanes = [];
    internal readonly record struct Key(Guid Account, long Session, Guid Room);

    private sealed class Lane
    {
        internal int Count;
        internal Task Echo = Task.CompletedTask;
        internal Task Sent = Task.CompletedTask;
    }

    internal bool TryEnqueue(Key key, Func<Task> echo, Func<Task> send, out Task completion)
    {
        Task previousEcho, previousSend;
        var visible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_lanes.TryGetValue(key, out var lane))
                _lanes.Add(key, lane = new Lane());
            if (lane.Count >= capacity)
            {
                completion = Task.CompletedTask;
                return false;
            }
            lane.Count++;
            previousEcho = lane.Echo;
            previousSend = lane.Sent;
            lane.Echo = visible.Task;
            lane.Sent = finished.Task;
        }

        completion = ExecuteAsync();
        return true;

        async Task ExecuteAsync()
        {
            try
            {
                await previousEcho;
                try { await echo(); }
                finally { visible.TrySetResult(); }

                await previousSend;
                // Return input control before encryption and HTTP work begin.
                await Task.Yield();
                await send();
            }
            finally
            {
                // Even a failed echo must not allow its successor to overtake an earlier send.
                await previousSend;
                lock (_gate)
                {
                    if (--_lanes[key].Count == 0) _lanes.Remove(key);
                }
                finished.TrySetResult();
            }
        }
    }
}
