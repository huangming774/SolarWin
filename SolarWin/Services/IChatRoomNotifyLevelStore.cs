using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Services;

/// <summary>
/// Session-scoped cache of my per-room notify level. The server stays the source of truth;
/// this only avoids re-resolving on every incoming message.
/// </summary>
public interface IChatRoomNotifyLevelStore
{
    bool TryGet(Guid roomId, out ChatRoomMembership membership);

    void Set(Guid roomId, ChatRoomMembership membership);

    /// <summary>Update only the level, keeping the known member id. No-op when the room is unknown.</summary>
    void SetNotify(Guid roomId, ChatMemberNotify notify);

    void Clear();
}
