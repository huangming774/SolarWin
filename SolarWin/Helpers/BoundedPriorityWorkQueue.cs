namespace SolarWin.Helpers;

/// <summary>Execution priority tier for background CPU/IO preparation work.</summary>
public enum WorkPriority
{
    /// <summary>Active chat room messages, visible viewport images, current page data prep.</summary>
    High = 0,

    /// <summary>Feed preprocessing, secondary visible media, normal background prep.</summary>
    Normal = 1,

    /// <summary>Offscreen prefetch, cache maintenance, background analytics.</summary>
    Low = 2,
}

/// <summary>
/// Truly bounded, 3-tier priority task scheduler backed by the .NET thread pool.
/// <list type="bullet">
/// <item><b>O(1) cancellation pruning</b>: waiting nodes are stored in <see cref="LinkedList{T}"/>
/// and unlinked immediately when their <see cref="CancellationToken"/> fires (zero queue backlog).</item>
/// <item><b>Hard capacity bound</b>: caps pending waiting items via <see cref="MaxQueueCapacity"/>,
/// shedding oldest lower/equal-priority items so fast scrolling cannot accumulate unbounded work.</item>
/// <item><b>Dynamic O(1) priority promotion</b>: <see cref="TryPromote"/> moves a keyed waiting item
/// (e.g., an image scrolling from the prefetch band into the visible viewport) directly into a higher tier.</item>
/// <item><b>Anti-starvation fairness</b>: periodically dispatches waiting lower-tier work after
/// <c>starvationAgingThreshold</c> consecutive high-priority dispatches.</item>
/// <item><b>Adaptive burst throttling</b>: <see cref="NotifyBurstActivity"/> temporarily restricts
/// <see cref="WorkPriority.Low"/> concurrency during rapid scroll bursts while keeping full concurrency
/// for <see cref="WorkPriority.High"/> / <see cref="WorkPriority.Normal"/> work, automatically waking
/// deferred low-priority items once scrolling settles.</item>
/// </list>
/// </summary>
public sealed class BoundedPriorityWorkQueue : IDisposable
{
    /// <summary>
    /// Shared app-wide scheduler capped below total logical cores so the UI thread
    /// and DWM compositor always keep headroom on 240Hz displays.
    /// </summary>
    public static BoundedPriorityWorkQueue Shared { get; } = new(
        maxConcurrency: Math.Clamp(Environment.ProcessorCount - 1, 2, 6),
        maxQueueCapacity: 512,
        starvationAgingThreshold: 8);

    private readonly object _gate = new();
    private readonly LinkedList<WorkItem>[] _queues = [new(), new(), new()];
    private readonly Dictionary<string, object> _queuedByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxConcurrency;
    private readonly int _maxQueueCapacity;
    private readonly int _starvationAgingThreshold;
    private readonly int _maxLowPriorityConcurrency;
    private readonly int _burstLowPriorityConcurrency;

    private int _running;
    private int _runningLow;
    private int _pendingCount;
    private int _consecutiveHighDispatches;
    private long _evictedCount;
    private long _promotedCount;
    private long _canceledBeforeStartCount;
    private long _burstUntilTick;
    private bool _burstTimerArmed;
    private Timer? _burstResumeTimer;
    private bool _disposed;

    public BoundedPriorityWorkQueue(
        int maxConcurrency,
        int maxQueueCapacity = 512,
        int starvationAgingThreshold = 8,
        int? maxLowPriorityConcurrency = null,
        int? burstLowPriorityConcurrency = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrency);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxQueueCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(starvationAgingThreshold);

