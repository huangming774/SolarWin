using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Services;

public sealed class ChatRoomNotifyLevelStore : IChatRoomNotifyLevelStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ChatRoomMembership> _byRoom = [];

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
            _byRoom[roomId] = membership;
        }
    }

    public void SetNotify(Guid roomId, ChatMemberNotify notify)
    {
        lock (_gate)
        {
            if (_byRoom.TryGetValue(roomId, out var existing))
            {
                _byRoom[roomId] = existing with { Notify = notify };
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _byRoom.Clear();
        }
    }
}
