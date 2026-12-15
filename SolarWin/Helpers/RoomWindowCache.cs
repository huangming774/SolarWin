using System.Diagnostics.CodeAnalysis;

namespace SolarWin.Helpers;

/// <summary>Small recency list. The account cache serializes access with its account gate.</summary>
internal sealed class RoomWindowCache<T>(int capacity) where T : class
{
    private readonly Dictionary<Guid, T> _windows = new(capacity);
    private readonly List<Guid> _recent = new(capacity);

    internal bool TryGetValue(Guid roomId, [NotNullWhen(true)] out T? value)
    {
        if (!_windows.TryGetValue(roomId, out value)) return false;
        if (_recent[^1] != roomId)
        {
            _recent.Remove(roomId);
            _recent.Add(roomId);
        }
        return true;
    }

    internal T GetOrAdd(Guid roomId, Func<Guid, T> create)
    {
        if (TryGetValue(roomId, out var value)) return value;
        value = create(roomId);
        if (_recent.Count == capacity) Remove(_recent[0]);
        _windows.Add(roomId, value);
        _recent.Add(roomId);
        return value;
    }

    internal void Remove(Guid roomId)
    {
        if (_windows.Remove(roomId)) _recent.Remove(roomId);
    }

    internal void Clear()
    {
        _windows.Clear();
        _recent.Clear();
    }
}
