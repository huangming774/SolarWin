namespace SolarWin.Data;

/// <summary>
/// One account and room whose local mirror should be refreshed after the write pump
/// gave up on a batch. <see cref="RoomId"/> is empty when the failure was account-wide.
/// </summary>
public readonly record struct ChatSyncRepairTarget(Guid AccountId, Guid RoomId, long Revision = 0)
{
    internal IReadOnlyDictionary<Guid, DateTimeOffset>? Retractions { get; init; }
}

/// <summary>
/// Writer bound to one account and one session generation.
/// After it is closed, <see cref="EnqueueAsync"/> does not deliver ops to a later account.
/// </summary>
public interface IChatAccountWriter
{
    Guid AccountId { get; }

    long Generation { get; }

    bool IsClosed { get; }

    /// <summary>
    /// Queue <paramref name="op"/>. When the bounded channel has room this completes
    /// without waiting; when it is full, this waits until a slot frees or the writer closes.
    /// </summary>
    ValueTask EnqueueAsync(ChatWriteOp op, CancellationToken cancellationToken = default);
}

/// <summary>Enqueue-to-commit and backpressure samples from the write pump.</summary>
public readonly record struct ChatWritePumpLoadSnapshot(
    int EnqueueToCommitSamples,
    TimeSpan EnqueueToCommitP95,
    TimeSpan EnqueueToCommitP99,
    int BackpressureSamples,
    TimeSpan BackpressureP95,
    TimeSpan BackpressureP99,
    long RowsWritten,
    double RowsPerSecond);

/// <summary>
/// Single-writer pump for local SQLite (design v1.0 Phase 2 / 7).
/// One account database has one background writer and one bounded queue.
/// Enqueue waits when the queue is full; CompleteAndDrain is for account switch/remove.
/// </summary>
public interface IChatWritePump
{
    /// <summary>The open writer, or null when the pump is stopped.</summary>
    IChatAccountWriter? CurrentWriter { get; }

    /// <summary>
    /// Return the writer for the currently bound account, starting it if needed.
    /// Requires EnsureRunning after a drain.
    /// </summary>
    IChatAccountWriter OpenWriter();

    /// <summary>
    /// Enqueue on the current account writer. Fast path is <c>TryWrite</c>;
    /// a full queue waits. A stopped pump drops the op and completes.
    /// </summary>
    ValueTask EnqueueAsync(ChatWriteOp op, CancellationToken cancellationToken = default);

    /// <summary>
    /// Complete the current channel, flush remaining ops, stop the consumer.
    /// Safe to call when already stopped.
    /// </summary>
    Task CompleteAndDrainAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensure a consumer is running for the currently bound account.
    /// After migrate ready, enqueues a one-shot full eviction if not yet run for this bind.
    /// </summary>
    void EnsureRunning();

    // —— Phase 7 diagnostics (debug / settings) ——

    /// <summary>Ops accepted into the channel but not yet finished processing.</summary>
    int QueueDepth { get; }

    /// <summary>Total ops successfully written to the channel.</summary>
    long EnqueuedTotal { get; }

    /// <summary>Ops rejected because the writer was closed, stopped, or bound to another account.</summary>
    long DroppedTotal { get; }

    /// <summary>Batches that completed <c>SaveChanges</c> without throwing.</summary>
    long BatchesSucceeded { get; }

    /// <summary>Business batches that threw during processing.</summary>
    long BatchesFailed { get; }

    /// <summary>Retention passes that failed after the business transaction was already recorded separately.</summary>
    long CleanupFailed { get; }

    /// <summary>
    /// <see cref="BatchesFailed"/> / (<see cref="BatchesSucceeded"/> + <see cref="BatchesFailed"/>).
    /// 0 when no batches yet.
    /// </summary>
    double BatchFailureRate { get; }

    /// <summary>
    /// Account/room pairs whose batch exhausted SQLite busy retries.
    /// A later sync should refresh these from the server.
    /// </summary>
    IReadOnlyCollection<ChatSyncRepairTarget> PendingSyncRepairs { get; }

    /// <summary>Take and clear <see cref="PendingSyncRepairs"/>.</summary>
    IReadOnlyList<ChatSyncRepairTarget> DrainPendingSyncRepairs();

    /// <summary>Recent enqueue-to-commit latency, backpressure wait, and committed row rate.</summary>
    ChatWritePumpLoadSnapshot GetLoadSnapshot();
}