        _maxConcurrency = maxConcurrency;
        _maxQueueCapacity = maxQueueCapacity;
        _starvationAgingThreshold = starvationAgingThreshold;
        _maxLowPriorityConcurrency = maxLowPriorityConcurrency is { } lowMax
            ? Math.Clamp(lowMax, 0, maxConcurrency)
            : maxConcurrency;
        _burstLowPriorityConcurrency = burstLowPriorityConcurrency is { } burstMax
            ? Math.Clamp(burstMax, 0, _maxLowPriorityConcurrency)
            : Math.Min(1, _maxLowPriorityConcurrency);
    }

    public int MaxConcurrency => _maxConcurrency;

    public int MaxQueueCapacity => _maxQueueCapacity;

    public int MaxLowPriorityConcurrency => _maxLowPriorityConcurrency;

    public int BurstLowPriorityConcurrency => _burstLowPriorityConcurrency;

    public bool IsBurstThrottled => Environment.TickCount64 < Volatile.Read(ref _burstUntilTick);

    public long EvictedCount => Volatile.Read(ref _evictedCount);

    public long PromotedCount => Volatile.Read(ref _promotedCount);

    public long CanceledBeforeStartCount => Volatile.Read(ref _canceledBeforeStartCount);

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _pendingCount;
            }
        }
    }

    public Task<T> RunAsync<T>(
        WorkPriority priority,
        Func<T> work,
        CancellationToken cancellationToken = default,
        string? workKey = null)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new SyncWorkItem<T>(this, work, tcs, cancellationToken, priority, workKey);
        Enqueue(item, cancellationToken);
        return tcs.Task;
    }

    public Task<T> RunAsync<T>(
        WorkPriority priority,
        Func<CancellationToken, Task<T>> work,
        CancellationToken cancellationToken = default,
        string? workKey = null)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new AsyncWorkItem<T>(this, work, tcs, cancellationToken, priority, workKey);
        Enqueue(item, cancellationToken);
        return tcs.Task;
    }

    /// <summary>
    /// Promotes any currently queued work matching <paramref name="workKey"/> to a strictly
    /// higher priority tier in O(1), waking a worker slot if one was withheld by low-priority throttling.
    /// </summary>
    public bool TryPromote(string? workKey, WorkPriority newPriority)
    {
        if (string.IsNullOrEmpty(workKey))
        {
            return false;
        }

        var workersToStart = 0;
        var promotedAny = false;

        lock (_gate)
        {
            if (_disposed || !_queuedByKey.TryGetValue(workKey, out var entry))
            {
                return false;
            }

            if (entry is WorkItem single)
            {
                promotedAny = PromoteItemLocked(single, newPriority);
            }
            else if (entry is List<WorkItem> list)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    if (PromoteItemLocked(list[i], newPriority))
                    {
                        promotedAny = true;
                    }
                }
            }

            if (promotedAny)
            {
                workersToStart = ComputeWorkersToStartLocked();
                _running += workersToStart;
            }
        }

        if (promotedAny)
        {
            Interlocked.Increment(ref _promotedCount);
            StartWorkers(workersToStart);
        }

        return promotedAny;
    }

    /// <summary>
    /// Signals active scroll/interaction burst pressure so offscreen <see cref="WorkPriority.Low"/>
    /// tasks temporarily run at reduced concurrency while preserving full capacity for visible work.
    /// </summary>
    public void NotifyBurstActivity(int durationMs = 220)
    {
        if (durationMs <= 0 || Volatile.Read(ref _disposed))
        {
            return;
        }

        var targetUntil = Environment.TickCount64 + durationMs;
        var coalesceWindow = Math.Min(80, durationMs / 2);
        long current;
        do
        {
            current = Volatile.Read(ref _burstUntilTick);
            if (targetUntil - current <= coalesceWindow)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _burstUntilTick, targetUntil, current) != current);

        lock (_gate)
        {
            if (!_disposed && !_burstTimerArmed && _queues[(int)WorkPriority.Low].Count > 0)
            {
                ScheduleBurstTimerLocked(durationMs + 16);
            }
        }
    }

    private void Enqueue(WorkItem item, CancellationToken cancellationToken)
    {
        WorkItem? evicted = null;
        CancellationTokenRegistration evictedReg = default;
        var rejectIncoming = false;
        var workersToStart = 0;

        lock (_gate)
        {
            _burstTimerArmed = false;
            if (_disposed)
            {
                item.State = WorkState.Canceled;
                rejectIncoming = true;
            }
            else
            {
                if (_pendingCount >= _maxQueueCapacity)
                {
                    evicted = TryEvictForLocked(item.Priority, out evictedReg);
                    if (evicted is null)
                    {
                        item.State = WorkState.Canceled;
                        rejectIncoming = true;
                    }
                }

                if (!rejectIncoming)
                {
                    AddLocked(item);
                    workersToStart = ComputeWorkersToStartLocked();
                    _running += workersToStart;

                    if (workersToStart == 0
                        && item.Priority == WorkPriority.Low
                        && _queues[(int)WorkPriority.Low].Count > 0)
                    {
                        var remainingBurst = Volatile.Read(ref _burstUntilTick) - Environment.TickCount64;
                        if (remainingBurst > 0)
                        {
                            ScheduleBurstTimerLocked(remainingBurst + 16);
                        }
                    }
                }
            }
        }

        if (evicted is not null)
        {
            Interlocked.Increment(ref _evictedCount);
            evictedReg.Unregister();
            evicted.Cancel();
        }

        if (rejectIncoming)
        {
            if (!Volatile.Read(ref _disposed))
            {
                Interlocked.Increment(ref _evictedCount);
            }

            item.Cancel();
            return;
        }

        if (cancellationToken.CanBeCanceled)
        {
            item.AttachCancellation(cancellationToken);
        }

        StartWorkers(workersToStart);
    }

    private void StartWorkers(int count)
    {
        for (var i = 0; i < count; i++)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state => ((BoundedPriorityWorkQueue)state!).PumpAsync(), this);
        }
    }

    private async void PumpAsync()
    {
        var previousRanAsLow = false;
        while (true)
        {
            WorkItem? next = null;
            CancellationTokenRegistration regToUnregister = default;
            var ranAsLow = false;

            lock (_gate)
            {
                if (previousRanAsLow)
                {
                    _runningLow--;
                    previousRanAsLow = false;
                }

                if (_disposed)
                {
                    _running--;
                    return;
                }

                next = DequeueNextLocked(out regToUnregister, out ranAsLow);
                if (next is null)
                {
                    if (_queues[(int)WorkPriority.Low].Count > 0)
                    {
                        var remainingBurst = Volatile.Read(ref _burstUntilTick) - Environment.TickCount64;
                        if (remainingBurst > 0)
                        {
                            ScheduleBurstTimerLocked(remainingBurst + 16);
                        }
                    }

                    _running--;
                    return;
                }

                if (ranAsLow)
                {
                    _runningLow++;
                }
            }

            regToUnregister.Unregister();
            previousRanAsLow = ranAsLow;

            try
            {
                await next.ExecuteAsync().ConfigureAwait(false);
            }
            catch
            {
                // Individual task exceptions are captured on each item's TaskCompletionSource.
            }
        }
    }

    private WorkItem? DequeueNextLocked(
        out CancellationTokenRegistration registration,
        out bool isLow)
    {
        registration = default;
        isLow = false;

        var highQueue = _queues[(int)WorkPriority.High];
        var normalQueue = _queues[(int)WorkPriority.Normal];
        var lowQueue = _queues[(int)WorkPriority.Low];
        var canRunLow = lowQueue.Count > 0 && _runningLow < GetEffectiveLowLimitLocked();

        LinkedList<WorkItem>? selectedQueue = null;

        if (highQueue.Count > 0)
        {
            if (_consecutiveHighDispatches >= _starvationAgingThreshold
                && (normalQueue.Count > 0 || canRunLow))
            {
                _consecutiveHighDispatches = 0;
                selectedQueue = normalQueue.Count > 0 ? normalQueue : lowQueue;
            }
            else
            {
                _consecutiveHighDispatches++;
                selectedQueue = highQueue;
            }
        }
        else if (normalQueue.Count > 0)
        {
            _consecutiveHighDispatches = 0;
            selectedQueue = normalQueue;
        }
        else if (canRunLow)
        {
            _consecutiveHighDispatches = 0;
            selectedQueue = lowQueue;
        }

        if (selectedQueue is null || selectedQueue.First is not { } node)
        {
            return null;
        }

        var item = node.Value;
        item.State = WorkState.Executing;
        RemoveLocked(item);
        registration = item.DetachRegistrationLocked();
        isLow = item.Priority == WorkPriority.Low;
        return item;
    }

    private int GetEffectiveLowLimitLocked()
        => Environment.TickCount64 < Volatile.Read(ref _burstUntilTick)
            ? _burstLowPriorityConcurrency
            : _maxLowPriorityConcurrency;

    private int ComputeWorkersToStartLocked()
    {
        var freeSlots = _maxConcurrency - _running;
        if (freeSlots <= 0)
        {
            return 0;
        }

        var runnableHighNormal = _queues[(int)WorkPriority.High].Count + _queues[(int)WorkPriority.Normal].Count;
        var lowLimit = GetEffectiveLowLimitLocked();
        var availableLowSlots = Math.Max(0, lowLimit - _runningLow);
        var runnableLow = Math.Min(_queues[(int)WorkPriority.Low].Count, availableLowSlots);
        var totalRunnable = runnableHighNormal + runnableLow;
        return Math.Min(freeSlots, totalRunnable);
    }

    private void ScheduleBurstTimerLocked(long delayMs)
    {
        if (_disposed)
        {
            return;
        }

        var clampedDelay = Math.Clamp(delayMs, 16, 10_000);
        _burstTimerArmed = true;
        if (_burstResumeTimer is null)
        {
            _burstResumeTimer = new Timer(
                static state => ((BoundedPriorityWorkQueue)state!).OnBurstTimerElapsed(),
                this,
                (int)clampedDelay,
                Timeout.Infinite);
        }
        else
        {
            try
            {
                _burstResumeTimer.Change((int)clampedDelay, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void OnBurstTimerElapsed()
    {
        var workersToStart = 0;
        lock (_gate)
        {
            _burstTimerArmed = false;
            if (_disposed)
            {
                return;
            }

            var remaining = Volatile.Read(ref _burstUntilTick) - Environment.TickCount64;
            if (remaining > 0)
            {
                if (_queues[(int)WorkPriority.Low].Count > 0)
                {
                    ScheduleBurstTimerLocked(remaining + 16);
                }

                return;
            }

            workersToStart = ComputeWorkersToStartLocked();
            _running += workersToStart;
        }

        StartWorkers(workersToStart);
    }

    private WorkItem? TryEvictForLocked(WorkPriority incomingPriority, out CancellationTokenRegistration registration)
    {
        // Shed oldest work from the lowest priority tier at or below incomingPriority.
        // Lower-priority callers can never evict higher-priority work.
        for (var p = (int)WorkPriority.Low; p >= (int)incomingPriority; p--)
        {
            var q = _queues[p];
            if (q.First is { } oldest)
            {
                var victim = oldest.Value;
                victim.State = WorkState.Canceled;
                RemoveLocked(victim);
                registration = victim.DetachRegistrationLocked();
                return victim;
            }
        }

        registration = default;
        return null;
    }

    private bool PromoteItemLocked(WorkItem item, WorkPriority newPriority)
    {
        if (item.State != WorkState.Queued
            || item.QueueNode is null
            || newPriority >= item.Priority)
        {
            return false;
        }

        _queues[(int)item.Priority].Remove(item.QueueNode);
        item.Priority = newPriority;
        _queues[(int)newPriority].AddLast(item.QueueNode);
        return true;
    }

    private void AddLocked(WorkItem item)
    {
        item.QueueNode = _queues[(int)item.Priority].AddLast(item);
        _pendingCount++;

        if (!string.IsNullOrEmpty(item.WorkKey))
        {
            if (!_queuedByKey.TryGetValue(item.WorkKey, out var existing))
            {
                _queuedByKey[item.WorkKey] = item;
            }
            else if (existing is WorkItem single)
            {
                _queuedByKey[item.WorkKey] = new List<WorkItem>(2) { single, item };
            }
            else if (existing is List<WorkItem> list)
            {
                list.Add(item);
            }
        }
    }

    private void RemoveLocked(WorkItem item)
    {
        if (item.QueueNode is not null)
        {
            _queues[(int)item.Priority].Remove(item.QueueNode);
            item.QueueNode = null;
            _pendingCount--;
        }

        if (!string.IsNullOrEmpty(item.WorkKey)
            && _queuedByKey.TryGetValue(item.WorkKey, out var existing))
        {
            if (ReferenceEquals(existing, item))
            {
                _queuedByKey.Remove(item.WorkKey);
            }
            else if (existing is List<WorkItem> list)
            {
                list.Remove(item);
                if (list.Count == 0)
                {
                    _queuedByKey.Remove(item.WorkKey);
                }
                else if (list.Count == 1)
                {
                    _queuedByKey[item.WorkKey] = list[0];
                }
            }
        }
    }

    public void Dispose()
    {
        List<(WorkItem Item, CancellationTokenRegistration Reg)>? pending = null;
        Timer? timerToDispose;

        lock (_gate)
        {
            _burstTimerArmed = false;
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            timerToDispose = _burstResumeTimer;
            _burstResumeTimer = null;

            for (var p = 0; p < _queues.Length; p++)
            {
                var q = _queues[p];
                while (q.First is { } node)
                {
                    var item = node.Value;
                    q.RemoveFirst();
                    item.QueueNode = null;
                    item.State = WorkState.Canceled;
                    pending ??= [];
                    pending.Add((item, item.DetachRegistrationLocked()));
                }
            }

            _queuedByKey.Clear();
            _pendingCount = 0;
        }

        timerToDispose?.Dispose();

        if (pending is not null)
        {
            for (var i = 0; i < pending.Count; i++)
            {
                pending[i].Reg.Unregister();
                pending[i].Item.Cancel();
            }
        }
    }

    private enum WorkState
    {
        Queued = 0,
        Executing = 1,
        Canceled = 2,
    }

    private abstract class WorkItem(
        BoundedPriorityWorkQueue owner,
        WorkPriority priority,
        string? workKey)
    {
        private CancellationTokenRegistration _registration;
        private bool _hasRegistration;

        public WorkState State;
        public WorkPriority Priority = priority;
        public LinkedListNode<WorkItem>? QueueNode;
        public string? WorkKey { get; } = workKey;

        public void AttachCancellation(CancellationToken ct)
        {
            var registration = ct.Register(static state => ((WorkItem)state!).OnCanceled(), this);
            lock (owner._gate)
            {
                if (State == WorkState.Queued)
                {
                    _registration = registration;
                    _hasRegistration = true;
                    return;
                }
            }

            // Item was already claimed, canceled, or evicted before registration attached.
            registration.Unregister();
        }

        public CancellationTokenRegistration DetachRegistrationLocked()
        {
            if (!_hasRegistration)
            {
                return default;
            }

            var reg = _registration;
            _registration = default;
            _hasRegistration = false;
            return reg;
        }

        private void OnCanceled()
        {
            var shouldCancel = false;
            lock (owner._gate)
            {
                if (State == WorkState.Queued)
                {
                    State = WorkState.Canceled;
                    owner.RemoveLocked(this);
                    _registration = default;
                    _hasRegistration = false;
                    shouldCancel = true;
                }
            }

            if (shouldCancel)
            {
                Interlocked.Increment(ref owner._canceledBeforeStartCount);
                Cancel();
            }
        }

        public abstract void Cancel();

        public abstract Task ExecuteAsync();
    }

    private sealed class SyncWorkItem<T>(
        BoundedPriorityWorkQueue owner,
        Func<T> work,
        TaskCompletionSource<T> tcs,
        CancellationToken ct,
        WorkPriority priority,
        string? workKey) : WorkItem(owner, priority, workKey)
    {
        public override void Cancel() => tcs.TrySetCanceled(ct);

        public override Task ExecuteAsync()
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return Task.CompletedTask;
            }

            try
            {
                tcs.TrySetResult(work());
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : ct);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class AsyncWorkItem<T>(
        BoundedPriorityWorkQueue owner,
        Func<CancellationToken, Task<T>> work,
        TaskCompletionSource<T> tcs,
        CancellationToken ct,
        WorkPriority priority,
        string? workKey) : WorkItem(owner, priority, workKey)
    {
        public override void Cancel() => tcs.TrySetCanceled(ct);

        public override async Task ExecuteAsync()
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }

            try
            {
                var result = await work(ct).ConfigureAwait(false);
                tcs.TrySetResult(result);
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : ct);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }
    }
}
