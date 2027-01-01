using System.Diagnostics;
using SolarWin.Data;
using SolarWin.Data.Entities;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Services;

/// <summary>
/// Singleton L1 cache for Messager payloads.
/// Messages dual-write via write pump; rooms list authority is SQLite (Phase 6).
/// </summary>
public sealed class ChatDataCache : IChatDataCache
{
    public static readonly TimeSpan DefaultListTtl = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan DefaultMembersTtl = TimeSpan.FromSeconds(60);

    /// <summary>Per-room retained message window — enough for instant paint + one scroll-back.</summary>
    private const int MaxMessagesPerRoom = 60;
    private const int MaxMessageRooms = 4;

    private const int MaxMemberRooms = 3;

    private readonly object _gate = new();
    private readonly object _memberGate = new();
    private readonly IChatWritePump? _writePump;
    private readonly IRoomLocalStore? _roomStore;
    private Guid? _accountId;
    private long _accountVersion;
    private long _writerGeneration;

    public ChatDataCache(IChatWritePump? writePump = null, IRoomLocalStore? roomStore = null)
    {
        _writePump = writePump;
        _roomStore = roomStore;
    }

    private List<SnChatRoom> _rooms = [];
    private readonly Dictionary<Guid, SnChatRoom> _roomsById = [];
    private DateTimeOffset? _roomsLoadedAt;
    private Dictionary<string, ChatSummaryResponse> _summary = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _summaryLoadedAt;
    private int? _totalUnread;
    private List<SnChatRoom> _invites = [];
    private DateTimeOffset? _invitesLoadedAt;
    private List<SnChatGroup> _groups = [];
    private DateTimeOffset? _groupsLoadedAt;

    private readonly RoomWindowCache<ChatRoomMessageCacheEntry> _messages = new(MaxMessageRooms);
    public ChatSendTracker PendingSends { get; } = new();
    private readonly Dictionary<Guid, MemberCacheEntry> _members = [];
    private long _memberAccessSequence;

    public Guid? BoundAccountId
    {
        get
        {
            lock (_gate)
            {
                return _accountId;
            }
        }
    }

    public DateTimeOffset? RoomsLoadedAt
    {
        get
        {
            lock (_gate)
            {
                return _roomsLoadedAt;
            }
        }
    }

    public int? TotalUnread
    {
        get
        {
            lock (_gate)
            {
                return _totalUnread;
            }
        }
        set
        {
            lock (_gate)
            {
                _totalUnread = value;
            }
        }
    }

