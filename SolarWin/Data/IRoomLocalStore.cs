using SolarWin.Data.Entities;
using SolarWin.Models;

namespace SolarWin.Data;

/// <summary>
/// Narrow 4-column projection for AI room listing and resolution (skips PayloadJson and preview BLOBs).
/// </summary>
public readonly record struct ChatRoomSummaryProjection(
    Guid RoomId,
    string? Name,
    int Type,
    DateTimeOffset LastActivity);

/// <summary>
/// Narrow scalar projection for bulk mark-all-read boundary calculation (skips PayloadJson and preview BLOBs).
/// </summary>
public readonly record struct ChatRoomReadBoundaryProjection(
    Guid RoomId,
    DateTimeOffset LastActivity,
    DateTimeOffset? LastMessageAt,
    long? LastMessageSequence);

/// <summary>Read-side room list queries (Phase 6).</summary>
public interface IRoomLocalStore
{
    /// <summary>
    /// Active rooms ordered by Pinned DESC, LastActivityUnixMs DESC, RoomId (partial index IX_chat_rooms_list_unix).
    /// </summary>
    Task<IReadOnlyList<ChatRoomEntity>> GetRoomsOrderedAsync(
        CancellationToken cancellationToken = default,
        Guid? expectedAccountId = null);

    /// <summary>
    /// Active rooms projected to 4 lightweight columns (RoomId, Name, Type, LastActivity) ordered via IX_chat_rooms_list_unix.
    /// </summary>
    Task<IReadOnlyList<ChatRoomSummaryProjection>> GetRoomSummariesOrderedAsync(
        CancellationToken cancellationToken = default,
        Guid? expectedAccountId = null);

    /// <summary>
    /// Active rooms projected to scalar read-boundary columns (RoomId, LastActivity, LastMessageAt, LastMessageSequence).
    /// </summary>
    Task<IReadOnlyList<ChatRoomReadBoundaryProjection>> GetRoomReadBoundariesAsync(
        CancellationToken cancellationToken = default,
        Guid? expectedAccountId = null);

    Task<ChatRoomEntity?> GetRoomAsync(Guid roomId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Import OfflineCache JSON <c>chat_rooms_{account}</c> once when table is empty.
    /// </summary>
    Task<bool> TryImportLegacyJsonAsync(Guid accountId, CancellationToken cancellationToken = default);
}
