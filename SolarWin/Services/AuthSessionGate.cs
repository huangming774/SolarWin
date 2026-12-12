namespace SolarWin.Services;

/// <summary>Serializes credential writes and invalidates work from previous accounts.</summary>
public sealed class AuthSessionGate
{
    public SemaphoreSlim Mutex { get; } = new(1, 1);
    private readonly object _generationLock = new();
    private CancellationTokenSource _generation = new();
    private long _version;
    private int _transitioning;
    public long Version => Interlocked.Read(ref _version);
    public bool IsTransitioning => Volatile.Read(ref _transitioning) != 0;
    public void BeginTransition() { Volatile.Write(ref _transitioning, 1); Advance(); }
    public void EndTransition() => Volatile.Write(ref _transitioning, 0);
    public void Advance()
    {
        CancellationTokenSource previous;
        lock (_generationLock)
        {
            previous = _generation;
            _generation = new CancellationTokenSource();
            Interlocked.Increment(ref _version);
        }

        _ = CancelGenerationAsync(previous);
    }

    internal CancellationTokenSource LinkCancellation(long version, CancellationToken cancellationToken)
    {
        lock (_generationLock)
        {
            var generation = version == _version && !IsTransitioning
                ? _generation.Token
                : new CancellationToken(canceled: true);
            return CancellationTokenSource.CreateLinkedTokenSource(generation, cancellationToken);
        }
    }

    private static async Task CancelGenerationAsync(CancellationTokenSource generation)
    {
        using (generation)
        {
            try { await generation.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException ex) { System.Diagnostics.Debug.WriteLine(ex); }
        }
    }

    public void ThrowIfChanged(long version)
    {
        if (version != Version || IsTransitioning)
            throw new OperationCanceledException("The account session changed.");
    }
}