    public void BindAccount(Guid? accountId)
    {
        lock (_gate)
        {
            _writerGeneration = 0;
            if (_accountId == accountId)
            {
                return;
            }

            ClearAll_NoLock();
            _accountId = accountId is { } id && id != Guid.Empty ? id : null;
        }
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            ClearAll_NoLock();
        }
    }

    private void ClearAll_NoLock()
    {
        _accountVersion++;
        _rooms = [];
        _roomsById.Clear();
        _roomsLoadedAt = null;
        _summary = new Dictionary<string, ChatSummaryResponse>(StringComparer.OrdinalIgnoreCase);
        _summaryLoadedAt = null;
        _totalUnread = null;
        _invites = [];
        _invitesLoadedAt = null;
        _groups = [];
        _groupsLoadedAt = null;
        _messages.Clear();
        PendingSends.Clear();
        lock (_memberGate)
        {
            _members.Clear();
            _memberAccessSequence = 0;
        }
    }

    // —— Rooms ——

    public bool TryGetRooms(out IReadOnlyList<SnChatRoom> rooms)
    {
        lock (_gate)
        {
            if (_rooms.Count == 0)
            {
                rooms = Array.Empty<SnChatRoom>();
                return false;
            }

            rooms = _rooms.ToList();
            return true;
        }
    }

    public bool TryGetRoom(Guid roomId, out SnChatRoom? room)
    {
        if (roomId == Guid.Empty)
        {
            room = null;
            return false;
        }

        lock (_gate)
        {
            return _roomsById.TryGetValue(roomId, out room);
        }
    }

    private void RebuildRoomIndex_NoLock()
    {
        _roomsById.Clear();
        foreach (var room in _rooms)
        {
            if (room.Id != Guid.Empty)
            {
                _roomsById[room.Id] = room;
            }
        }
    }

    public async ValueTask SetRoomsAsync(
        IReadOnlyList<SnChatRoom> rooms,
        bool persistSqlite = true,
        bool removeMissing = false,
        IChatAccountWriter? expectedWriter = null)
    {
        ArgumentNullException.ThrowIfNull(rooms);
        Dictionary<string, ChatSummaryResponse> summarySnapshot;
        lock (_gate)
        {
            if (expectedWriter is not null && !ReferenceEquals(expectedWriter, CaptureWriter())) return;
            _rooms = rooms.ToList();
            RebuildRoomIndex_NoLock();
            _roomsLoadedAt = DateTimeOffset.UtcNow;
            summarySnapshot = new Dictionary<string, ChatSummaryResponse>(_summary, StringComparer.OrdinalIgnoreCase);
        }

        if (persistSqlite)
        {
            await PersistRoomsFullAsync(rooms, summarySnapshot, removeMissing, expectedWriter: expectedWriter);
        }
    }

    public async ValueTask<bool> PersistRoomsFullAsync(
        IReadOnlyList<SnChatRoom> rooms,
        IReadOnlyDictionary<string, ChatSummaryResponse>? summary,
        bool removeMissing,
        ChatSyncRepairTarget? completedRepair = null,
        IChatAccountWriter? expectedWriter = null)
    {
        var writer = CaptureWriter();
        if (expectedWriter is not null && !ReferenceEquals(expectedWriter, writer))
        {
            return false;
        }
        ArgumentNullException.ThrowIfNull(rooms);
        if (_writePump is null || rooms.Count == 0 && !removeMissing)
        {
            return completedRepair is null;
        }

        var pairs = new List<(SnChatRoom Room, ChatSummaryResponse? Summary)>(rooms.Count);
        foreach (var room in rooms)
        {
            ChatSummaryResponse? s = null;
            if (summary is not null)
            {
                if (!summary.TryGetValue(room.Id.ToString(), out s))
                {
                    summary.TryGetValue(room.Id.ToString("D"), out s);
                }
            }

            pairs.Add((room, s));
        }

        var commit = completedRepair is null
            ? null
            : new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var op = new UpsertRoomsBatchOp(pairs, ChatMessageSource.Api, removeMissing)
        {
            CompletesRepair = completedRepair,
            CommitResult = commit,
        };
        if (writer is null)
        {
            commit?.TrySetResult(false);
            return false;
        }

        await EnqueueWriteAsync(writer, op).ConfigureAwait(false);
        if (commit is null)
        {
            return true;
        }

        return await commit.Task.ConfigureAwait(false);
    }

    public async ValueTask MarkRoomReadPersistedAsync(Guid roomId, long lastReadSequence = 0)
    {
        var writer = CaptureWriter();
        if (roomId == Guid.Empty)
        {
            return;
        }

        lock (_gate)
        {
            if (_summary.TryGetValue(roomId.ToString(), out var s)
                || _summary.TryGetValue(roomId.ToString("D"), out s))
            {
                s.UnreadCount = 0;
            }
        }

        await EnqueueWriteAsync(writer, new UpdateRoomReadOp(roomId, lastReadSequence, UnreadCount: 0));
    }

    public async ValueTask MarkRoomsReadPersistedAsync(
        MarkRoomsReadOp operation, IChatAccountWriter expectedWriter)
    {
        if (!ReferenceEquals(CaptureWriter(), expectedWriter))
        {
            throw new OperationCanceledException("The chat account changed.");
        }

        var commit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await expectedWriter.EnqueueAsync(operation with { CommitResult = commit }).ConfigureAwait(false);
        if (!await commit.Task.ConfigureAwait(false))
        {
            throw new IOException("全部已读未能写入本地数据库。");
        }

        lock (_gate)
        {
            if (!ReferenceEquals(CaptureWriter(), expectedWriter))
            {
                return;
            }

            foreach (var (roomId, sequence) in operation.Rooms)
            {
                if (_summary.TryGetValue(roomId.ToString("D"), out var summary)
                    && (summary.LastMessage?.RoomSequence ?? 0) <= sequence
                    && (summary.LastMessage?.CreatedAt is not { } created || created <= operation.RequestedAt))
                {
                    summary.UnreadCount = 0;
                }
            }
        }
    }

    public async ValueTask UpdateRoomPreviewPersistedAsync(
        Guid roomId,
        SnChatMessage? lastMessage,
        int? unreadCount,
        long messageSequence = 0,
        DateTimeOffset? changedAt = null)
    {
        var writer = CaptureWriter();
        if (roomId == Guid.Empty)
        {
            return;
        }

        var sequence = messageSequence > 0 ? messageSequence : lastMessage?.RoomSequence ?? 0;
        await EnqueueWriteAsync(writer, new UpdateRoomPreviewOp(
            roomId,
            lastMessage,
            unreadCount,
            changedAt ?? lastMessage?.CreatedAt)
        {
            MessageSequence = sequence,
            ChangedAt = changedAt,
        });
    }

    public bool IsRoomsFresh(TimeSpan? ttl = null)
    {
        var window = ttl ?? DefaultListTtl;
        lock (_gate)
        {
            return _rooms.Count > 0
                   && _roomsLoadedAt is { } at
                   && DateTimeOffset.UtcNow - at < window;
        }
    }

    public async Task<bool> HydrateRoomsFromDiskAsync(CancellationToken cancellationToken = default)
    {
        Guid accountId;
        long accountVersion;
        lock (_gate)
        {
            if (_rooms.Count > 0)
            {
                return true;
            }

            if (_accountId is not { } id || id == Guid.Empty)
            {
                return false;
            }

            accountId = id;
            accountVersion = _accountVersion;
        }

        if (_roomStore is null)
        {
            return false;
        }

        try
        {
            // Read existing SQLite rows first; only probe legacy JSON when the table is empty.
            var rows = await _roomStore.GetRoomsOrderedAsync(cancellationToken, accountId).ConfigureAwait(false);
            if (rows.Count == 0
                && await _roomStore.TryImportLegacyJsonAsync(accountId, cancellationToken).ConfigureAwait(false))
            {
                rows = await _roomStore.GetRoomsOrderedAsync(cancellationToken, accountId).ConfigureAwait(false);
            }
            if (rows.Count == 0)
            {
                return false;
            }

            var rooms = new List<SnChatRoom>(rows.Count);
            var summary = new Dictionary<string, ChatSummaryResponse>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                rooms.Add(ChatRoomMapper.ToRoomDto(row));
                summary[row.RoomId.ToString("D")] = ChatRoomMapper.ToSummary(row);
            }

            lock (_gate)
            {
                if (accountVersion != _accountVersion || cancellationToken.IsCancellationRequested)
                {
                    return false;
                }

                if (_rooms.Count > 0)
                {
                    return true;
                }

                _rooms = rooms;
                RebuildRoomIndex_NoLock();
                _summary = summary;
                // Stale so UI soft-refreshes from network.
                _roomsLoadedAt = DateTimeOffset.UtcNow - DefaultListTtl - TimeSpan.FromSeconds(1);
            }

            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ChatDataCache] SQLite room hydrate: {ex.Message}");
            return false;
        }
    }

    // —— Summary ——

    public bool TryGetSummary(out IReadOnlyDictionary<string, ChatSummaryResponse> summary)
    {
        lock (_gate)
        {
            if (_summary.Count == 0)
            {
                summary = new Dictionary<string, ChatSummaryResponse>();
                return false;
            }

            summary = new Dictionary<string, ChatSummaryResponse>(_summary, StringComparer.OrdinalIgnoreCase);
            return true;
        }
    }

    public void SetSummary(IReadOnlyDictionary<string, ChatSummaryResponse> summary, IChatAccountWriter? expectedWriter = null)
    {
        ArgumentNullException.ThrowIfNull(summary);
        lock (_gate)
        {
            if (expectedWriter is not null && !ReferenceEquals(expectedWriter, CaptureWriter())) return;
            _summary = new Dictionary<string, ChatSummaryResponse>(summary, StringComparer.OrdinalIgnoreCase);
            _summaryLoadedAt = DateTimeOffset.UtcNow;
        }
    }

    // —— Invites ——

    public bool TryGetInvites(out IReadOnlyList<SnChatRoom> invites)
    {
        lock (_gate)
        {
            if (_invites.Count == 0)
            {
                invites = Array.Empty<SnChatRoom>();
                return false;
            }

            invites = _invites.ToList();
            return true;
        }
    }

    public void SetInvites(IReadOnlyList<SnChatRoom> invites)
    {
        ArgumentNullException.ThrowIfNull(invites);
        lock (_gate)
        {
            _invites = invites.ToList();
            _invitesLoadedAt = DateTimeOffset.UtcNow;
        }
    }

    // —— Groups ——

    public bool TryGetGroups(out IReadOnlyList<SnChatGroup> groups)
    {
        lock (_gate)
        {
            if (_groups.Count == 0)
            {
                groups = Array.Empty<SnChatGroup>();
                return false;
            }

            groups = _groups.ToList();
            return true;
        }
    }

    public void SetGroups(IReadOnlyList<SnChatGroup> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        lock (_gate)
        {
            _groups = groups.ToList();
            _groupsLoadedAt = DateTimeOffset.UtcNow;
        }
    }

    // —— Messages ——

    public bool TryGetRoomMessages(Guid roomId, out ChatRoomMessageCacheEntry entry)
    {
        if (roomId == Guid.Empty)
        {
            entry = new ChatRoomMessageCacheEntry { RoomId = roomId };
            return false;
        }

        lock (_gate)
        {
            if (_messages.TryGetValue(roomId, out var found) && found.Messages.Count > 0)
            {
                entry = new ChatRoomMessageCacheEntry
                {
                    RoomId = found.RoomId, LastSyncTimestamp = found.LastSyncTimestamp,
                    LastSyncMessageId = found.LastSyncMessageId, HasMore = found.HasMore,
                    Offset = found.Offset, UpdatedAt = found.UpdatedAt,
                };
                entry.Messages.AddRange(found.Messages);
                entry.KnownIds.UnionWith(found.KnownIds);
                return true;
            }
        }

        entry = new ChatRoomMessageCacheEntry { RoomId = roomId };
        return false;
    }

    public void SetRoomMessages(
        Guid roomId,
        IReadOnlyList<SnChatMessage> messages,
        long lastSyncTimestamp,
        Guid? lastSyncMessageId,
        bool hasMore,
        int offset)
    {
        if (roomId == Guid.Empty)
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(messages);

        lock (_gate)
        {
            if (_accountId is null) return;
            var entry = GetWindow(roomId);
            entry.Messages.Clear();
            entry.KnownIds.Clear();
            // Only confirmed DTOs belong in the keyset window. Local echoes live in PendingSends.
            var skipped = false;
            for (var i = messages.Count - 1; i >= 0; i--)
            {
                var m = messages[i];
                if (m.Id == Guid.Empty) continue;
                if (entry.Messages.Count == MaxMessagesPerRoom)
                {
                    skipped = true;
                    break;
                }
                if (entry.KnownIds.Add(m.Id)) entry.Messages.Add(m);
            }
            entry.Messages.Reverse();
            entry.LastSyncTimestamp = lastSyncTimestamp;
            entry.LastSyncMessageId = lastSyncMessageId;
            entry.HasMore = hasMore || skipped;
            entry.Offset = offset;
            entry.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }

    private ChatRoomMessageCacheEntry GetWindow(Guid roomId)
        => _messages.GetOrAdd(roomId, static id => new ChatRoomMessageCacheEntry { RoomId = id });

    public void ClearMessageWindows()
    {
        lock (_gate)
        {
            _messages.Clear();
            PendingSends.Clear();
        }
    }

    public async ValueTask<bool> UpsertRoomMessageAsync(Guid roomId, SnChatMessage message, ChatMessageSource source = ChatMessageSource.Ws, IChatAccountWriter? expectedWriter = null)
    {
        if (roomId == Guid.Empty || message is null || message.Id == Guid.Empty)
        {
            return false;
        }

        IChatAccountWriter? writer;
        bool added;
        lock (_gate)
        {
            writer = CaptureWriter();
            if (expectedWriter is not null && !ReferenceEquals(expectedWriter, writer))
            {
                return false;
            }

            if (_accountId is null) return false;
            added = UpsertRoomMessageCore(GetWindow(roomId), message, source);
        }

        await EnqueueWriteAsync(writer, new UpsertMessageOp(roomId, message, source)).ConfigureAwait(false);
        return added;
    }

    public ChatSyncRepairTarget? FindPendingRepair(Guid roomId)
    {
        var writer = CaptureWriter();
        if (writer is null || _writePump is null)
        {
            return null;
        }

        foreach (var target in _writePump.PendingSyncRepairs)
        {
            if (target.AccountId == writer.AccountId && target.RoomId == roomId)
            {
                return target;
            }
        }

        return null;
    }

    public ValueTask UpsertHistoryPageAsync(Guid roomId, IReadOnlyList<SnChatMessage> messages, ChatSyncRepairTarget? completedRepair = null)
    {
        var version = Interlocked.Read(ref _accountVersion);
        if (roomId == Guid.Empty || messages.Count == 0 && completedRepair is null)
        {
            return ValueTask.CompletedTask;
        }

        var page = messages.Select(ChatMessageMapper.NormalizeRetraction).Where(message => message.Id != Guid.Empty).ToArray();
        if (page.Length == 0 && completedRepair is null)
        {
            return ValueTask.CompletedTask;
        }

        IChatAccountWriter? writer;
        lock (_gate)
        {
            if (_accountId is null || version != _accountVersion) return ValueTask.CompletedTask;
            writer = CaptureWriter();
            if (page.Length != 0)
            {
                var entry = GetWindow(roomId);
                foreach (var message in page)
                    UpsertRoomMessageCore(entry, message, ChatMessageSource.Api);
            }
        }

        return EnqueueWriteAsync(writer, new UpsertMessagesBatchOp(roomId, page, ChatMessageSource.Api)
        {
            CompletesRepair = completedRepair,
        });
    }

    private static bool UpsertRoomMessageCore(ChatRoomMessageCacheEntry entry, SnChatMessage message, ChatMessageSource source)
    {
        if (message.Id != Guid.Empty)
        {
            if (!entry.KnownIds.Add(message.Id))
            {
                // Update existing payload in place
                for (var i = 0; i < entry.Messages.Count; i++)
                {
                    if (entry.Messages[i].Id == message.Id)
                    {
                        entry.Messages[i] = ChatMessageMapper.MergeExistingMessage(entry.Messages[i], message, source);
                        entry.UpdatedAt = DateTimeOffset.UtcNow;
                        return false;
                    }
                }

                return false;
            }
        }

        // Append in room sequence order when possible
        if (entry.Messages.Count > 0 && message.RoomSequence > 0)
        {
            var last = entry.Messages[^1];
            if (message.RoomSequence < last.RoomSequence)
            {
                var idx = entry.Messages.Count - 1;
                while (idx >= 0 && entry.Messages[idx].RoomSequence > message.RoomSequence)
                {
                    idx--;
                }

                entry.Messages.Insert(idx + 1, message);
                TrimEntryMessages_NoLock(entry);
                entry.UpdatedAt = DateTimeOffset.UtcNow;
                return true;
            }
        }

        entry.Messages.Add(message);
        entry.Offset = Math.Max(entry.Offset, entry.Messages.Count);
        TrimEntryMessages_NoLock(entry);
        entry.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }

    /// <summary>Drop oldest messages beyond the per-room window (caller holds the entry lock).</summary>
    private static void TrimEntryMessages_NoLock(ChatRoomMessageCacheEntry entry)
    {
        var excess = entry.Messages.Count - MaxMessagesPerRoom;
        if (excess <= 0)
        {
            return;
        }

        for (var i = 0; i < excess; i++)
        {
            var old = entry.Messages[i];
            if (old.Id != Guid.Empty)
            {
                entry.KnownIds.Remove(old.Id);
            }
        }

        entry.Messages.RemoveRange(0, excess);
        entry.HasMore = true;
    }

    public void UpdateRoomSyncCursor(Guid roomId, long lastSyncTimestamp, Guid? lastSyncMessageId)
    {
        if (roomId == Guid.Empty)
        {
            return;
        }

        lock (_gate)
        {
            if (_accountId is null) return;
            var entry = GetWindow(roomId);
            entry.LastSyncTimestamp = lastSyncTimestamp;
            entry.LastSyncMessageId = lastSyncMessageId;
            entry.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }

    public async ValueTask InvalidateRoomMessagesAsync(Guid roomId)
    {
        if (roomId == Guid.Empty) return;
        IChatAccountWriter? writer;
        lock (_gate)
        {
            writer = CaptureWriter();
            _messages.Remove(roomId);
            PendingSends.Clear(roomId);
        }
        await EnqueueWriteAsync(writer, new DeleteRoomMessagesOp(roomId));
    }

    public ValueTask RetractRoomMessageAsync(Guid roomId, Guid messageId, DateTimeOffset deletedAt)
    {
        if (roomId == Guid.Empty || messageId == Guid.Empty)
        {
            return ValueTask.CompletedTask;
        }

        IChatAccountWriter? writer;
        lock (_gate)
        {
            writer = CaptureWriter();
            if (_messages.TryGetValue(roomId, out var entry))
            {
                var index = entry.Messages.FindIndex(message => message.Id == messageId);
                if (index >= 0)
                {
                    entry.Messages[index] = ChatMessageMapper.RetractedMessage(entry.Messages[index], deletedAt);
                }
            }
        }

        return EnqueueWriteAsync(writer, new UpsertMessageOp(roomId, new SnChatMessage
        {
            Id = messageId,
            ChatRoomId = roomId,
            DeletedAt = deletedAt,
        }, ChatMessageSource.Ws));
    }

    public async ValueTask RemoveRoomMessageAsync(Guid roomId, Guid messageId, string? clientMessageId = null)
    {
        if (roomId == Guid.Empty) return;
        IChatAccountWriter? writer;
        lock (_gate)
        {
            writer = CaptureWriter();
            if (_messages.TryGetValue(roomId, out var entry))
            {
                for (var i = entry.Messages.Count - 1; i >= 0; i--)
                {
                    var m = entry.Messages[i];
                    var idMatch = messageId != Guid.Empty && m.Id == messageId;
                    var clientMatch = !string.IsNullOrEmpty(clientMessageId)
                                      && string.Equals(m.ClientMessageId, clientMessageId, StringComparison.Ordinal);
                    if (idMatch || clientMatch)
                    {
                        if (m.Id != Guid.Empty)
                        {
                            entry.KnownIds.Remove(m.Id);
                        }

                        entry.Messages.RemoveAt(i);
                    }
                }

                entry.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }

        await EnqueueWriteAsync(writer, new DeleteMessageOp(roomId, messageId, clientMessageId));
    }

    public IChatAccountWriter? CaptureWriter()
    {
        lock (_gate)
        {
            var writer = _writePump?.CurrentWriter;
            if (_accountId is not { } accountId || writer is null || writer.AccountId != accountId)
            {
                return null;
            }

            if (_writerGeneration == 0)
            {
                _writerGeneration = writer.Generation;
            }

            return writer.Generation == _writerGeneration ? writer : null;
        }
    }

    private static async ValueTask EnqueueWriteAsync(IChatAccountWriter? writer, ChatWriteOp op)
    {
        if (writer is null)
        {
            return;
        }

        try
        {
            await writer.EnqueueAsync(op).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ChatDataCache] dual-write enqueue: {ex.Message}");
        }
    }

    // —— Members ——

    public bool TryGetRoomMembers(Guid roomId, out IReadOnlyList<SnChatMember> members, out DateTimeOffset loadedAt)
    {
        members = Array.Empty<SnChatMember>();
        loadedAt = default;
        if (roomId == Guid.Empty)
        {
            return false;
        }

        lock (_memberGate)
        {
            if (!_members.TryGetValue(roomId, out var entry) || entry.Members.Count == 0)
            {
                return false;
            }

            entry.LastAccessSequence = ++_memberAccessSequence;
            members = entry.Members.ToList();
            loadedAt = entry.LoadedAt;
            return true;
        }
    }

    public void SetRoomMembers(Guid roomId, IReadOnlyList<SnChatMember> members)
    {
        if (roomId == Guid.Empty)
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(members);
        lock (_memberGate)
        {
            _members[roomId] = new MemberCacheEntry
            {
                Members = members.ToList(),
                LoadedAt = DateTimeOffset.UtcNow,
                LastAccessSequence = ++_memberAccessSequence,
            };

            while (_members.Count > MaxMemberRooms)
            {
                var oldest = _members.MinBy(static kv => kv.Value.LastAccessSequence);
                if (!_members.Remove(oldest.Key))
                {
                    break;
                }
            }
        }
    }

    public bool IsRoomMembersFresh(Guid roomId, TimeSpan? ttl = null)
    {
        var window = ttl ?? DefaultMembersTtl;
        lock (_memberGate)
        {
            if (!_members.TryGetValue(roomId, out var entry) || entry.Members.Count == 0)
            {
                return false;
            }

            entry.LastAccessSequence = ++_memberAccessSequence;
            return DateTimeOffset.UtcNow - entry.LoadedAt < window;
        }
    }

    private sealed class MemberCacheEntry
    {
        public required List<SnChatMember> Members { get; init; }

        public DateTimeOffset LoadedAt { get; init; }

        public long LastAccessSequence { get; set; }
    }
}
