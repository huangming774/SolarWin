using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SolarWin.Data.Entities;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Data;

/// <summary>
/// Single-consumer write pump: 50ms / 100-op batching, upsert on UNIQUE conflicts,
/// full eviction once per bind (design v1.0 §1.7 + Phase 2).
/// </summary>
public sealed class ChatWritePump : IChatWritePump, IAsyncDisposable
{
    /// <summary>Commit once a taken batch reaches about this many row writes.</summary>
    public const int RowBudget = 200;

    /// <summary>Secondary cap so a burst of tiny ops still fits in one change tracker.</summary>
    public const int BatchMaxOps = 128;

    /// <summary>Used only while commits are already landing back-to-back. Idle batches do not wait.</summary>
    public static readonly TimeSpan ShortBatchWindow = TimeSpan.FromMilliseconds(15);

    /// <summary>A commit inside this gap means the next small batch should wait <see cref="ShortBatchWindow"/>.</summary>
    public static readonly TimeSpan BurstGap = TimeSpan.FromMilliseconds(40);

    /// <summary>Kept as the burst window so older callers still compile.</summary>
    public static readonly TimeSpan BatchWindow = ShortBatchWindow;

    /// <summary>Extra attempts after a SQLite busy/locked failure. The same batch is replayed in place.</summary>
    internal const int BusyRetryLimit = 3;

    /// <summary>Design §1.7: max messages retained per room.</summary>
    public const int MaxMessagesPerRoom = 5000;

    /// <summary>Design §1.7: max age.</summary>
    public static readonly TimeSpan MaxMessageAge = TimeSpan.FromDays(90);

    public const int EvictionDeleteBatch = 500;

    /// <summary>Design §1.7: soft cap on single-account db file size.</summary>
    public const long SoftDbMaxBytes = 512L * 1024 * 1024;

    /// <summary>
    /// Max buffered write ops. The channel waits when full; callers await
    /// <see cref="EnqueueAsync"/> instead of dropping queued work.
    /// </summary>
    public const int QueueCapacity = 4096;

    /// <summary>How many recent enqueue-to-commit and backpressure samples are kept.</summary>
    public const int MetricsCapacity = 256;

    private readonly IAccountDbContextFactory _dbFactory;
    private readonly object _lifecycle = new();
    private readonly object _repairGate = new();
    private readonly object _metricsGate = new();
    private readonly Dictionary<(Guid AccountId, Guid RoomId), ChatSyncRepairTarget> _pendingRepairs = [];
    private long _repairRevision;
    private readonly long[] _commitLatencyTicks = new long[MetricsCapacity];
    private readonly long[] _backpressureTicks = new long[MetricsCapacity];

    private AccountWriter? _writer;
    private CancellationTokenSource? _cts;
    private Task? _consumer;
    private Task? _drainTask;
    private bool _disposed;
    private bool _accepting = true;
    private long _writerGeneration;
    private Guid? _evictionScheduledForAccount;

    private long _enqueuedTotal;
    private long _droppedTotal;
    private long _batchesSucceeded;
    private long _batchesFailed;
    private long _cleanupFailed;
    private int _commitLatencyCount;
    private int _commitLatencyCursor;
    private int _backpressureCount;
    private int _backpressureCursor;
    private long _rowsWritten;
    private long _firstEnqueueTimestamp;
    private long _lastCommitTimestamp;
    private long _lastBusinessCommitTimestamp;
    private int _cleanupRequested;
    private TaskCompletionSource _cleanupComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task WaitForCleanupAsync() => _cleanupComplete.Task;
    private readonly CleanupJob _cleanup = new();

    public ChatWritePump(IAccountDbContextFactory dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public int QueueDepth
    {
        get
        {
            lock (_lifecycle)
            {
                return _writer?.Depth ?? 0;
            }
        }
    }

    public IChatAccountWriter? CurrentWriter
    {
        get
        {
            lock (_lifecycle)
            {
                return _accepting ? _writer : null;
            }
        }
    }

    public long EnqueuedTotal => Interlocked.Read(ref _enqueuedTotal);

    public long DroppedTotal => Interlocked.Read(ref _droppedTotal);

    public long BatchesSucceeded => Interlocked.Read(ref _batchesSucceeded);

    public long BatchesFailed => Interlocked.Read(ref _batchesFailed);

    public long CleanupFailed => Interlocked.Read(ref _cleanupFailed);

    public double BatchFailureRate
    {
        get
        {
            var ok = BatchesSucceeded;
            var fail = BatchesFailed;
            var total = ok + fail;
            return total <= 0 ? 0 : (double)fail / total;
        }
    }

    public IReadOnlyCollection<ChatSyncRepairTarget> PendingSyncRepairs
    {
        get
        {
            lock (_repairGate)
            {
                return _pendingRepairs.Count == 0 ? [] : _pendingRepairs.Values.ToArray();
            }
        }
    }

    public IReadOnlyList<ChatSyncRepairTarget> DrainPendingSyncRepairs()
    {
        lock (_repairGate)
        {
            if (_pendingRepairs.Count == 0)
            {
                return [];
            }

            var copy = _pendingRepairs.Values.ToArray();
            _pendingRepairs.Clear();
            return copy;
        }
    }

    internal void ResetLoadSamples()
    {
        lock (_metricsGate)
        {
            _commitLatencyCount = 0;
            _commitLatencyCursor = 0;
            _backpressureCount = 0;
            _backpressureCursor = 0;
            _rowsWritten = 0;
            _firstEnqueueTimestamp = 0;
            _lastCommitTimestamp = 0;
        }
    }

    public ChatWritePumpLoadSnapshot GetLoadSnapshot()
    {
        lock (_metricsGate)
        {
            var commit = CopyTicks(_commitLatencyTicks, _commitLatencyCount, _commitLatencyCursor);
            var wait = CopyTicks(_backpressureTicks, _backpressureCount, _backpressureCursor);
            var elapsedTicks = _lastCommitTimestamp - _firstEnqueueTimestamp;
            var seconds = elapsedTicks <= 0
                ? 0
                : elapsedTicks / (double)Stopwatch.Frequency;
            return new ChatWritePumpLoadSnapshot(
                commit.Length,
                Percentile(commit, 0.95),
                Percentile(commit, 0.99),
                wait.Length,
                Percentile(wait, 0.95),
                Percentile(wait, 0.99),
                _rowsWritten,
                seconds <= 0 ? 0 : _rowsWritten / seconds);
        }
    }

    public void EnsureRunning()
    {
        try
        {
            lock (_lifecycle)
            {
                if (_disposed || _drainTask is { IsCompleted: false })
                {
                    return;
                }

                _accepting = true;
                OpenWriter_NoLock();
                EnsureConsumer_NoLock();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ChatWritePump] EnsureRunning: {ex.Message}");
        }
    }

    public IChatAccountWriter OpenWriter()
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_accepting || _drainTask is { IsCompleted: false })
            {
                throw new InvalidOperationException("The chat writer is stopped or draining.");
            }

