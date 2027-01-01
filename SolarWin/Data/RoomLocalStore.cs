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

    public async Task<IReadOnlyList<ChatRoomEntity>> GetRoomsOrderedAsync(
        CancellationToken cancellationToken = default,
        Guid? expectedAccountId = null)
    {
        if (_dbFactory.CaptureBinding() is not { } binding
            || expectedAccountId.HasValue && binding.AccountId != expectedAccountId.Value)
        {
            return Array.Empty<ChatRoomEntity>();
        }

        try
        {
            await binding.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            _dbFactory.EnsureCurrentBinding(binding);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[RoomLocalStore] DB not ready: {ex.Message}");
            return Array.Empty<ChatRoomEntity>();
        }

        try
        {
            return await Task.Run<IReadOnlyList<ChatRoomEntity>>(async () =>
            {
                await using var db = _dbFactory.CreateDbContext(binding.AccountId);
                // DateTimeOffset is stored as SQLite TEXT. Raw string ordering is wrong when
                // equivalent instants have different offsets, so normalize through julianday.
                // Sort lightweight row keys first via IX_chat_rooms_list so large PayloadJson
                // and preview BLOB columns are never copied into SQLite's sorter B-tree.
                var rows = await db.Rooms.FromSqlRaw("""
                        WITH ordered AS (
                            SELECT _rowid_ AS RowKey,
                                   Pinned AS SortPinned,
                                   julianday(LastActivity) AS SortActivity,
                                   RoomId AS SortRoom
                            FROM chat_rooms
                            WHERE DeletedAt IS NULL
                            ORDER BY SortPinned DESC, SortActivity DESC, SortRoom
                        )
                        SELECT r.*
                        FROM ordered
                        JOIN chat_rooms AS r ON r._rowid_ = ordered.RowKey
                        ORDER BY ordered.SortPinned DESC, ordered.SortActivity DESC, ordered.SortRoom
                        """)
                    .AsNoTracking()
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                _dbFactory.EnsureCurrentBinding(binding);
                return rows;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[RoomLocalStore] GetRoomsOrdered failed: {ex.Message}");
            return Array.Empty<ChatRoomEntity>();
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
