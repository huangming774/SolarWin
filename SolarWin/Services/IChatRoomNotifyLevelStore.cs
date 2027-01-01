using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Services;

/// <summary>
/// Session-scoped cache of my per-room notify level. The server stays the source of truth;
/// this only avoids re-resolving on every incoming message.
/// </summary>
public interface IChatRoomNotifyLevelStore
{
    long Epoch { get; }

    bool TryGet(Guid roomId, out ChatRoomMembership membership);

    void Set(Guid roomId, ChatRoomMembership membership);

    /// <summary>
    /// Stores a background-fetched default membership only if the store epoch still matches
    /// and no explicit entry/override already exists for <paramref name="roomId"/>.
    /// </summary>
    bool TrySetFetchedDefault(Guid roomId, ChatRoomMembership membership, long expectedEpoch);

    /// <summary>Upsert the room's notify level, keeping any known member id.</summary>
    void SetNotify(Guid roomId, ChatMemberNotify notify);

    /// <summary>Upsert the room's notify level from a raw wire integer value.</summary>
    void SetNotify(Guid roomId, int notifyLevel);

    void Clear();
}