            var writer = OpenWriter_NoLock();
            EnsureConsumer_NoLock();
            return writer;
        }
    }

    public ValueTask EnqueueAsync(ChatWriteOp op, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(op);
        IChatAccountWriter writer;
        try
        {
            lock (_lifecycle)
            {
                if (_disposed || !_accepting || _drainTask is { IsCompleted: false })
                {
                    Interlocked.Increment(ref _droppedTotal);
                    op.CommitResult?.TrySetResult(false);
                    Debug.WriteLine($"[ChatWritePump] Dropped op {op.GetType().Name} (pump stopped).");
                    return ValueTask.CompletedTask;
                }

                writer = OpenWriter_NoLock();
                EnsureConsumer_NoLock();
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _droppedTotal);
            op.CommitResult?.TrySetResult(false);
            Debug.WriteLine($"[ChatWritePump] Enqueue failed: {ex.Message}");
            return ValueTask.CompletedTask;
        }

        return writer.EnqueueAsync(op, cancellationToken);
    }

    public Task CompleteAndDrainAsync(CancellationToken cancellationToken = default)
    {
        Task drain;
        lock (_lifecycle)
        {
            _accepting = false;
            if (_drainTask is not { IsCompleted: false })
            {
                _writer?.StopAccepting();
                var writer = _writer;
                var consumer = _consumer;
                var cts = _cts;
                _drainTask = Task.Run(() => DrainWriterAsync(writer, consumer, cts));
            }

            drain = _drainTask;
        }

        return drain.WaitAsync(cancellationToken);
    }

    private async Task DrainWriterAsync(AccountWriter? writer, Task? consumer, CancellationTokenSource? cts)
    {
        try
        {
            if (writer is not null)
            {
                await writer.CloseAfterInFlightAsync().ConfigureAwait(false);
            }

            if (consumer is not null)
            {
                await consumer.ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_lifecycle)
            {
                _writer = null;
                _consumer = null;
                _cts = null;
                _evictionScheduledForAccount = null;
                cts?.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_lifecycle) _disposed = true;
        await CompleteAndDrainAsync().ConfigureAwait(false);
    }

    private IChatAccountWriter OpenWriter_NoLock()
    {
        if (_drainTask is { IsCompleted: false })
        {
            throw new InvalidOperationException("The chat writer is draining.");
        }

        var accountId = _dbFactory.BoundAccountId ?? Guid.Empty;
        if (_writer is { IsClosed: false } current && current.AccountId == accountId)
        {
            return current;
        }

        if (_consumer is { IsCompleted: false })
        {
            throw new InvalidOperationException("The previous account writer is still draining.");
        }

        return StartWriter_NoLock(accountId);
    }

    private AccountWriter StartWriter_NoLock(Guid accountId)
    {
        var generation = ++_writerGeneration;
        var writer = new AccountWriter(this, accountId, generation);
        var cts = new CancellationTokenSource();
        _writer = writer;
        _cts = cts;
        ScheduleEvictionIfNeeded_NoLock(accountId);
        return writer;
    }

    private void EnsureConsumer_NoLock()
    {
        if (_disposed || !_accepting || _writer is null)
        {
            return;
        }

        if (_consumer is { IsCompleted: false })
        {
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var writer = _writer;
        var token = _cts.Token;
        // Don't run the consumer inline: the caller may still hold the lifecycle lock.
        _consumer = Task.Run(() => ConsumeAsync(writer, token), token);
    }

    private void ScheduleEvictionIfNeeded_NoLock(Guid accountId)
    {
        if (accountId == Guid.Empty || _evictionScheduledForAccount == accountId)
        {
            return;
        }

        _evictionScheduledForAccount = accountId;
        _cleanup.Reset();
        _cleanupComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _cleanupRequested, 1);
    }

    private async Task ConsumeAsync(AccountWriter writer, CancellationToken cancellationToken)
    {
        var reader = writer.Reader;
        var accountId = writer.AccountId == Guid.Empty ? (Guid?)null : writer.AccountId;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var batch = await TakeBatchAsync(reader, cancellationToken).ConfigureAwait(false);
                if (batch.Count > 0)
                {
                    await CommitTakenAsync(batch, accountId, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!writer.IsClosed && Volatile.Read(ref _cleanupRequested) != 0 && reader.Count == 0)
                {
                    var more = await CleanupOneSliceWithRetryAsync(accountId, cancellationToken).ConfigureAwait(false);
                    if (!more)
                    {
                        Volatile.Write(ref _cleanupRequested, 0);
                        _cleanupComplete.TrySetResult();
                    }

                    continue;
                }

                if (!await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // shutdown
        }
        catch (ChannelClosedException)
        {
            // normal complete
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ChatWritePump] Consumer stopped: {ex}");
        }

        try
        {
            while (true)
            {
                var tail = new List<ChatWriteOp>();
                Drain(reader, tail);
                if (tail.Count == 0)
                {
                    break;
                }

                await CommitTakenAsync(tail, accountId, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ChatWritePump] Tail drain failed: {ex.Message}");
        }
        finally
        {
            while (reader.TryRead(out var leftover))
            {
                CountDropped(leftover);
            }

            _cleanupComplete.TrySetResult();
        }
    }

    /// <summary>
    /// Take what is already queued, stopping at the row budget. An idle batch commits
    /// immediately. A burst of small commits waits one short window so they can merge.
    /// </summary>
    private async Task<List<ChatWriteOp>> TakeBatchAsync(
        ChannelReader<ChatWriteOp> reader,
        CancellationToken cancellationToken)
    {
        var batch = new List<ChatWriteOp>();
        Drain(reader, batch);
        if (batch.Count == 0 || HitsBudget(batch) || reader.Count > 0 || !InBurst())
        {
            return batch;
        }

        using var windowCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        windowCts.CancelAfter(ShortBatchWindow);
        try
        {
            while (!HitsBudget(batch)
                   && await reader.WaitToReadAsync(windowCts.Token).ConfigureAwait(false))
            {
                Drain(reader, batch);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // short burst window elapsed
        }
        catch (ChannelClosedException)
        {
            // writer closed while we were waiting for more
        }

        return batch;
    }

    private void Drain(ChannelReader<ChatWriteOp> reader, List<ChatWriteOp> batch)
    {
        while (!HitsBudget(batch) && reader.TryPeek(out var next))
        {
            if (next is RunFullEvictionOp)
            {
                if (reader.TryRead(out var eviction))
                {
                    eviction?.CommitResult?.TrySetResult(true);
                }

                Volatile.Write(ref _cleanupRequested, 1);
                continue;
            }

            if (next is UpsertRoomsBatchOp { RemoveMissing: true })
            {
                if (batch.Count > 0)
                {
                    return;
                }

                if (reader.TryRead(out var snapshot) && snapshot is not null)
                {
                    batch.Add(snapshot);
                }

                return;
            }

            if (!reader.TryRead(out var op) || op is null)
            {
                return;
            }

            batch.Add(op);
            if (op is UpsertMessagesBatchOp page && page.Messages.Count > RowBudget)
            {
                return;
            }
        }
    }

    private bool InBurst()
    {
        var last = Interlocked.Read(ref _lastBusinessCommitTimestamp);
        if (last == 0)
        {
            return false;
        }

        return Stopwatch.GetTimestamp() - last < BurstGap.Ticks * Stopwatch.Frequency / TimeSpan.TicksPerSecond;
    }

    private static bool HitsBudget(List<ChatWriteOp> batch)
    {
        if (batch.Count == 0)
        {
            return false;
        }

        return batch.Count >= BatchMaxOps || EstimateRows(batch) >= RowBudget;
    }

    private async Task CommitTakenAsync(
        List<ChatWriteOp> batch,
        Guid? accountId,
        CancellationToken cancellationToken)
    {
        foreach (var piece in SplitForCommit(batch))
        {
            var coalesced = CoalesceBatch(piece);
            if (coalesced.Count == 0)
            {
                continue;
            }

            await CommitBusinessWithRetryAsync(coalesced, accountId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// History pages may cross the row budget and are sliced. A full room snapshot that
    /// deletes missing rows stays one transaction, even when it is large.
    /// </summary>
    private static List<List<ChatWriteOp>> SplitForCommit(List<ChatWriteOp> batch)
    {
        var result = new List<List<ChatWriteOp>>();
        var current = new List<ChatWriteOp>();
        var rows = 0;

        void Flush()
        {
            if (current.Count == 0)
            {
                return;
            }

            result.Add(current);
            current = new List<ChatWriteOp>();
            rows = 0;
        }

        foreach (var op in batch)
        {
            if (op is UpsertRoomsBatchOp { RemoveMissing: true })
            {
                Flush();
                result.Add([op]);
                continue;
            }

            if (op is UpsertMessagesBatchOp page && page.Messages.Count > RowBudget)
            {
                Flush();
                var remaining = page.Messages.Count;
                foreach (var slice in page.Messages.Chunk(RowBudget))
                {
                    remaining -= slice.Length;
                    result.Add([page with { Messages = slice, CompletesRepair = remaining == 0 ? page.CompletesRepair : null }]);
                }

                continue;
            }

            var opRows = Math.Max(1, EstimateRows((ChatWriteOp[])[op]));
            if (current.Count > 0 && (rows + opRows > RowBudget || current.Count >= BatchMaxOps))
            {
                Flush();
            }

            current.Add(op);
            rows += opRows;
        }

        Flush();
        return result;
    }

    private async Task CommitBusinessWithRetryAsync(
        List<ChatWriteOp> batch,
        Guid? accountId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var rows = await ProcessBatchAsync(batch, accountId, cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref _batchesSucceeded);
                Interlocked.Exchange(ref _lastBusinessCommitTimestamp, Stopwatch.GetTimestamp());
                RecordCommit(batch, rows);
                ConfirmRepairs(batch, accountId);
                FinishCommits(batch, committed: true);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                FinishCommits(batch, committed: false);
                throw;
            }
            catch (Exception ex) when (IsSqliteBusy(ex)
                                       && attempt < BusyRetryLimit
                                       && !cancellationToken.IsCancellationRequested)
            {
                Debug.WriteLine($"[ChatWritePump] SQLite busy, retry {attempt + 1}/{BusyRetryLimit}: {ex.Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _batchesFailed);
                RecordSyncRepair(batch, accountId);
                FinishCommits(batch, committed: false);

                Debug.WriteLine($"[ChatWritePump] Batch failed: {ex}");
                return;
            }
        }
    }

    /// <returns>True when another cleanup slice should run.</returns>
    private async Task<bool> CleanupOneSliceWithRetryAsync(Guid? accountId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await RunCleanupSliceAsync(_cleanup, accountId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsSqliteBusy(ex)
                                       && attempt < BusyRetryLimit
                                       && !cancellationToken.IsCancellationRequested)
            {
                Debug.WriteLine($"[ChatWritePump] Cleanup busy, retry {attempt + 1}/{BusyRetryLimit}: {ex.Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _cleanupFailed);
                if (IsSqliteBusy(ex) && accountId is { } id && id != Guid.Empty)
                {
                    RecordRepairTarget(id, Guid.Empty);
                }

                _cleanup.Reset();
                Debug.WriteLine($"[ChatWritePump] Cleanup failed: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// Collapse idempotent updates before touching SQLite. Ordering-sensitive operations
    /// (delete versus upsert, page replacement, eviction) deliberately remain in place.
    /// </summary>
    internal static List<ChatWriteOp> CoalesceBatch(List<ChatWriteOp> batch)
    {
        if (batch.Count < 2)
        {
            return batch;
        }

        var keep = new bool[batch.Count];
        Array.Fill(keep, true);
        var roomReads = new Dictionary<(Guid AccountId, Guid RoomId), int>();
        var roomDeletes = new HashSet<Guid>();

        for (var i = batch.Count - 1; i >= 0; i--)
        {
            switch (batch[i])
            {
                case MarkRoomsReadOp:
                    roomReads.Clear();
                    break;
                case UpdateRoomReadOp read when read.UnreadCountIsAbsolute
                    && read.RoomId != Guid.Empty && read.CommitResult is null:
                {
                    var readKey = (read.AccountId, read.RoomId);
                    if (roomReads.TryGetValue(readKey, out var laterIndex)
                        && batch[laterIndex] is UpdateRoomReadOp later
                        && later.UnreadCountIsAbsolute
                        && later.AccountId == read.AccountId)
                    {
                        batch[laterIndex] = later with
                        {
                            LastReadSequence = Math.Max(read.LastReadSequence, later.LastReadSequence),
                        };
                        keep[i] = false;
                    }
                    else
                    {
                        roomReads[readKey] = i;
                    }

                    break;
                }
                case UpdateRoomReadOp readWithReceipt:
                    roomReads.Remove((readWithReceipt.AccountId, readWithReceipt.RoomId));
                    break;
                case DeleteRoomListOp deleteRoom when deleteRoom.RoomId != Guid.Empty && deleteRoom.CommitResult is null:
                    roomReads.Remove((batch[i].AccountId, deleteRoom.RoomId));
                    if (!roomDeletes.Add(deleteRoom.RoomId))
                    {
                        keep[i] = false;
                    }

                    break;
                case DeleteRoomListOp deleteRoomWithReceipt when deleteRoomWithReceipt.RoomId != Guid.Empty:
                    roomReads.Remove((batch[i].AccountId, deleteRoomWithReceipt.RoomId));
                    roomDeletes.Add(deleteRoomWithReceipt.RoomId);
                    break;
                case DeleteRoomMessagesOp clear when clear.RoomId != Guid.Empty:
                    roomReads.Remove((batch[i].AccountId, clear.RoomId));
                    break;
                case UpsertRoomOp room when room.Room.Id != Guid.Empty:
                    roomReads.Remove((batch[i].AccountId, room.Room.Id));
                    roomDeletes.Remove(room.Room.Id);
                    break;
                case UpsertRoomsBatchOp rooms:
                    if (rooms.RemoveMissing)
                    {
                        roomReads.Clear();
                        roomDeletes.Clear();
                        break;
                    }

                    foreach (var (room, _) in rooms.Rooms)
                    {
                        if (room.Id == Guid.Empty)
                        {
                            continue;
                        }

                        roomReads.Remove((batch[i].AccountId, room.Id));
                        roomDeletes.Remove(room.Id);
                    }

                    break;
            }
        }

        var result = new List<ChatWriteOp>(batch.Count);
        for (var i = 0; i < batch.Count; i++)
        {
            if (keep[i]) result.Add(batch[i]);
        }

        return result;
    }

    private async Task<int> ProcessBatchAsync(List<ChatWriteOp> batch, Guid? accountId, CancellationToken cancellationToken)
    {
        if (accountId is null || _dbFactory.BoundAccountId != accountId)
        {
            Interlocked.Add(ref _droppedTotal, batch.Count);
            throw new InvalidOperationException("No account database is bound.");
        }

        var writeOps = new List<ChatWriteOp>(batch.Count);
        foreach (var op in batch)
        {
            if (op.AccountId != Guid.Empty && op.AccountId != accountId)
            {
                Interlocked.Increment(ref _droppedTotal);
                op.CommitResult?.TrySetResult(false);
                Debug.WriteLine($"[ChatWritePump] Skipped {op.GetType().Name} for account {op.AccountId}.");
                continue;
            }

            writeOps.Add(op);
        }

        if (writeOps.Count == 0)
        {
            return 0;
        }

        try
        {
            await _dbFactory.WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Add(ref _droppedTotal, writeOps.Count);
            throw;
        }

        await using var db = _dbFactory.CreateDbContext(accountId.Value);
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        await using var transaction = await db.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await EnsurePayloadCleanupTriggerAsync(db, transaction, cancellationToken).ConfigureAwait(false);
            var messageIndex = await PrefetchBatchRowsAsync(db, writeOps, cancellationToken).ConfigureAwait(false);

            var roomIndex = new Dictionary<Guid, ChatRoomEntity>();
            foreach (var entry in db.ChangeTracker.Entries<ChatRoomEntity>())
            {
                roomIndex[entry.Entity.RoomId] = entry.Entity;
            }

            var pendingNativeMessages = new List<ChatMessageEntity>();
            var pendingNativeIndex = new Dictionary<Guid, int>();

            void EnqueueNativeMessage(ChatMessageEntity row)
            {
                if (pendingNativeIndex.TryGetValue(row.RowId, out var existingIdx))
                {
                    pendingNativeMessages[existingIdx] = row;
                }
                else
                {
                    pendingNativeIndex[row.RowId] = pendingNativeMessages.Count;
                    pendingNativeMessages.Add(row);
                }
            }

            void DiscardBufferedRow(Guid obsoleteRowId)
            {
                if (!pendingNativeIndex.Remove(obsoleteRowId, out var removeIdx))
                {
                    return;
                }

                pendingNativeMessages.RemoveAt(removeIdx);
                for (var i = removeIdx; i < pendingNativeMessages.Count; i++)
                {
                    pendingNativeIndex[pendingNativeMessages[i].RowId] = i;
                }
            }

            async Task FlushPendingNativeMessagesAsync()
            {
                if (pendingNativeMessages.Count == 0)
                {
                    return;
                }

                await FlushNativeMessageBatchAsync(db, transaction, pendingNativeMessages, cancellationToken).ConfigureAwait(false);
                pendingNativeMessages.Clear();
                pendingNativeIndex.Clear();
            }

            foreach (var op in writeOps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (op)
                {
                    case UpsertMessageOp upsert:
                        var applied = await UpsertOneAsync(
                            db,
                            messageIndex ??= new MessageBatchIndex(),
                            EnqueueNativeMessage,
                            DiscardBufferedRow,
                            upsert.RoomId,
                            upsert.Message,
                            upsert.Source,
                            cancellationToken).ConfigureAwait(false);
                        if (upsert.RoomId != Guid.Empty && applied is { Id: var id } && id != Guid.Empty)
                        {
                            if (applied.DeletedAt is null)
                            {
                                UpdateRoomPreviewIfNewer(roomIndex, upsert.RoomId, applied);
                            }
                            else if (roomIndex.TryGetValue(upsert.RoomId, out var room)
                                && room.LastMessageId == applied.Id)
                            {
                                ChatRoomMapper.ApplyLastMessage(room, applied);
                            }
                        }

                        break;

                    case UpsertMessagesBatchOp page:
                        foreach (var msg in page.Messages)
                        {
                            await UpsertOneAsync(
                                db,
                                messageIndex ??= new MessageBatchIndex(),
                                EnqueueNativeMessage,
                                DiscardBufferedRow,
                                page.RoomId,
                                msg,
                                page.Source,
                                cancellationToken).ConfigureAwait(false);
                        }

                        break;

                    case DeleteMessageOp del:
                        await FlushPendingNativeMessagesAsync().ConfigureAwait(false);
                        await DeleteMessageAsync(db, del, cancellationToken).ConfigureAwait(false);
                        messageIndex?.RemoveMatching(del.RoomId, del.MessageId, del.ClientMessageId);
                        break;

                    case DeleteRoomMessagesOp delRoom:
                        await FlushPendingNativeMessagesAsync().ConfigureAwait(false);
                        messageIndex?.RemoveRoom(delRoom.RoomId);
                        DetachTrackedRoomMessages(db, delRoom.RoomId);
                        await db.Messages
                            .Where(m => m.RoomId == delRoom.RoomId)
                            .ExecuteDeleteAsync(cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case UpsertRoomOp roomOp:
                        UpsertRoom(db, roomIndex, roomOp.Room, roomOp.Summary, roomOp.Source, roomOp.LastReadSequence);
                        break;

                    case UpsertRoomsBatchOp roomsBatch:
                        await UpsertRoomsBatchAsync(db, roomIndex, roomsBatch, cancellationToken).ConfigureAwait(false);
                        break;

                    case UpdateRoomReadOp readOp:
                        UpdateRoomRead(roomIndex, readOp);
                        break;

                    case MarkRoomsReadOp readAll:
                        ApplyReadBoundaries(roomIndex, readAll);
                        break;

                    case UpdateRoomPreviewOp previewOp:
                        UpdateRoomPreview(roomIndex, previewOp);
                        break;

                    case DeleteRoomListOp delList:
                        DetachTrackedRoom(db, roomIndex, delList.RoomId);
                        await db.Rooms
                            .Where(r => r.RoomId == delList.RoomId)
                            .ExecuteDeleteAsync(cancellationToken)
                            .ConfigureAwait(false);
                        break;
                }
            }

            await FlushPendingNativeMessagesAsync().ConfigureAwait(false);
            db.ChangeTracker.DetectChanges();
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return EstimateRows(writeOps);
        }
        catch
        {
            await RollbackQuietlyAsync(transaction).ConfigureAwait(false);
            throw;
        }
    }

    /// <returns>True when another slice remains. The job advances only after the slice succeeds.</returns>
    private async Task<bool> RunCleanupSliceAsync(
        CleanupJob job,
        Guid? accountId,
        CancellationToken cancellationToken)
    {
        if (job.Finished)
        {
            return false;
        }

        if (accountId is null || _dbFactory.BoundAccountId != accountId)
        {
            job.Reset();
            return false;
        }

        await _dbFactory.WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var db = _dbFactory.CreateDbContext(accountId.Value);

        if (!job.AgeDone)
        {
            var deleted = await DeleteGlobalAgeSliceAsync(db, cancellationToken).ConfigureAwait(false);
            if (deleted < EvictionDeleteBatch)
            {
                job.AgeDone = true;
            }

            return true;
        }

        if (!job.RoomsLoaded)
        {
            // Single index-only pass over IX_messages_room_seq_id to locate ONLY rooms exceeding the per-room cap.
            job.Rooms = await db.Messages
                .AsNoTracking()
                .GroupBy(m => m.RoomId)
                .Where(g => g.Count() > MaxMessagesPerRoom)
                .Select(g => g.Key)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            job.RoomsLoaded = true;
            job.Index = 0;
            if (job.Rooms.Count > 0)
            {
                return true;
            }

            job.InFileSize = true;
        }

        if (!job.InFileSize)
        {
            if (job.Index >= job.Rooms.Count)
            {
                job.InFileSize = true;
                return true;
            }

            var roomId = job.Rooms[job.Index];
            var trimmed = await DeleteCountSliceAsync(db, roomId, cancellationToken).ConfigureAwait(false);
            if (trimmed < EvictionDeleteBatch)
            {
                job.Index++;
            }

            return true;
        }

        if (!await ExceedsSoftCapAsync(db, cancellationToken).ConfigureAwait(false))
        {
            job.Finished = true;
            return false;
        }

        var dropped = await DeleteGlobalAgeSliceAsync(db, cancellationToken).ConfigureAwait(false);
        if (dropped < EvictionDeleteBatch)
        {
            job.Finished = true;
            return false;
        }

        return true;
    }

    private static async Task<bool> ExceedsSoftCapAsync(SolarWinDbContext db, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connection = db.Database.GetDbConnection();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT (p.page_count - f.freelist_count) * s.page_size
                FROM pragma_page_count() p, pragma_freelist_count() f, pragma_page_size() s;
                """;
            var liveBytes = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            if (liveBytes > SoftDbMaxBytes)
            {
                return true;
            }

            if (!File.Exists(connection.DataSource + "-wal"))
            {
                return false;
            }

            command.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
            await using var checkpoint = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await checkpoint.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            // Count only frames still needed by the WAL. A checkpointed WAL can keep
            // its allocated file size and reuse those frames on the next write.
            var frames = Math.Max(0, checkpoint.GetInt64(1) - checkpoint.GetInt64(2));
            await checkpoint.DisposeAsync().ConfigureAwait(false);
            command.CommandText = "PRAGMA page_size;";
            var pageSize = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            return liveBytes + frames * pageSize > SoftDbMaxBytes;
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private static async Task<int> DeleteAgedSliceAsync(
        SolarWinDbContext db,
        Guid roomId,
        CancellationToken cancellationToken)
    {
        var cutoff = DateTimeOffset.UtcNow - MaxMessageAge;
        var cutoffText = cutoff.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        var oldIds = await db.Messages
            .FromSql($"""
                SELECT * FROM chat_messages
                WHERE RoomId = {roomId.ToString("D").ToUpperInvariant()}
                  AND julianday(COALESCE(CreatedAt, SyncedAt)) < julianday({cutoffText})
                """)
            .AsNoTracking()
            .OrderBy(m => m.RoomSequence)
            .ThenBy(m => m.MessageId)
            .Select(m => m.RowId)
            .Take(EvictionDeleteBatch)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (oldIds.Count == 0)
        {
            return 0;
        }

        DetachTrackedMessages(db, oldIds);
        await db.Messages
            .Where(m => oldIds.Contains(m.RowId))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        return oldIds.Count;
    }

    private static async Task<int> DeleteCountSliceAsync(
        SolarWinDbContext db,
        Guid roomId,
        CancellationToken cancellationToken)
    {
        var total = await db.Messages.CountAsync(m => m.RoomId == roomId, cancellationToken)
            .ConfigureAwait(false);
        var excess = total - MaxMessagesPerRoom;
        if (excess <= 0)
        {
            return 0;
        }

        var take = Math.Min(excess, EvictionDeleteBatch);
        var oldest = await db.Messages
            .IgnoreAutoIncludes()
            .AsNoTracking()
            .Where(m => m.RoomId == roomId)
            .OrderBy(m => m.RoomSequence)
            .ThenBy(m => m.MessageId)
            .Select(m => m.RowId)
            .Take(take)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (oldest.Count == 0)
        {
            return 0;
        }

        DetachTrackedMessages(db, oldest);
        await db.MessagePayloads
            .Where(p => oldest.Contains(p.RowId))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        await db.Messages
            .Where(m => oldest.Contains(m.RowId))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        return oldest.Count;
    }

    private static async Task<int> DeleteGlobalAgeSliceAsync(
        SolarWinDbContext db,
        CancellationToken cancellationToken)
    {
        var cutoff = DateTimeOffset.UtcNow - MaxMessageAge;
        var cutoffUnixMs = cutoff.ToUnixTimeMilliseconds();

        // Fast O(log N) integer B-Tree range seek via IX_messages_effective_time.
        var oldIds = await db.Messages
            .IgnoreAutoIncludes()
            .AsNoTracking()
            .Where(m => m.EffectiveTimeUnixMs > 0 && m.EffectiveTimeUnixMs < cutoffUnixMs)
            .OrderBy(m => m.EffectiveTimeUnixMs)
            .Select(m => m.RowId)
            .Take(EvictionDeleteBatch)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (oldIds.Count < EvictionDeleteBatch)
        {
            // Fallback only for rows inserted directly without EffectiveTimeUnixMs (= 0),
            // still seeking the EffectiveTimeUnixMs = 0 prefix of IX_messages_effective_time.
            var remaining = EvictionDeleteBatch - oldIds.Count;
            var cutoffText = cutoff.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            var legacyIds = await db.Messages
                .FromSql($"""
                    SELECT * FROM chat_messages
                    WHERE EffectiveTimeUnixMs = 0
                      AND julianday(COALESCE(CreatedAt, SyncedAt)) < julianday({cutoffText})
                    """)
                .IgnoreAutoIncludes()
                .AsNoTracking()
                .OrderBy(m => m.RoomSequence)
                .Select(m => m.RowId)
                .Take(remaining)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (legacyIds.Count > 0)
            {
                oldIds.AddRange(legacyIds);
            }
        }

        if (oldIds.Count == 0)
        {
            return 0;
        }

        DetachTrackedMessages(db, oldIds);
        await db.MessagePayloads
            .Where(p => oldIds.Contains(p.RowId))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        await db.Messages
            .Where(m => oldIds.Contains(m.RowId))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        return oldIds.Count;
    }

    private static async Task<MessageBatchIndex> PrefetchBatchRowsAsync(
        SolarWinDbContext db,
        IReadOnlyList<ChatWriteOp> batch,
        CancellationToken cancellationToken)
    {
        var roomIds = new HashSet<Guid>();
        var messagesByRoom = new Dictionary<Guid, HashSet<Guid>>();
        var clientsByRoom = new Dictionary<Guid, HashSet<string>>();

        void AddMessageIdentity(Guid roomId, Guid messageId, string? clientMessageId)
        {
            // Upsert and delete both no-op when the room id is missing, so there is nothing to prefetch.
            if (roomId == Guid.Empty)
            {
                return;
            }

            roomIds.Add(roomId);
            if (messageId != Guid.Empty)
            {
                if (!messagesByRoom.TryGetValue(roomId, out var ids))
                {
                    messagesByRoom[roomId] = ids = [];
                }

                ids.Add(messageId);
            }

            if (!string.IsNullOrWhiteSpace(clientMessageId))
            {
                if (!clientsByRoom.TryGetValue(roomId, out var ids))
                {
                    clientsByRoom[roomId] = ids = new HashSet<string>(StringComparer.Ordinal);
                }

                ids.Add(clientMessageId);
            }
        }

        void AddMessage(Guid requestedRoomId, SnChatMessage message)
        {
            var roomId = requestedRoomId != Guid.Empty ? requestedRoomId : message.ChatRoomId;
            AddMessageIdentity(roomId, message.Id, message.ClientMessageId);
        }

        foreach (var op in batch)
        {
            switch (op)
            {
                case UpsertMessageOp one:
                    AddMessage(one.RoomId, one.Message);
                    break;
                case UpsertMessagesBatchOp many:
                    foreach (var message in many.Messages) AddMessage(many.RoomId, message);
                    break;
                case DeleteMessageOp delete:
                    if (delete.RoomId != Guid.Empty)
                    {
                        roomIds.Add(delete.RoomId);
                    }

                    AddMessageIdentity(delete.RoomId, delete.MessageId, delete.ClientMessageId);

                    break;
                case UpsertRoomOp room when room.Room.Id != Guid.Empty:
                    roomIds.Add(room.Room.Id);
                    break;
                case UpsertRoomsBatchOp rooms:
                    foreach (var (room, _) in rooms.Rooms)
                        if (room.Id != Guid.Empty) roomIds.Add(room.Id);
                    break;
                case UpdateRoomReadOp read when read.RoomId != Guid.Empty:
                    roomIds.Add(read.RoomId);
                    break;
                case MarkRoomsReadOp readAll:
                    foreach (var (roomId, _) in readAll.Rooms) roomIds.Add(roomId);
                    break;
                case UpdateRoomPreviewOp preview when preview.RoomId != Guid.Empty:
                    roomIds.Add(preview.RoomId);
                    break;
            }
        }

        var roomIdList = roomIds.ToArray();
        foreach (var chunk in roomIdList.Chunk(400))
        {
            await db.Rooms.Where(r => chunk.Contains(r.RoomId))
                .LoadAsync(cancellationToken).ConfigureAwait(false);
        }

        // Prefetch ONLY narrow hot chat_messages rows (IgnoreAutoIncludes().AsNoTracking()):
        // skips loading ~11 KB chat_message_payloads and skips EF ChangeTracker registration.
        var index = new MessageBatchIndex();
        foreach (var (roomId, ids) in messagesByRoom)
        {
            foreach (var chunk in ids.Chunk(400))
            {
                var idChunk = chunk;
                var scopedRoomId = roomId;
                var hotRows = await db.Messages
                    .IgnoreAutoIncludes()
                    .AsNoTracking()
                    .Where(message => message.RoomId == scopedRoomId
                                      && message.MessageId != Guid.Empty
                                      && idChunk.Contains(message.MessageId))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                foreach (var row in hotRows)
                {
                    index.Add(row);
                }
            }
        }

        foreach (var (roomId, ids) in clientsByRoom)
        {
            foreach (var chunk in ids.Chunk(400))
            {
                var idChunk = chunk;
                var scopedRoomId = roomId;
                var hotRows = await db.Messages
                    .IgnoreAutoIncludes()
                    .AsNoTracking()
                    .Where(message => message.RoomId == scopedRoomId
                                      && message.ClientMessageId != null
                                      && message.ClientMessageId != ""
                                      && idChunk.Contains(message.ClientMessageId))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                foreach (var row in hotRows)
                {
                    index.Add(row);
                }
            }
        }

        return index;
    }

    private static void UpsertRoom(
        SolarWinDbContext db,
        Dictionary<Guid, ChatRoomEntity> roomIndex,
        SnChatRoom room,
        ChatSummaryResponse? summary,
        ChatMessageSource source,
        long? lastReadSequence)
    {
        if (room.Id == Guid.Empty)
        {
            return;
        }

        if (!roomIndex.TryGetValue(room.Id, out var existing))
        {
            var created = ChatRoomMapper.ToEntity(room, summary, source, lastReadSequence);
            db.Rooms.Add(created);
            roomIndex[room.Id] = created;
        }
        else
        {
            // Do not regress LastReadSequence on full pull unless server provides a higher value.
            var keepRead = existing.LastReadSequence;
            ChatRoomMapper.UpdateEntity(existing, room, summary, source, lastReadSequence);
            if (lastReadSequence is null || lastReadSequence < keepRead)
            {
                existing.LastReadSequence = keepRead;
            }

            existing.DeletedAt = null;
        }
    }

    private static async Task UpsertRoomsBatchAsync(
        SolarWinDbContext db,
        Dictionary<Guid, ChatRoomEntity> roomIndex,
        UpsertRoomsBatchOp batch,
        CancellationToken cancellationToken)
    {
        var serverIds = new HashSet<Guid>();
        foreach (var (room, summary) in batch.Rooms)
        {
            if (room.Id == Guid.Empty)
            {
                continue;
            }

            serverIds.Add(room.Id);
            UpsertRoom(db, roomIndex, room, summary, batch.Source, lastReadSequence: null);
        }

        if (!batch.RemoveMissing)
        {
            return;
        }

        if (serverIds.Count == 0)
        {
            // Guard against malformed non-empty payloads whose IDs all parsed as Guid.Empty,
            // while removing stale local rows when the authoritative server list genuinely became empty.
            if (batch.Rooms.Count > 0)
            {
                return;
            }

            foreach (var entry in db.ChangeTracker.Entries<ChatRoomEntity>().ToList())
            {
                roomIndex.Remove(entry.Entity.RoomId);
                entry.State = EntityState.Detached;
            }

            await db.Rooms
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        // Hard-delete missing list rows (message history untouched).
        foreach (var entry in db.ChangeTracker.Entries<ChatRoomEntity>().ToList())
        {
            if (!serverIds.Contains(entry.Entity.RoomId))
            {
                roomIndex.Remove(entry.Entity.RoomId);
                entry.State = EntityState.Detached;
            }
        }

        await db.Rooms
            .Where(r => !serverIds.Contains(r.RoomId))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private static void UpdateRoomRead(Dictionary<Guid, ChatRoomEntity> roomIndex, UpdateRoomReadOp op)
    {
        if (op.RoomId == Guid.Empty || !roomIndex.TryGetValue(op.RoomId, out var row))
        {
            return;
        }

        row.UnreadCount = Math.Max(0, op.UnreadCount);
        if (op.LastReadSequence > row.LastReadSequence)
        {
            row.LastReadSequence = op.LastReadSequence;
        }

        row.SyncedAt = DateTimeOffset.UtcNow;
    }

    private static void ApplyReadBoundaries(Dictionary<Guid, ChatRoomEntity> roomIndex, MarkRoomsReadOp op)
    {
        foreach (var (roomId, sequence) in op.Rooms)
        {
            if (!roomIndex.TryGetValue(roomId, out var row))
            {
                continue;
            }

            row.LastReadSequence = Math.Max(row.LastReadSequence, sequence);
            if ((row.LastMessageSequence ?? 0) <= sequence
                && (row.LastMessageAt is not { } messageTime || messageTime <= op.RequestedAt))
            {
                row.UnreadCount = 0;
            }
            row.SyncedAt = DateTimeOffset.UtcNow;
        }
    }

    private static void UpdateRoomPreviewIfNewer(
        Dictionary<Guid, ChatRoomEntity> roomIndex,
        Guid roomId,
        SnChatMessage message)
    {
        if (roomId == Guid.Empty || message is null || !roomIndex.TryGetValue(roomId, out var row))
        {
            return;
        }

        // Skip older history pages / out-of-order WS so we do not thrash preview on LoadMore.
        if (message.RoomSequence > 0
            && row.LastMessageSequence is { } curSeq
            && message.RoomSequence < curSeq)
        {
            return;
        }

        if (message.RoomSequence > 0
            && row.LastMessageSequence == message.RoomSequence
            && row.LastMessageId is { } curId
            && message.Id != Guid.Empty
            && message.Id != curId
            && string.CompareOrdinal(message.Id.ToString("N"), curId.ToString("N")) < 0)
        {
            return;
        }

        if (message.CreatedAt is { } created
            && row.LastMessageAt is { } lastAt
            && message.RoomSequence <= 0
            && created < lastAt)
        {
            return;
        }

        UpdateRoomPreviewCore(
            row,
            new UpdateRoomPreviewOp(
                roomId,
                message,
                UnreadCount: null,
                LastActivity: message.CreatedAt ?? DateTimeOffset.UtcNow));
    }

    private static void UpdateRoomPreview(Dictionary<Guid, ChatRoomEntity> roomIndex, UpdateRoomPreviewOp op)
    {
        if (op.RoomId == Guid.Empty || !roomIndex.TryGetValue(op.RoomId, out var row))
        {
            // Room list may not be hydrated yet; skip preview-only update.
            return;
        }

        UpdateRoomPreviewCore(row, op);
    }

    private static void UpdateRoomPreviewCore(ChatRoomEntity row, UpdateRoomPreviewOp op)
    {

        var previousSequence = row.LastMessageSequence ?? 0;
        var previousActivity = row.LastActivity;
        var previousUnread = row.UnreadCount;
        var readThrough = row.LastReadSequence;
        var incomingSeq = op.MessageSequence > 0
            ? op.MessageSequence
            : op.LastMessage?.RoomSequence ?? 0;
        var changedAt = op.ChangedAt ?? (op.LastMessage is null ? null : op.LastActivity);
        if (op.LastMessage is not null
            && op.LastMessage.RoomSequence > 0
            && previousSequence > 0
            && op.LastMessage.RoomSequence < previousSequence)
        {
            return;
        }

        if (op.UnreadCount is { } unread)
        {
            var raisesUnread = unread > previousUnread;
            var coveredByRead = incomingSeq > 0 && incomingSeq <= readThrough;
            var olderChange = changedAt is { } at
                && previousActivity >= at
                && incomingSeq <= previousSequence;
            if (!(raisesUnread && (coveredByRead || olderChange)))
            {
                row.UnreadCount = Math.Max(0, unread);
            }
        }

        if (op.LastMessage is not null)
        {
            ChatRoomMapper.ApplyLastMessage(row, op.LastMessage);
        }

        if (op.LastActivity is { } act && act > row.LastActivity)
        {
            row.LastActivity = act;
            row.LastActivityUnixMs = ChatRoomEntity.ToUnixMilliseconds(act);
        }
        else if (row.LastActivityUnixMs == 0 && row.LastActivity != default)
        {
            row.LastActivityUnixMs = ChatRoomEntity.ToUnixMilliseconds(row.LastActivity);
        }

        row.SyncedAt = DateTimeOffset.UtcNow;
    }

    private static async Task<SnChatMessage?> UpsertOneAsync(
        SolarWinDbContext db,
        MessageBatchIndex index,
        Action<ChatMessageEntity> enqueueNativeWrite,
        Action<Guid> discardBufferedRow,
        Guid roomId,
        SnChatMessage message,
        ChatMessageSource source,
        CancellationToken cancellationToken)
    {
        if (message is null || message.Id == Guid.Empty && string.IsNullOrWhiteSpace(message.ClientMessageId))
        {
            return null;
        }

        var effectiveRoom = roomId != Guid.Empty ? roomId : message.ChatRoomId;
        if (effectiveRoom == Guid.Empty)
        {
            return null;
        }

        var existing = index.Find(effectiveRoom, message);
        if (existing is null)
        {
            if (message.DeletedAt is { } deleted)
            {
                message = ChatMessageMapper.RetractedMessage(message, deleted);
            }

            var row = ChatMessageMapper.ToEntity(message, effectiveRoom, source);
            index.Add(row);
            enqueueNativeWrite(row);
            return message;
        }

        if (existing.MessageId != Guid.Empty && message.Id == Guid.Empty)
        {
            return null;
        }

        if (existing.DeletedAt is not null && existing.RoomSequence > 0 && message.DeletedAt is null)
        {
            return null;
        }

        // Fast nanosecond fingerprint check before touching ~11 KB cold PayloadJson or JSON serializer!
        var incomingFingerprint = ChatMessageMapper.ComputeFastDtoFingerprint(message, effectiveRoom);
        if (existing.DeletedAt is null
            && message.DeletedAt is null
            && existing.MessageId != Guid.Empty
            && existing.MessageId == message.Id
            && existing.PayloadHash != 0
            && existing.PayloadHash == incomingFingerprint
            && existing.RoomSequence == message.RoomSequence
            && existing.CreatedAt == message.CreatedAt
            && existing.UpdatedAt == message.UpdatedAt
            && string.Equals(existing.Content, message.Content, StringComparison.Ordinal)
            && existing.IsEncrypted == message.IsEncrypted)
        {
            return null;
        }

        // Lazy-load cold PayloadJson ONLY for this single mutating row when not yet hydrated in memory.
        if (existing.ColdPayload is null && string.IsNullOrEmpty(existing.HotPayloadJson))
        {
            existing.ColdPayload = await db.MessagePayloads
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.RowId == existing.RowId, cancellationToken)
                .ConfigureAwait(false);
        }

        if (existing.DeletedAt is null
            && message.DeletedAt is null
            && existing.MessageId != Guid.Empty
            && existing.MessageId == message.Id
            && ChatMessageMapper.IsPersistedStateUnchanged(existing, message, effectiveRoom, out _))
        {
            if (existing.PayloadHash == 0)
            {
                existing.PayloadHash = incomingFingerprint;
            }
            return null;
        }

        var previous = ChatMessageMapper.ToDto(existing);
        var merged = ChatMessageMapper.MergeExistingMessage(previous, message, source);
        if (ReferenceEquals(previous, merged))
        {
            return null;
        }

        if (ChatMessageMapper.IsPersistedStateUnchanged(existing, merged, effectiveRoom, out var nextPayload))
        {
            return null;
        }

        index.Remove(existing);
        ChatMessageMapper.UpdateEntity(existing, merged, effectiveRoom, source, syncedAt: null, preSerializedPayload: nextPayload);
        foreach (var superseded in index.EvictConflictingOtherRows(existing))
        {
            discardBufferedRow(superseded.RowId);
        }

        index.Add(existing);
        enqueueNativeWrite(existing);
        return merged;
    }

    private static async Task EnsurePayloadCleanupTriggerAsync(
        SolarWinDbContext db,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        CancellationToken cancellationToken)
    {
        var conn = db.Database.GetDbConnection();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions.GetDbTransaction(transaction);
        cmd.CommandText = Migrations.SplitChatMessagePayloadsAndUnixTimeIndexes.CreatePayloadCleanupTriggerSql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Native prepared SQLite batch upsert bypassing EF Core ChangeTracker for high-volume message writes.
    /// Reuses a single compiled INSERT ... ON CONFLICT(RowId) DO UPDATE statement for <c>chat_messages</c>
    /// and a single compiled statement for <c>chat_message_payloads</c>.
    /// </summary>
    private static async Task FlushNativeMessageBatchAsync(
        SolarWinDbContext db,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        IReadOnlyList<ChatMessageEntity> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var conn = (Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection();
        var tx = (Microsoft.Data.Sqlite.SqliteTransaction)Microsoft.EntityFrameworkCore.Storage
            .DbContextTransactionExtensions.GetDbTransaction(transaction);

        await using var hotCmd = conn.CreateCommand();
        hotCmd.Transaction = tx;
        hotCmd.CommandText = """
            INSERT INTO chat_messages (
                RowId, MessageId, RoomId, RoomSequence,
                CreatedAt, CreatedAtUnixMs, EffectiveTimeUnixMs, UpdatedAt, DeletedAt,
                Type, Content, SenderId, SenderAccountId, SenderDisplayName,
                ClientMessageId, IsEncrypted, RepliedMessageId, ForwardedMessageId,
                Ciphertext, EncryptionHeader, EncryptionSignature,
                EncryptionScheme, EncryptionEpoch, EncryptionMessageType, Nonce,
                PayloadHash, PayloadJson, SyncedAt, Source
            ) VALUES (
                @rowId, @msgId, @roomId, @seq,
                @createdAt, @createdUnix, @effectiveUnix, @updatedAt, @deletedAt,
                @type, @content, @senderId, @senderAccount, @senderDisplay,
                @clientId, @isEnc, @repliedId, @forwardedId,
                @cipher, @encHeader, @encSig,
                @encScheme, @encEpoch, @encMsgType, @nonce,
                @payloadHash, @hotPayload, @syncedAt, @source
            )
            ON CONFLICT(RowId) DO UPDATE SET
                MessageId = excluded.MessageId,
                RoomId = excluded.RoomId,
                RoomSequence = excluded.RoomSequence,
                CreatedAt = excluded.CreatedAt,
                CreatedAtUnixMs = excluded.CreatedAtUnixMs,
                EffectiveTimeUnixMs = excluded.EffectiveTimeUnixMs,
                UpdatedAt = excluded.UpdatedAt,
                DeletedAt = excluded.DeletedAt,
                Type = excluded.Type,
                Content = excluded.Content,
                SenderId = excluded.SenderId,
                SenderAccountId = excluded.SenderAccountId,
                SenderDisplayName = excluded.SenderDisplayName,
                ClientMessageId = excluded.ClientMessageId,
                IsEncrypted = excluded.IsEncrypted,
                RepliedMessageId = excluded.RepliedMessageId,
                ForwardedMessageId = excluded.ForwardedMessageId,
                Ciphertext = excluded.Ciphertext,
                EncryptionHeader = excluded.EncryptionHeader,
                EncryptionSignature = excluded.EncryptionSignature,
                EncryptionScheme = excluded.EncryptionScheme,
                EncryptionEpoch = excluded.EncryptionEpoch,
                EncryptionMessageType = excluded.EncryptionMessageType,
                Nonce = excluded.Nonce,
                PayloadHash = excluded.PayloadHash,
                PayloadJson = excluded.PayloadJson,
                SyncedAt = excluded.SyncedAt,
                Source = excluded.Source;
            """;

        var pRowId = hotCmd.Parameters.Add("@rowId", Microsoft.Data.Sqlite.SqliteType.Text);
        var pMsgId = hotCmd.Parameters.Add("@msgId", Microsoft.Data.Sqlite.SqliteType.Text);
        var pRoomId = hotCmd.Parameters.Add("@roomId", Microsoft.Data.Sqlite.SqliteType.Text);
        var pSeq = hotCmd.Parameters.Add("@seq", Microsoft.Data.Sqlite.SqliteType.Integer);
        var pCreatedAt = hotCmd.Parameters.Add("@createdAt", Microsoft.Data.Sqlite.SqliteType.Text);
        var pCreatedUnix = hotCmd.Parameters.Add("@createdUnix", Microsoft.Data.Sqlite.SqliteType.Integer);
        var pEffectiveUnix = hotCmd.Parameters.Add("@effectiveUnix", Microsoft.Data.Sqlite.SqliteType.Integer);
        var pUpdatedAt = hotCmd.Parameters.Add("@updatedAt", Microsoft.Data.Sqlite.SqliteType.Text);
        var pDeletedAt = hotCmd.Parameters.Add("@deletedAt", Microsoft.Data.Sqlite.SqliteType.Text);
        var pType = hotCmd.Parameters.Add("@type", Microsoft.Data.Sqlite.SqliteType.Text);
        var pContent = hotCmd.Parameters.Add("@content", Microsoft.Data.Sqlite.SqliteType.Text);
        var pSenderId = hotCmd.Parameters.Add("@senderId", Microsoft.Data.Sqlite.SqliteType.Text);
        var pSenderAccount = hotCmd.Parameters.Add("@senderAccount", Microsoft.Data.Sqlite.SqliteType.Text);
        var pSenderDisplay = hotCmd.Parameters.Add("@senderDisplay", Microsoft.Data.Sqlite.SqliteType.Text);
        var pClientId = hotCmd.Parameters.Add("@clientId", Microsoft.Data.Sqlite.SqliteType.Text);
        var pIsEnc = hotCmd.Parameters.Add("@isEnc", Microsoft.Data.Sqlite.SqliteType.Integer);
        var pRepliedId = hotCmd.Parameters.Add("@repliedId", Microsoft.Data.Sqlite.SqliteType.Text);
        var pForwardedId = hotCmd.Parameters.Add("@forwardedId", Microsoft.Data.Sqlite.SqliteType.Text);
        var pCipher = hotCmd.Parameters.Add("@cipher", Microsoft.Data.Sqlite.SqliteType.Blob);
        var pEncHeader = hotCmd.Parameters.Add("@encHeader", Microsoft.Data.Sqlite.SqliteType.Blob);
        var pEncSig = hotCmd.Parameters.Add("@encSig", Microsoft.Data.Sqlite.SqliteType.Blob);
        var pEncScheme = hotCmd.Parameters.Add("@encScheme", Microsoft.Data.Sqlite.SqliteType.Text);
        var pEncEpoch = hotCmd.Parameters.Add("@encEpoch", Microsoft.Data.Sqlite.SqliteType.Integer);
        var pEncMsgType = hotCmd.Parameters.Add("@encMsgType", Microsoft.Data.Sqlite.SqliteType.Text);
        var pNonce = hotCmd.Parameters.Add("@nonce", Microsoft.Data.Sqlite.SqliteType.Text);
        var pPayloadHash = hotCmd.Parameters.Add("@payloadHash", Microsoft.Data.Sqlite.SqliteType.Integer);
        var pHotPayload = hotCmd.Parameters.Add("@hotPayload", Microsoft.Data.Sqlite.SqliteType.Text);
        var pSyncedAt = hotCmd.Parameters.Add("@syncedAt", Microsoft.Data.Sqlite.SqliteType.Text);
        var pSource = hotCmd.Parameters.Add("@source", Microsoft.Data.Sqlite.SqliteType.Integer);
        hotCmd.Prepare();

        await using var coldUpsertCmd = conn.CreateCommand();
        coldUpsertCmd.Transaction = tx;
        coldUpsertCmd.CommandText = """
            INSERT INTO chat_message_payloads (RowId, PayloadJson)
            VALUES (@cRowId, @cPayload)
            ON CONFLICT(RowId) DO UPDATE SET PayloadJson = excluded.PayloadJson;
            """;
        var pColdRowId = coldUpsertCmd.Parameters.Add("@cRowId", Microsoft.Data.Sqlite.SqliteType.Text);
        var pColdPayload = coldUpsertCmd.Parameters.Add("@cPayload", Microsoft.Data.Sqlite.SqliteType.Text);
        coldUpsertCmd.Prepare();

        await using var coldDeleteCmd = conn.CreateCommand();
        coldDeleteCmd.Transaction = tx;
        coldDeleteCmd.CommandText = "DELETE FROM chat_message_payloads WHERE RowId = @dRowId;";
        var pDelRowId = coldDeleteCmd.Parameters.Add("@dRowId", Microsoft.Data.Sqlite.SqliteType.Text);

        // Guard against dual-row uniqueness collision when an optimistic local row (MessageId = Empty, ClientMessageId = X)
        // and a server row (MessageId = M, ClientMessageId = NULL) both existed prior to receiving (MessageId = M, ClientMessageId = X).
        await using var dedupClientCmd = conn.CreateCommand();
        dedupClientCmd.Transaction = tx;
        dedupClientCmd.CommandText = """
            DELETE FROM chat_messages
            WHERE RoomId = @dcRoom AND ClientMessageId IS NOT NULL AND ClientMessageId != '' AND ClientMessageId = @dcClient AND RowId != @dcKeep;
            """;
        var pDcRoom = dedupClientCmd.Parameters.Add("@dcRoom", Microsoft.Data.Sqlite.SqliteType.Text);
        var pDcClient = dedupClientCmd.Parameters.Add("@dcClient", Microsoft.Data.Sqlite.SqliteType.Text);
        var pDcKeep = dedupClientCmd.Parameters.Add("@dcKeep", Microsoft.Data.Sqlite.SqliteType.Text);
        dedupClientCmd.Prepare();

        await using var dedupMsgCmd = conn.CreateCommand();
        dedupMsgCmd.Transaction = tx;
        dedupMsgCmd.CommandText = """
            DELETE FROM chat_messages
            WHERE RoomId = @dmRoom AND MessageId != '00000000-0000-0000-0000-000000000000' AND MessageId = @dmMsg AND RowId != @dmKeep;
            """;
        var pDmRoom = dedupMsgCmd.Parameters.Add("@dmRoom", Microsoft.Data.Sqlite.SqliteType.Text);
        var pDmMsg = dedupMsgCmd.Parameters.Add("@dmMsg", Microsoft.Data.Sqlite.SqliteType.Text);
        var pDmKeep = dedupMsgCmd.Parameters.Add("@dmKeep", Microsoft.Data.Sqlite.SqliteType.Text);
        dedupMsgCmd.Prepare();

        static object BoxText(string? s) => s is null ? DBNull.Value : s;
        static object BoxGuid(Guid? g) => g is { } v ? v.ToString("D").ToUpperInvariant() : DBNull.Value;
        static object BoxTime(DateTimeOffset? t) => t is { } v ? FormatEfDateTimeOffset(v) : DBNull.Value;
        static object BoxLong(long? l) => l is { } v ? v : DBNull.Value;
        static object BoxBlob(byte[]? b) => b is null ? DBNull.Value : b;

        for (var i = 0; i < rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var r = rows[i];
            var rowIdText = r.RowId.ToString("D").ToUpperInvariant();
            var roomIdText = r.RoomId.ToString("D").ToUpperInvariant();
            var msgIdText = r.MessageId.ToString("D").ToUpperInvariant();

            if (!string.IsNullOrEmpty(r.ClientMessageId))
            {
                pDcRoom.Value = roomIdText;
                pDcClient.Value = r.ClientMessageId;
                pDcKeep.Value = rowIdText;
                await dedupClientCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (r.MessageId != Guid.Empty)
            {
                pDmRoom.Value = roomIdText;
                pDmMsg.Value = msgIdText;
                pDmKeep.Value = rowIdText;
                await dedupMsgCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            pRowId.Value = rowIdText;
            pMsgId.Value = msgIdText;
            pRoomId.Value = roomIdText;
            pSeq.Value = r.RoomSequence;
            pCreatedAt.Value = BoxTime(r.CreatedAt);
            pCreatedUnix.Value = BoxLong(r.CreatedAtUnixMs);
            pEffectiveUnix.Value = r.EffectiveTimeUnixMs;
            pUpdatedAt.Value = BoxTime(r.UpdatedAt);
            pDeletedAt.Value = BoxTime(r.DeletedAt);
            pType.Value = BoxText(r.Type);
            pContent.Value = BoxText(r.Content);
            pSenderId.Value = r.SenderId.ToString("D").ToUpperInvariant();
            pSenderAccount.Value = BoxText(r.SenderAccountId);
            pSenderDisplay.Value = BoxText(r.SenderDisplayName);
            pClientId.Value = BoxText(r.ClientMessageId);
            pIsEnc.Value = r.IsEncrypted ? 1 : 0;
            pRepliedId.Value = BoxGuid(r.RepliedMessageId);
            pForwardedId.Value = BoxGuid(r.ForwardedMessageId);
            pCipher.Value = BoxBlob(r.Ciphertext);
            pEncHeader.Value = BoxBlob(r.EncryptionHeader);
            pEncSig.Value = BoxBlob(r.EncryptionSignature);
            pEncScheme.Value = BoxText(r.EncryptionScheme);
            pEncEpoch.Value = BoxLong(r.EncryptionEpoch);
            pEncMsgType.Value = BoxText(r.EncryptionMessageType);
            pNonce.Value = BoxText(r.Nonce);
            pPayloadHash.Value = r.PayloadHash;
            pHotPayload.Value = BoxText(r.HotPayloadJson);
            pSyncedAt.Value = FormatEfDateTimeOffset(r.SyncedAt);
            pSource.Value = (int)r.Source;

            await hotCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            var coldJson = r.ColdPayload?.PayloadJson;
            if (!string.IsNullOrEmpty(coldJson))
            {
                pColdRowId.Value = rowIdText;
                pColdPayload.Value = coldJson;
                await coldUpsertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                pDelRowId.Value = rowIdText;
                await coldDeleteCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static string FormatEfDateTimeOffset(DateTimeOffset value)
        => (value.Ticks % TimeSpan.TicksPerSecond) == 0
            ? value.ToString(@"yyyy\-MM\-dd HH\:mm\:sszzz", CultureInfo.InvariantCulture)
            : value.ToString(@"yyyy\-MM\-dd HH\:mm\:ss\.FFFFFFFzzz", CultureInfo.InvariantCulture);

    private sealed class MessageBatchIndex
    {
        private readonly Dictionary<(Guid Room, Guid Message), ChatMessageEntity> _messages = [];
        private readonly Dictionary<(Guid Room, string Client), ChatMessageEntity> _clients = [];

        public ChatMessageEntity? Find(Guid roomId, SnChatMessage message)
        {
            if (message.Id != Guid.Empty && _messages.TryGetValue((roomId, message.Id), out var row))
            {
                return row;
            }

            return !string.IsNullOrWhiteSpace(message.ClientMessageId)
                ? _clients.GetValueOrDefault((roomId, message.ClientMessageId))
                : null;
        }

        public void Add(ChatMessageEntity row)
        {
            if (row.MessageId != Guid.Empty) _messages[(row.RoomId, row.MessageId)] = row;
            if (!string.IsNullOrWhiteSpace(row.ClientMessageId)) _clients[(row.RoomId, row.ClientMessageId)] = row;
        }

        public void Remove(ChatMessageEntity row)
        {
            if (row.MessageId != Guid.Empty) _messages.Remove((row.RoomId, row.MessageId));
            if (!string.IsNullOrWhiteSpace(row.ClientMessageId)) _clients.Remove((row.RoomId, row.ClientMessageId));
        }

        public List<ChatMessageEntity> EvictConflictingOtherRows(ChatMessageEntity winner)
        {
            var evicted = new List<ChatMessageEntity>(2);
            if (winner.MessageId != Guid.Empty
                && _messages.TryGetValue((winner.RoomId, winner.MessageId), out var byMsg)
                && byMsg.RowId != winner.RowId)
            {
                Remove(byMsg);
                evicted.Add(byMsg);
            }

            if (!string.IsNullOrWhiteSpace(winner.ClientMessageId)
                && _clients.TryGetValue((winner.RoomId, winner.ClientMessageId), out var byClient)
                && byClient.RowId != winner.RowId)
            {
                Remove(byClient);
                if (!evicted.Contains(byClient))
                {
                    evicted.Add(byClient);
                }
            }

            return evicted;
        }

        public void RemoveMatching(Guid roomId, Guid messageId, string? clientMessageId)
        {
            if (roomId == Guid.Empty) return;
            if (messageId != Guid.Empty && _messages.Remove((roomId, messageId), out var removedById))
            {
                if (!string.IsNullOrWhiteSpace(removedById.ClientMessageId))
                {
                    _clients.Remove((roomId, removedById.ClientMessageId));
                }
            }

            if (!string.IsNullOrWhiteSpace(clientMessageId) && _clients.Remove((roomId, clientMessageId), out var removedByClient))
            {
                if (removedByClient.MessageId != Guid.Empty)
                {
                    _messages.Remove((roomId, removedByClient.MessageId));
                }
            }
        }

        public void RemoveRoom(Guid roomId)
        {
            if (roomId == Guid.Empty) return;
            foreach (var key in _messages.Keys.Where(k => k.Room == roomId).ToList())
            {
                _messages.Remove(key);
            }

            foreach (var key in _clients.Keys.Where(k => k.Room == roomId).ToList())
            {
                _clients.Remove(key);
            }
        }
    }

    private static async Task DeleteMessageAsync(
        SolarWinDbContext db,
        DeleteMessageOp del,
        CancellationToken cancellationToken)
    {
        if (del.RoomId == Guid.Empty)
        {
            return;
        }

        if (del.MessageId != Guid.Empty)
        {
            DetachTrackedMessages(db, del.RoomId, del.MessageId, clientMessageId: null);
            await db.Messages
                .Where(m => m.RoomId == del.RoomId
                            && m.MessageId != Guid.Empty
                            && m.MessageId == del.MessageId)
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(del.ClientMessageId))
        {
            var clientId = del.ClientMessageId;
            DetachTrackedMessages(db, del.RoomId, messageId: null, clientId);
            await db.Messages
                .Where(m => m.RoomId == del.RoomId
                            && m.ClientMessageId != null
                            && m.ClientMessageId != ""
                            && m.ClientMessageId == clientId)
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static void DetachTrackedMessages(
        SolarWinDbContext db,
        Guid roomId,
        Guid? messageId,
        string? clientMessageId)
    {
        foreach (var entry in db.ChangeTracker.Entries<ChatMessageEntity>().ToList())
        {
            var entity = entry.Entity;
            var matches = entity.RoomId == roomId
                          && ((messageId is { } id && id != Guid.Empty && entity.MessageId == id)
                              || (!string.IsNullOrWhiteSpace(clientMessageId)
                                  && string.Equals(
                                      entity.ClientMessageId,
                                      clientMessageId,
                                      StringComparison.Ordinal)));
            if (matches)
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    private static void DetachTrackedMessages(
        SolarWinDbContext db,
        IReadOnlyCollection<Guid> rowIds)
    {
        if (rowIds.Count == 0)
        {
            return;
        }

        var ids = rowIds.ToHashSet();
        foreach (var entry in db.ChangeTracker.Entries<ChatMessageEntity>().ToList())
        {
            if (ids.Contains(entry.Entity.RowId))
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    private static void DetachTrackedRoomMessages(SolarWinDbContext db, Guid roomId)
    {
        foreach (var entry in db.ChangeTracker.Entries<ChatMessageEntity>().ToList())
        {
            if (entry.Entity.RoomId == roomId)
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    private static void DetachTrackedRoom(
        SolarWinDbContext db,
        Dictionary<Guid, ChatRoomEntity> roomIndex,
        Guid roomId)
    {
        if (roomIndex.Remove(roomId, out var row))
        {
            db.Entry(row).State = EntityState.Detached;
        }
    }

    private void NoteEnqueued(long timestamp)
    {
        Interlocked.Increment(ref _enqueuedTotal);
        if (timestamp <= 0)
        {
            return;
        }

        lock (_metricsGate)
        {
            if (_firstEnqueueTimestamp == 0)
            {
                _firstEnqueueTimestamp = timestamp;
            }
        }
    }

    private void RecordBackpressure(long ticks)
    {
        if (ticks <= 0)
        {
            return;
        }

        lock (_metricsGate)
        {
            _backpressureTicks[_backpressureCursor] = ticks;
            _backpressureCursor = (_backpressureCursor + 1) % MetricsCapacity;
            if (_backpressureCount < MetricsCapacity)
            {
                _backpressureCount++;
            }
        }
    }

    private void RecordCommit(IReadOnlyList<ChatWriteOp> batch, int rows)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_metricsGate)
        {
            _rowsWritten += rows;
            _lastCommitTimestamp = now;
            foreach (var op in batch)
            {
                if (op.EnqueuedAtTimestamp <= 0)
                {
                    continue;
                }

                _commitLatencyTicks[_commitLatencyCursor] = now - op.EnqueuedAtTimestamp;
                _commitLatencyCursor = (_commitLatencyCursor + 1) % MetricsCapacity;
                if (_commitLatencyCount < MetricsCapacity)
                {
                    _commitLatencyCount++;
                }
            }
        }
    }

    private void RecordSyncRepair(IReadOnlyList<ChatWriteOp> batch, Guid? accountId)
    {
        var recorded = 0;
        foreach (var op in batch)
        {
            var account = op.AccountId != Guid.Empty ? op.AccountId : accountId ?? Guid.Empty;
            if (account == Guid.Empty)
            {
                continue;
            }

            var rooms = 0;
            foreach (var roomId in EnumerateRooms(op))
            {
                if (op is UpsertMessageOp { Message.DeletedAt: { } deletedAt } retraction)
                {
                    RecordRepairTarget(account, roomId, retraction.Message.Id, deletedAt);
                }
                else
                {
                    RecordRepairTarget(account, roomId);
                }

                rooms++;
                recorded++;
            }

            if (rooms == 0)
            {
                RecordRepairTarget(account, Guid.Empty);
                recorded++;
            }
        }

        if (recorded == 0 && accountId is { } fallback && fallback != Guid.Empty)
        {
            RecordRepairTarget(fallback, Guid.Empty);
            recorded++;
        }

        if (recorded > 0)
        {
            Debug.WriteLine($"[ChatWritePump] Recorded {recorded} sync repair target(s) after a SQLite write failure.");
        }
    }

    private void RecordRepairTarget(Guid accountId, Guid roomId, Guid messageId = default, DateTimeOffset? deletedAt = null)
    {
        lock (_repairGate)
        {
            var key = (accountId, roomId);
            var retractions = _pendingRepairs.GetValueOrDefault(key).Retractions;
            if (messageId != Guid.Empty && deletedAt is { } time)
            {
                var updated = retractions?.ToDictionary(pair => pair.Key, pair => pair.Value) ?? [];
                updated[messageId] = time;
                retractions = updated;
            }

            _pendingRepairs[key] = new ChatSyncRepairTarget(accountId, roomId, ++_repairRevision)
            {
                Retractions = retractions,
            };
        }
    }

    private static void FinishCommits(IReadOnlyList<ChatWriteOp> batch, bool committed)
    {
        foreach (var op in batch)
        {
            op.CommitResult?.TrySetResult(committed);
        }
    }

    private void ConfirmRepairs(IReadOnlyList<ChatWriteOp> batch, Guid? accountId)
    {
        lock (_repairGate)
        {
            foreach (var op in batch)
            {
                if (op.CompletesRepair is { } target && target.AccountId == accountId
                    && _pendingRepairs.TryGetValue((target.AccountId, target.RoomId), out var current)
                    && current == target)
                {
                    _pendingRepairs.Remove((target.AccountId, target.RoomId));
                }
            }
        }
    }

    private static IEnumerable<Guid> EnumerateRooms(ChatWriteOp op)
    {
        switch (op)
        {
            case UpsertMessageOp upsert:
                var messageRoom = upsert.RoomId != Guid.Empty ? upsert.RoomId : upsert.Message.ChatRoomId;
                if (messageRoom != Guid.Empty) yield return messageRoom;
                break;
            case UpsertMessagesBatchOp page when page.RoomId != Guid.Empty:
                yield return page.RoomId;
                break;
            case DeleteMessageOp delete when delete.RoomId != Guid.Empty:
                yield return delete.RoomId;
                break;
            case DeleteRoomMessagesOp deleteRoom when deleteRoom.RoomId != Guid.Empty:
                yield return deleteRoom.RoomId;
                break;
            case UpsertRoomOp roomOp when roomOp.Room.Id != Guid.Empty:
                yield return roomOp.Room.Id;
                break;
            case UpsertRoomsBatchOp { RemoveMissing: true }:
                yield return Guid.Empty;
                break;
            case UpsertRoomsBatchOp rooms:
                foreach (var (listedRoom, _) in rooms.Rooms)
                {
                    if (listedRoom.Id != Guid.Empty) yield return listedRoom.Id;
                }

                break;
            case UpdateRoomReadOp read when read.RoomId != Guid.Empty:
                yield return read.RoomId;
                break;
            case MarkRoomsReadOp:
                yield return Guid.Empty;
                break;
            case UpdateRoomPreviewOp preview when preview.RoomId != Guid.Empty:
                yield return preview.RoomId;
                break;
            case DeleteRoomListOp list when list.RoomId != Guid.Empty:
                yield return list.RoomId;
                break;
            case RunFullEvictionOp:
                yield return Guid.Empty;
                break;
        }
    }

    private static int EstimateRows(IReadOnlyList<ChatWriteOp> batch)
    {
        var rows = 0;
        foreach (var op in batch)
        {
            rows += op switch
            {
                UpsertMessageOp => 1,
                UpsertMessagesBatchOp page => page.Messages.Count,
                DeleteMessageOp => 1,
                UpsertRoomOp => 1,
                UpsertRoomsBatchOp rooms => rooms.Rooms.Count,
                UpdateRoomReadOp => 1,
                MarkRoomsReadOp readAll => readAll.Rooms.Count,
                UpdateRoomPreviewOp => 1,
                DeleteRoomListOp => 1,
                DeleteRoomMessagesOp => 1,
                _ => 0,
            };
        }

        return rows;
    }

    private static bool IsSqliteBusy(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite && sqlite.SqliteErrorCode is 5 or 6)
            {
                return true;
            }

            if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(IsSqliteBusy))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task RollbackQuietlyAsync(IDbContextTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ChatWritePump] Rollback: {ex.Message}");
        }
    }

    private static long[] CopyTicks(long[] ring, int count, int cursor)
    {
        if (count <= 0)
        {
            return [];
        }

        var copy = new long[count];
        var start = count < ring.Length ? 0 : cursor;
        for (var i = 0; i < count; i++)
        {
            copy[i] = ring[(start + i) % ring.Length];
        }

        Array.Sort(copy);
        return copy;
    }

    private static TimeSpan Percentile(long[] sortedTicks, double percentile)
    {
        if (sortedTicks.Length == 0)
        {
            return TimeSpan.Zero;
        }

        var rank = (int)Math.Ceiling(percentile * sortedTicks.Length) - 1;
        if (rank < 0)
        {
            rank = 0;
        }

        if (rank >= sortedTicks.Length)
        {
            rank = sortedTicks.Length - 1;
        }

        return TimeSpan.FromSeconds(sortedTicks[rank] / (double)Stopwatch.Frequency);
    }

    private sealed class CleanupJob
    {
        public bool RoomsLoaded { get; set; }

        public List<Guid> Rooms { get; set; } = [];

        public int Index { get; set; }

        public bool AgeDone { get; set; }

        public bool InFileSize { get; set; }

        public bool Finished { get; set; }

        public void Reset()
        {
            RoomsLoaded = false;
            Rooms = [];
            Index = 0;
            AgeDone = false;
            InFileSize = false;
            Finished = false;
        }
    }

    /// <summary>
    /// One bounded channel and one consumer, bound to a single account and generation.
    /// Closing it rejects later enqueues so they cannot land in the next account.
    /// </summary>
    private sealed class AccountWriter : IChatAccountWriter
    {
        private readonly ChatWritePump _pump;
        private readonly Channel<ChatWriteOp> _channel;
        private readonly SemaphoreSlim _admit = new(1, 1);
        private int _closed;

        public AccountWriter(ChatWritePump pump, Guid accountId, long generation)
        {
            _pump = pump;
            AccountId = accountId;
            Generation = generation;
            _channel = Channel.CreateBounded<ChatWriteOp>(new BoundedChannelOptions(QueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
        }

        public Guid AccountId { get; }

        public long Generation { get; }

        public bool IsClosed => Volatile.Read(ref _closed) != 0;

        public int Depth => _channel.Reader.Count;

        public ChannelReader<ChatWriteOp> Reader => _channel.Reader;

        public ValueTask EnqueueAsync(ChatWriteOp op, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(op);
            if (IsClosed)
            {
                _pump.CountDropped(op);
                return ValueTask.CompletedTask;
            }

            // Fast path keeps the caller synchronous while a slot is free.
            // A full queue keeps this admit lock until WriteAsync enters, so a later
            // op cannot pass a delete that is already waiting.
            bool enteredAdmit;
            try
            {
                enteredAdmit = _admit.Wait(0, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                _pump.CountDropped(op);
                throw;
            }

            if (!enteredAdmit)
            {
                return EnqueueSlowAsync(op, cancellationToken);
            }

            if (IsClosed)
            {
                _pump.CountDropped(op);
                _admit.Release();
                return ValueTask.CompletedTask;
            }

            if (TryWrite(op))
            {
                _admit.Release();
                return ValueTask.CompletedTask;
            }

            return WriteWhileHoldingAdmitAsync(op, cancellationToken);
        }

        public void StopAccepting() => Volatile.Write(ref _closed, 1);

        public async Task CloseAfterInFlightAsync()
        {
            await _admit.WaitAsync().ConfigureAwait(false);
            _channel.Writer.TryComplete();
            _admit.Release();
        }

        private bool TryWrite(ChatWriteOp op)
        {
            var requested = Stopwatch.GetTimestamp();
            var stamped = op with
            {
                AccountId = AccountId,
                EnqueuedAtTimestamp = requested,
            };
            if (!_channel.Writer.TryWrite(stamped))
            {
                return false;
            }

            _pump.NoteEnqueued(requested);
            return true;
        }

        private async ValueTask EnqueueSlowAsync(ChatWriteOp op, CancellationToken cancellationToken)
        {
            try
            {
                await _admit.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _pump.CountDropped(op);
                throw;
            }

            if (IsClosed)
            {
                _pump.CountDropped(op);
                _admit.Release();
                return;
            }

            if (TryWrite(op))
            {
                _admit.Release();
                return;
            }

            await WriteWhileHoldingAdmitAsync(op, cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask WriteWhileHoldingAdmitAsync(ChatWriteOp op, CancellationToken cancellationToken)
        {
            try
            {
                var requested = Stopwatch.GetTimestamp();
                var stamped = op with
                {
                    AccountId = AccountId,
                    EnqueuedAtTimestamp = requested,
                };
                await _channel.Writer.WriteAsync(stamped, cancellationToken).ConfigureAwait(false);
                _pump.NoteEnqueued(requested);
                _pump.RecordBackpressure(Stopwatch.GetTimestamp() - requested);
            }
            catch (ChannelClosedException)
            {
                _pump.CountDropped(op);
            }
            catch (OperationCanceledException)
            {
                _pump.CountDropped(op);
                throw;
            }
            catch (Exception ex)
            {
                _pump.CountDropped(op);
                Debug.WriteLine($"[ChatWritePump] Enqueue failed: {ex.Message}");
            }
            finally
            {
                _admit.Release();
            }
        }
    }

    private void CountDropped(ChatWriteOp op)
    {
        Interlocked.Increment(ref _droppedTotal);
        op.CommitResult?.TrySetResult(false);
        Debug.WriteLine($"[ChatWritePump] Dropped op {op.GetType().Name} (writer closed).");
    }
}
