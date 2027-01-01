using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Services;

public sealed class ChatRoomNotifyLevelStore : IChatRoomNotifyLevelStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ChatRoomMembership> _byRoom = [];
    private long _epoch;

    public long Epoch
    {
        get
        {
            lock (_gate)
            {
                return _epoch;
            }
        }
    }

    public bool TryGet(Guid roomId, out ChatRoomMembership membership)
    {
        lock (_gate)
        {
            return _byRoom.TryGetValue(roomId, out membership);
        }
    }

    public void Set(Guid roomId, ChatRoomMembership membership)
    {
        if (roomId == Guid.Empty)
        {
            return;
        }

        lock (_gate)
        {
            if (membership.MemberId == Guid.Empty
                && _byRoom.TryGetValue(roomId, out var existing)
                && existing.MemberId != Guid.Empty)
            {
                membership = membership with { MemberId = existing.MemberId };
            }

            _byRoom[roomId] = membership;
        }
    }

    public bool TrySetFetchedDefault(Guid roomId, ChatRoomMembership membership, long expectedEpoch)
    {
        if (roomId == Guid.Empty)
        {
            return false;
        }

        lock (_gate)
        {
            if (_epoch != expectedEpoch)
            {
                return false;
            }

            if (_byRoom.TryGetValue(roomId, out var existing))
            {
                if (existing.MemberId == Guid.Empty && membership.MemberId != Guid.Empty)
                {
                    _byRoom[roomId] = existing with { MemberId = membership.MemberId };
                }

                return false;
            }

            _byRoom[roomId] = membership;
            return true;
        }
    }

    public void SetNotify(Guid roomId, ChatMemberNotify notify)
    {
        if (roomId == Guid.Empty)
        {
            return;
        }

        lock (_gate)
        {
            _byRoom[roomId] = _byRoom.TryGetValue(roomId, out var existing)
                ? existing with { Notify = notify }
                : new ChatRoomMembership(notify, Guid.Empty);
        }
    }

    public void SetNotify(Guid roomId, int notifyLevel)
        => SetNotify(roomId, (ChatMemberNotify)notifyLevel);

    public void Clear()
    {
        lock (_gate)
        {
            _epoch++;
            _byRoom.Clear();
        }
    }
}
