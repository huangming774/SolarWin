namespace SolarWin.Helpers;

/// <summary>Limits automatic refreshes on re-entry. Explicit reloads bypass the interval.</summary>
internal sealed class NavigationRefresh(TimeSpan interval, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private long? _lastSuccess;

    public bool IsDue => _lastSuccess is not { } stamp || _clock.GetElapsedTime(stamp) >= interval;

    // Mark successful empty responses too. A failed initial request stays retryable.
    public void MarkLoaded() => _lastSuccess = _clock.GetTimestamp();

    public void Invalidate() => _lastSuccess = null;
}
