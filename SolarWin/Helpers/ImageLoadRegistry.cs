namespace SolarWin.Helpers;

/// <summary>
/// Coalesces requests for one image tier. A canceled load must stop accepting
/// waiters BEFORE cancellation callbacks can run or a new row can reuse it.
/// </summary>
internal sealed class ImageLoadRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Operation> _active = new(StringComparer.OrdinalIgnoreCase);

    public async Task<bool> RunAsync(string key, WorkPriority priority,
        Func<Operation, Task<bool>> start, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Operation op;
        bool owner;
        lock (_gate)
        {
            owner = !_active.TryGetValue(key, out op!);
            if (owner) _active.Add(key, op = new Operation(key, priority));
            op.Waiters++;
        }

        // Cancel() and the next bind can happen in the same UI tick, before the
        // WaitAsync continuation runs. Retire this waiter synchronously in either path.
        var released = 0;
        void Release()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            bool cancel;
            lock (_gate) cancel = --op.Waiters == 0 && RemoveIfCurrent(op);
            if (cancel) op.Cancel();
        }

        using var cancellation = token.Register(Release);
        try
        {
            if (owner) _ = ExecuteAsync(op, start);
            else op.Promote(priority);
            return await op.Completion.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            Release();
        }
    }

    private async Task ExecuteAsync(Operation op, Func<Operation, Task<bool>> start)
    {
        var success = false;
        try
        {
            success = await start(op).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Image] {ex.Message}");
        }
        finally
        {
            // A replacement may already be working on the exact same key.
            lock (_gate) success &= RemoveIfCurrent(op);
            op.Completion.TrySetResult(success);
            op.Dispose();
        }
    }

    private bool RemoveIfCurrent(Operation op)
        => _active.TryGetValue(op.Key, out var current) && ReferenceEquals(current, op)
            && _active.Remove(op.Key);

    internal bool Promote(string key, WorkPriority priority)
    {
        Operation? op;
        lock (_gate) _active.TryGetValue(key, out op);
        return op?.Promote(priority) ?? false;
    }

    internal void CancelAll()
    {
        Operation[] retired;
        lock (_gate)
        {
            retired = _active.Values.ToArray();
            _active.Clear();
        }
        foreach (var op in retired) op.Cancel();
    }

    internal sealed class Operation(string key, WorkPriority priority) : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private int _priority = (int)priority;
        private volatile BoundedPriorityWorkQueue? _stage;
        internal int Waiters;
        internal string Key { get; } = key;
        internal TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken Token => _stop.Token;
        internal WorkPriority Priority => (WorkPriority)Volatile.Read(ref _priority);

        internal Task<T> RunStageAsync<T>(BoundedPriorityWorkQueue queue, Func<CancellationToken, Task<T>> run)
        {
            _stage = queue;
            var initial = Volatile.Read(ref _priority);
            var task = queue.RunAsync((WorkPriority)initial, run, Token, Key);
            // Promotion may have raced the interval between reading priority and enqueueing.
            var latest = Volatile.Read(ref _priority);
            if (latest < initial) queue.TryPromote(Key, (WorkPriority)latest);
            return task;
        }

        internal bool Promote(WorkPriority priority)
        {
            var value = (int)priority;
            while (true)
            {
                var old = Volatile.Read(ref _priority);
                if (old <= value) return false;
                if (Interlocked.CompareExchange(ref _priority, value, old) != old) continue;
                _stage?.TryPromote(Key, priority);
                return true;
            }
        }

        internal void Cancel()
        {
            try { _stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose() => _stop.Dispose();
    }
}
