namespace SolarWin.Services;

/// <summary>Serializes credential writes and invalidates work from previous accounts.</summary>
public sealed class AuthSessionGate
{
    public SemaphoreSlim Mutex { get; } = new(1, 1);
    private long _version;
    private int _transitioning;
    public long Version => Interlocked.Read(ref _version);
    public bool IsTransitioning => Volatile.Read(ref _transitioning) != 0;
    public void BeginTransition() { Volatile.Write(ref _transitioning, 1); Advance(); }
    public void EndTransition() => Volatile.Write(ref _transitioning, 0);
    public void Advance() => Interlocked.Increment(ref _version);
    public void ThrowIfChanged(long version)
    {
        if (version != Version || IsTransitioning)
            throw new OperationCanceledException("The account session changed.");
    }
}
