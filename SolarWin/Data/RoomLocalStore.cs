using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using SolarWin.Data.Entities;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Data;

/// <summary>SQLite room list reads + one-shot JSON import (Phase 6).</summary>
public sealed class RoomLocalStore : IRoomLocalStore
{
    private readonly IAccountDbContextFactory _dbFactory;

    public RoomLocalStore(IAccountDbContextFactory dbFactory)
    {
        _dbFactory = dbFactory;
    }

    internal static IQueryable<ChatRoomEntity> BuildOrderedActiveRoomsQuery(SolarWinDbContext db)
        => db.Rooms
            .AsNoTracking()
            .Where(r => r.DeletedAt == null)
            .OrderByDescending(r => r.Pinned)
            .ThenByDescending(r => r.LastActivityUnixMs)
            .ThenBy(r => r.RoomId);

    internal static IQueryable<ChatRoomSummaryProjection> BuildRoomSummariesQuery(SolarWinDbContext db)
        => BuildOrderedActiveRoomsQuery(db)
            .Select(r => new ChatRoomSummaryProjection(r.RoomId, r.Name, r.Type, r.LastActivity));

    internal static IQueryable<ChatRoomReadBoundaryProjection> BuildRoomReadBoundariesQuery(SolarWinDbContext db)
        => BuildOrderedActiveRoomsQuery(db)
            .Select(r => new ChatRoomReadBoundaryProjection(
                r.RoomId,
                r.LastActivity,
                r.LastMessageAt,
                r.LastMessageSequence));

    public Task<IReadOnlyList<ChatRoomEntity>> GetRoomsOrderedAsync(
        CancellationToken cancellationToken = default,
        Guid? expectedAccountId = null)
        => QueryActiveRoomsAsync(
            static (db, ct) => BuildOrderedActiveRoomsQuery(db).ToListAsync(ct),
            "GetRoomsOrdered",
            cancellationToken,
            expectedAccountId);

    public Task<IReadOnlyList<ChatRoomSummaryProjection>> GetRoomSummariesOrderedAsync(
        CancellationToken cancellationToken = default,
        Guid? expectedAccountId = null)
        => QueryActiveRoomsAsync(
            static (db, ct) => BuildRoomSummariesQuery(db).ToListAsync(ct),
            "GetRoomSummariesOrdered",
            cancellationToken,
            expectedAccountId);

    public Task<IReadOnlyList<ChatRoomReadBoundaryProjection>> GetRoomReadBoundariesAsync(
        CancellationToken cancellationToken = default,
        Guid? expectedAccountId = null)
        => QueryActiveRoomsAsync(
            static (db, ct) => BuildRoomReadBoundariesQuery(db).ToListAsync(ct),
            "GetRoomReadBoundaries",
            cancellationToken,
            expectedAccountId);

    private async Task<IReadOnlyList<T>> QueryActiveRoomsAsync<T>(
        Func<SolarWinDbContext, CancellationToken, Task<List<T>>> execute,
        string operationName,
        CancellationToken cancellationToken,
        Guid? expectedAccountId)
    {
        if (_dbFactory.CaptureBinding() is not { } binding
            || expectedAccountId.HasValue && binding.AccountId != expectedAccountId.Value)
        {
            return Array.Empty<T>();
        }

        try
        {
            await binding.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            _dbFactory.EnsureCurrentBinding(binding);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[RoomLocalStore] DB not ready: {ex.Message}");
            return Array.Empty<T>();
        }

        try
        {
            return await Task.Run<IReadOnlyList<T>>(async () =>
            {
                await using var db = _dbFactory.CreateDbContext(binding.AccountId);
                var rows = await execute(db, cancellationToken).ConfigureAwait(false);
                _dbFactory.EnsureCurrentBinding(binding);
                return rows;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[RoomLocalStore] {operationName} failed: {ex.Message}");
            return Array.Empty<T>();
        }
    }

    public async Task<ChatRoomEntity?> GetRoomAsync(Guid roomId, CancellationToken cancellationToken = default)
    {
        if (roomId == Guid.Empty || _dbFactory.CaptureBinding() is not { } binding)
        {
            return null;
        }

        try
        {
            await binding.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            _dbFactory.EnsureCurrentBinding(binding);
            return await Task.Run(async () =>
            {
                await using var db = _dbFactory.CreateDbContext(binding.AccountId);
                var row = await db.Rooms.AsNoTracking()
                    .FirstOrDefaultAsync(r => r.RoomId == roomId && r.DeletedAt == null, cancellationToken)
                    .ConfigureAwait(false);
                _dbFactory.EnsureCurrentBinding(binding);
                return row;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[RoomLocalStore] GetRoom failed: {ex.Message}");
            return null;
        }
    }

    public async Task<bool> TryImportLegacyJsonAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (accountId == Guid.Empty || _dbFactory.CaptureBinding() is not { } binding || binding.AccountId != accountId)
        {
            return false;
        }

        try
        {
            // Wait and acquire the context against the same account. A switch during the wait
            // therefore aborts the import instead of redirecting it to the new account's DB.
            await binding.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            _dbFactory.EnsureCurrentBinding(binding);
            return await Task.Run(async () =>
            {
                await using var db = _dbFactory.CreateDbContext(accountId);
                if (await db.Rooms.AnyAsync(cancellationToken).ConfigureAwait(false))
                {
                    _dbFactory.EnsureCurrentBinding(binding);
                    // Already has rows — drop legacy file if present.
                    OfflineCache.Remove($"chat_rooms_{accountId:N}");
                    return false;
                }

                var key = $"chat_rooms_{accountId:N}";
                if (!OfflineCache.TryGetJson<List<SnChatRoom>>(key, out var rooms, allowExpired: true)
                    || rooms is not { Count: > 0 })
                {
                    return false;
                }

                foreach (var room in rooms)
                {
                    if (room.Id == Guid.Empty)
                    {
                        continue;
                    }

                    db.Rooms.Add(ChatRoomMapper.ToEntity(room, summary: null, ChatMessageSource.Api));
                }

                _dbFactory.EnsureCurrentBinding(binding);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                _dbFactory.EnsureCurrentBinding(binding);
                OfflineCache.Remove(key);
                Debug.WriteLine($"[RoomLocalStore] Imported {rooms.Count} rooms from JSON for {accountId:N}");
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[RoomLocalStore] Import legacy JSON failed: {ex.Message}");
            return false;
        }
    }
}
