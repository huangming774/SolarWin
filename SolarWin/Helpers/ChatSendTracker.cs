using SolarWin.Models;

namespace SolarWin.Helpers;

/// <summary>
/// Session-local outbox shared by transient detail pages. Nothing here is serialized:
/// in particular the local copy of an outgoing MLS message still contains plaintext.
/// </summary>
public sealed class ChatSendTracker
{
    internal enum Status { Preparing, Sending, Failed, Accepted }

    internal sealed class Entry(RoomSendQueue.Key key, SnChatMessage message, string? stickerFileId, bool encrypted)
    {
        internal RoomSendQueue.Key Key { get; } = key;
        internal SnChatMessage Message { get; } = message;
        internal string? StickerFileId { get; } = stickerFileId;
        internal PreparedMessageText? Prepared { get; set; }
        internal bool Encrypted { get; } = encrypted;
        internal Status State { get; set; }
    }

    private const int Capacity = 199;
    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];
    internal event Action<Entry>? Changed;

    internal Entry? Find(RoomSendQueue.Key key, string? clientId)
    {
        if (string.IsNullOrEmpty(clientId)) return null;
        lock (_gate) return _entries.Find(row => row.Key == key && row.Message.ClientMessageId == clientId);
    }

    internal Entry[] Snapshot(RoomSendQueue.Key key)
    {
        lock (_gate) return _entries.Where(row => row.Key == key && row.State != Status.Preparing).ToArray();
    }

    internal bool TryReserve(Entry entry, out Entry? previous)
    {
        lock (_gate)
        {
            previous = Find(entry.Key, entry.Message.ClientMessageId);
            if (previous is not null)
            {
                if (previous.State != Status.Failed || previous.Encrypted && !entry.Encrypted) return false;
                _entries[_entries.IndexOf(previous)] = entry;
                return true;
            }
            if (_entries.Count == Capacity)
            {
                // Never discard a failed or unsent message. Accepted rows can be retrieved from the server.
                var accepted = _entries.FindIndex(static row => row.State == Status.Accepted);
                if (accepted < 0) return false;
                _entries.RemoveAt(accepted);
            }
            _entries.Add(entry);
            return true;
        }
    }

    internal void UndoReserve(Entry entry, Entry? previous)
    {
        lock (_gate)
        {
            var index = _entries.IndexOf(entry);
            if (index < 0) return;
            if (previous is null) _entries.RemoveAt(index);
            else _entries[index] = previous;
        }
    }

    // Called from the UI send lane. A socket acknowledgement, account change or
    // newer attempt may already have retired this exact entry.
    internal bool Publish(Entry entry, Status state)
    {
        lock (_gate)
        {
            if (!_entries.Contains(entry)) return false;
            entry.State = state;
        }
        Changed?.Invoke(entry);
        return true;
    }

    internal void Confirm(RoomSendQueue.Key key, string clientId)
    {
        lock (_gate)
        {
            var row = Find(key, clientId);
            if (row is not null) _entries.Remove(row);
        }
    }

    internal void Clear(Guid? roomId = null)
    {
        lock (_gate)
        {
            if (roomId.HasValue) _entries.RemoveAll(row => row.Key.Room == roomId);
            else _entries.Clear();
        }
    }
}
