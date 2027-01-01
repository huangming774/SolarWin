using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using SolarWin.Data.Entities;
using SolarWin.Models;

namespace SolarWin.Data;

/// <summary>SQLite keyset reads for chat history (design v1.0 Phase 3).</summary>
public sealed class ChatLocalStore : IChatLocalStore
{
    private readonly IAccountDbContextFactory _dbFactory;

    public ChatLocalStore(IAccountDbContextFactory dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public Task<IReadOnlyList<SnChatMessage>> GetNewestMessagesAsync(
        Guid roomId,
        int take,
        CancellationToken cancellationToken = default)
        => GetOlderMessagesAsync(roomId, olderThan: null, take, cancellationToken);

    public async Task<IReadOnlyList<SnChatMessage>> GetNewerMessagesAsync(
        Guid roomId,
        MessageKeysetCursor? newerThan,
        int take,
        CancellationToken cancellationToken = default)
    {
        if (roomId == Guid.Empty || take <= 0)
        {
            return Array.Empty<SnChatMessage>();
        }

        if (newerThan is null)
        {
            return await GetNewestMessagesAsync(roomId, take, cancellationToken).ConfigureAwait(false);
        }

        if (_dbFactory.CaptureBinding() is not { } binding)
        {
            return Array.Empty<SnChatMessage>();
        }

        try
        {
            await binding.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            _dbFactory.EnsureCurrentBinding(binding);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[ChatLocalStore] DB not ready: {ex.Message}");
            return Array.Empty<SnChatMessage>();
        }

        try
        {
            return await Task.Run<IReadOnlyList<SnChatMessage>>(async () =>
            {
                await using var db = _dbFactory.CreateDbContext(binding.AccountId);
                var cursor = newerThan.Value;
                var room = roomId.ToString("D").ToUpperInvariant();
                var message = cursor.MessageId.ToString("D").ToUpperInvariant();
                var rows = await db.Messages.FromSqlInterpolated($"""
                    SELECT * FROM chat_messages
                    WHERE RoomId = {room} AND (RoomSequence, MessageId) > ({cursor.RoomSequence}, {message})
                    ORDER BY RoomSequence, MessageId
                    LIMIT {take}
                    """).IgnoreAutoIncludes().AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);

                if (rows.Count == 0)
                {
                    return Array.Empty<SnChatMessage>();
                }

                await AttachColdPayloadsAsync(db, rows, cancellationToken).ConfigureAwait(false);

                var list = new List<SnChatMessage>(rows.Count);
                foreach (var row in rows)
                {
                    list.Add(ChatMessageMapper.ToDto(row));
                }

                _dbFactory.EnsureCurrentBinding(binding);
                return list;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[ChatLocalStore] GetNewerMessages failed: {ex.Message}");
            return Array.Empty<SnChatMessage>();
        }
    }

    public async Task<SnChatMessage?> FindMessageAsync(
        Guid roomId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        if (roomId == Guid.Empty || messageId == Guid.Empty)
        {
            return null;
        }

        if (_dbFactory.CaptureBinding() is not { } binding)
        {
            return null;
        }

        try
        {
            await binding.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            _dbFactory.EnsureCurrentBinding(binding);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[ChatLocalStore] DB not ready for FindMessage: {ex.Message}");
            return null;
        }

        try
        {
            return await Task.Run(async () =>
            {
                await using var db = _dbFactory.CreateDbContext(binding.AccountId);
                var entity = await db.Messages
                    .IgnoreAutoIncludes()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(
                        m => m.RoomId == roomId && m.MessageId != Guid.Empty && m.MessageId == messageId,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (entity is not null)
                {
                    await AttachColdPayloadsAsync(db, [entity], cancellationToken).ConfigureAwait(false);
                }

                _dbFactory.EnsureCurrentBinding(binding);
                return entity is null ? null : ChatMessageMapper.ToDto(entity);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[ChatLocalStore] FindMessage failed: {ex.Message}");
            return null;
        }
    }

    public async Task<IReadOnlyList<SnChatMessage>> GetOlderMessagesAsync(
        Guid roomId,
        MessageKeysetCursor? olderThan,
        int take,
        CancellationToken cancellationToken = default)
    {
        if (roomId == Guid.Empty || take <= 0)
        {
            return Array.Empty<SnChatMessage>();
        }

        if (_dbFactory.CaptureBinding() is not { } binding)
        {
            return Array.Empty<SnChatMessage>();
        }

        try
        {
            await binding.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            _dbFactory.EnsureCurrentBinding(binding);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[ChatLocalStore] DB not ready: {ex.Message}");
            return Array.Empty<SnChatMessage>();
        }

        try
        {
            return await Task.Run<IReadOnlyList<SnChatMessage>>(async () =>
            {
                await using var db = _dbFactory.CreateDbContext(binding.AccountId);

                List<ChatMessageEntity> rows;
                if (olderThan is { } cursor)
                {
                    var room = roomId.ToString("D").ToUpperInvariant();
                    var message = cursor.MessageId.ToString("D").ToUpperInvariant();
                    rows = await db.Messages.FromSqlInterpolated($"""
                        SELECT * FROM chat_messages
                        WHERE RoomId = {room} AND (RoomSequence, MessageId) < ({cursor.RoomSequence}, {message})
                        ORDER BY RoomSequence DESC, MessageId DESC
                        LIMIT {take}
                        """).IgnoreAutoIncludes().AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    rows = await db.Messages
                        .IgnoreAutoIncludes()
                        .AsNoTracking()
                        .Where(m => m.RoomId == roomId)
                        .OrderByDescending(m => m.RoomSequence)
                        .ThenByDescending(m => m.MessageId)
                        .Take(take)
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false);
                }

                if (rows.Count == 0)
                {
                    return Array.Empty<SnChatMessage>();
                }

                await AttachColdPayloadsAsync(db, rows, cancellationToken).ConfigureAwait(false);

                // UI expects ascending (oldest → newest within the page).
                rows.Reverse();
                var list = new List<SnChatMessage>(rows.Count);
                foreach (var row in rows)
                {
                    list.Add(ChatMessageMapper.ToDto(row));
                }

                _dbFactory.EnsureCurrentBinding(binding);
                return list;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[ChatLocalStore] GetOlderMessages failed: {ex.Message}");
            return Array.Empty<SnChatMessage>();
        }
    }

    private static async Task AttachColdPayloadsAsync(
        SolarWinDbContext db,
        IReadOnlyList<ChatMessageEntity> rows,
        CancellationToken cancellationToken)
    {
        List<Guid>? neededIds = null;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].ColdPayload is null && string.IsNullOrEmpty(rows[i].HotPayloadJson))
            {
                neededIds ??= new List<Guid>(rows.Count);
                neededIds.Add(rows[i].RowId);
            }
        }

        if (neededIds is null || neededIds.Count == 0)
        {
            return;
        }

        var payloads = await db.MessagePayloads
            .AsNoTracking()
            .Where(p => neededIds.Contains(p.RowId))
            .ToDictionaryAsync(p => p.RowId, cancellationToken)
            .ConfigureAwait(false);

        if (payloads.Count == 0)
        {
            return;
        }

        for (var i = 0; i < rows.Count; i++)
        {
            if (payloads.TryGetValue(rows[i].RowId, out var cold))
            {
                rows[i].ColdPayload = cold;
            }
        }
    }
}
