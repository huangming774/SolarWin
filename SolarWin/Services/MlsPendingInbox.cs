using System.Diagnostics;
using SolarWin.Models;

namespace SolarWin.Services;

/// <summary>A device inbox page shared by background delivery and foreground group operations.</summary>
internal sealed class MlsPendingInbox
{
    private List<SnE2eeEnvelope> _pending = [];
    private readonly BoundedMlsSet<Guid> _recentAcknowledgements = new(2048);
    private bool _madeProgress;
    public long LastRefreshTimestamp { get; private set; }
    public bool IsFresh => LastRefreshTimestamp != 0
        && Stopwatch.GetElapsedTime(LastRefreshTimestamp) < TimeSpan.FromSeconds(2);
    public bool WasFull { get; private set; }
    public int RequestedPageSize { get; private set; }
    public bool CanAdvance => WasFull && _madeProgress;
    public HashSet<string> BlockedGroups { get; } = new(StringComparer.Ordinal);

    public HashSet<Guid> CaptureIds() => _pending.Select(envelope => envelope.Id).ToHashSet();

    public void Replace(IReadOnlyList<SnE2eeEnvelope> page, int pageSize, HashSet<Guid> previouslyPending, long? receivedAt = null)
    {
        // A foreground operation can finish an envelope while the background GET is in flight.
        previouslyPending.ExceptWith(CaptureIds());
        _pending = page.Where(envelope => !_recentAcknowledgements.Contains(envelope.Id))
            .OrderBy(envelope => envelope.Sequence).ToList();
        RequestedPageSize = pageSize;
        WasFull = page.Count >= pageSize;
        _madeProgress = previouslyPending.Count > 0;
        LastRefreshTimestamp = receivedAt ?? Stopwatch.GetTimestamp();
        BlockedGroups.Clear();
    }

    public SnE2eeEnvelope? Next(string? groupId = null)
        => _pending.FirstOrDefault(envelope => envelope.GroupId is { Length: > 0 } group
            && !string.IsNullOrWhiteSpace(group) && (groupId is null || group == groupId)
            && !BlockedGroups.Contains(group));

    public bool HasMoreForGroup(string groupId, Guid excludingEnvelopeId)
    {
        for (var i = 0; i < _pending.Count; i++)
        {
            var env = _pending[i];
            if (env.Id != excludingEnvelopeId
                && string.Equals(env.GroupId, groupId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public void Acknowledge(Guid envelopeId)
    {
        _recentAcknowledgements.Add(envelopeId);
        _madeProgress |= _pending.RemoveAll(envelope => envelope.Id == envelopeId) > 0;
    }

    public void ForgetGroup(string groupId)
    {
        _pending.RemoveAll(envelope => envelope.GroupId == groupId);
        BlockedGroups.Remove(groupId);
        LastRefreshTimestamp = 0;
    }
}

internal sealed class BoundedMlsSet<T>(int capacity) where T : notnull
{
    private readonly HashSet<T> _items = [];
    private readonly Queue<T> _oldestFirst = new();

    public bool Contains(T value) => _items.Contains(value);

    public void Add(T value)
    {
        if (!_items.Add(value)) return;
        _oldestFirst.Enqueue(value);
        if (_items.Count > capacity) _items.Remove(_oldestFirst.Dequeue());
    }

    public void Clear()
    {
        _items.Clear();
        _oldestFirst.Clear();
    }
}
