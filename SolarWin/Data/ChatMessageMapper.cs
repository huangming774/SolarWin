using System.Text.Json;
using SolarWin.Data.Entities;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Data;

/// <summary>
/// Maps <see cref="SnChatMessage"/> ↔ <see cref="ChatMessageEntity"/>.
/// PayloadJson = raw API DTO without encryption byte[] (those live in BLOB columns).
/// </summary>
public static class ChatMessageMapper
{
    private static readonly JsonSerializerOptions JsonOptions = JsonDefaults.Options;

    public static ChatMessageEntity ToEntity(
        SnChatMessage dto,
        Guid roomId,
        ChatMessageSource source,
        DateTimeOffset? syncedAt = null)
    {
        ArgumentNullException.ThrowIfNull(dto);

        var effectiveRoomId = roomId != Guid.Empty ? roomId : dto.ChatRoomId;
        var entity = new ChatMessageEntity
        {
            RowId = Guid.NewGuid(),
            SyncedAt = syncedAt ?? DateTimeOffset.UtcNow,
            Source = source,
        };
        ApplyDtoToEntity(entity, dto, effectiveRoomId, replaceBlobs: true);
        return entity;
    }

    /// <summary>Overwrite scalar/BLOB/payload on an existing row (keeps <see cref="ChatMessageEntity.RowId"/>).</summary>
    public static void UpdateEntity(
        ChatMessageEntity entity,
        SnChatMessage dto,
        Guid roomId,
        ChatMessageSource? source = null,
        DateTimeOffset? syncedAt = null)
        => UpdateEntity(entity, dto, roomId, source, syncedAt, preSerializedPayload: null);

    internal static void UpdateEntity(
        ChatMessageEntity entity,
        SnChatMessage dto,
        Guid roomId,
        ChatMessageSource? source,
        DateTimeOffset? syncedAt,
        string? preSerializedPayload)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(dto);

        var effectiveRoomId = roomId != Guid.Empty ? roomId : dto.ChatRoomId;
        if (source is { } s)
        {
            entity.Source = s;
        }

        if (syncedAt is { } t)
        {
            entity.SyncedAt = t;
        }
        else
        {
            entity.SyncedAt = DateTimeOffset.UtcNow;
        }

        ApplyDtoToEntity(entity, dto, effectiveRoomId, replaceBlobs: true, preSerializedPayload);
    }

    internal static bool IsPersistedStateUnchanged(
        ChatMessageEntity entity,
        SnChatMessage dto,
        Guid roomId,
        out string payloadJson)
    {
        payloadJson = SerializePayloadWithoutBlobs(dto);
        if (!string.Equals(entity.PayloadJson, payloadJson, StringComparison.Ordinal))
        {
            return false;
        }

        var normalizedClientId = string.IsNullOrWhiteSpace(dto.ClientMessageId)
            ? null
            : dto.ClientMessageId;
        var crypto = dto.GetEncryptionMeta();
        var scheme = crypto?.Scheme ?? dto.EncryptionScheme;
        var epoch = crypto?.Epoch ?? dto.EncryptionEpoch;
        var ciphertext = crypto?.Ciphertext ?? dto.Ciphertext;
        var header = crypto?.Header ?? dto.EncryptionHeader;
        var signature = crypto?.Signature ?? dto.EncryptionSignature;

        return entity.MessageId == dto.Id
            && entity.RoomId == roomId
            && entity.RoomSequence == dto.RoomSequence
            && entity.CreatedAt == dto.CreatedAt
            && entity.UpdatedAt == dto.UpdatedAt
            && entity.DeletedAt == dto.DeletedAt
            && string.Equals(entity.Type, dto.Type, StringComparison.Ordinal)
            && string.Equals(entity.Content, dto.Content, StringComparison.Ordinal)
            && entity.SenderId == dto.SenderId
            && string.Equals(entity.ClientMessageId, normalizedClientId, StringComparison.Ordinal)
            && entity.IsEncrypted == dto.IsEncrypted
            && entity.RepliedMessageId == dto.RepliedMessageId
            && entity.ForwardedMessageId == dto.ForwardedMessageId
            && string.Equals(entity.EncryptionScheme, scheme, StringComparison.Ordinal)
            && entity.EncryptionEpoch == epoch
            && string.Equals(entity.EncryptionMessageType, dto.EncryptionMessageType, StringComparison.Ordinal)
            && string.Equals(entity.Nonce, dto.Nonce, StringComparison.Ordinal)
            && BytesEqual(entity.Ciphertext, ciphertext)
            && BytesEqual(entity.EncryptionHeader, header)
            && BytesEqual(entity.EncryptionSignature, signature);
    }

    public static SnChatMessage ToDto(ChatMessageEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        SnChatMessage dto;
        if (!string.IsNullOrWhiteSpace(entity.PayloadJson))
        {
            try
            {
                dto = JsonSerializer.Deserialize<SnChatMessage>(entity.PayloadJson, JsonOptions)
                      ?? new SnChatMessage();
            }
            catch
            {
                dto = new SnChatMessage();
            }
        }
        else
        {
            dto = new SnChatMessage();
        }

        // Column scalars + BLOBs are authoritative for indexed / crypto fields.
        dto.Id = entity.MessageId;
        dto.ChatRoomId = entity.RoomId;
        dto.RoomSequence = entity.RoomSequence;
        dto.CreatedAt = entity.CreatedAt;
        dto.UpdatedAt = entity.UpdatedAt;
        dto.DeletedAt = entity.DeletedAt;
        dto.Type = entity.Type;
        dto.Content = entity.Content;
        dto.SenderId = entity.SenderId;
        dto.ClientMessageId = entity.ClientMessageId;
        dto.IsEncrypted = entity.IsEncrypted;
        dto.RepliedMessageId = entity.RepliedMessageId;
        dto.ForwardedMessageId = entity.ForwardedMessageId;
        dto.EncryptionScheme = entity.EncryptionScheme;
        dto.EncryptionEpoch = entity.EncryptionEpoch;
        dto.EncryptionMessageType = entity.EncryptionMessageType;
        dto.Nonce = entity.Nonce;
        dto.Ciphertext = CloneBytes(entity.Ciphertext);
        dto.EncryptionHeader = CloneBytes(entity.EncryptionHeader);
        dto.EncryptionSignature = CloneBytes(entity.EncryptionSignature);
        dto.EncryptionMeta = dto.GetEncryptionMeta();

        return dto;
    }

    internal static SnChatMessage MergeExistingMessage(
        SnChatMessage existing,
        SnChatMessage incoming,
        ChatMessageSource source)
    {
        if (incoming.DeletedAt is { } deleted)
        {
            return RetractedMessage(existing.Id == Guid.Empty ? incoming : existing, deleted);
        }

        if (existing.DeletedAt is { } previousDeletion)
        {
            return existing.RoomSequence <= 0 && incoming.RoomSequence > 0
                ? RetractedMessage(incoming, previousDeletion)
                : existing;
        }

        // Adopt the server identity even if the client clock put its optimistic row later.
        var adoptingOptimistic = existing.Id == Guid.Empty && incoming.Id != Guid.Empty;
        if (existing.Id != Guid.Empty && incoming.Id == Guid.Empty)
        {
            return existing;
        }

        var existingRevision = MessageRevision(existing);
        var incomingRevision = MessageRevision(incoming);
        if (!adoptingOptimistic && incomingRevision < existingRevision)
        {
            return existing;
        }

        var merged = incoming.ShallowCopy();
        merged.ClientMessageId ??= existing.ClientMessageId;
        merged.CreatedAt ??= existing.CreatedAt;
        if (merged.RoomSequence <= 0)
        {
            merged.RoomSequence = existing.RoomSequence;
        }

        // Omitted fields stay. A history row often repeats the body and drops attachments.
        if (string.IsNullOrEmpty(merged.Content))
        {
            merged.Content = existing.Content;
        }

        var clearsAttachments = source == ChatMessageSource.Ws
            && incomingRevision > existingRevision
            && incoming.Attachments is { Count: 0 };
        if (merged.Attachments is not { Count: > 0 } && !clearsAttachments)
        {
            merged.Attachments = existing.Attachments;
        }

        merged.Sender ??= existing.Sender;
        if (merged.SenderId == Guid.Empty)
        {
            merged.SenderId = existing.SenderId;
        }

        merged.Type ??= existing.Type;
        merged.Meta ??= existing.Meta;
        merged.IsEncrypted |= existing.IsEncrypted;
        merged.EncryptionMeta ??= existing.EncryptionMeta;
        merged.Ciphertext ??= existing.Ciphertext;
        merged.EncryptionHeader ??= existing.EncryptionHeader;
        merged.EncryptionSignature ??= existing.EncryptionSignature;
        merged.EncryptionScheme ??= existing.EncryptionScheme;
        merged.EncryptionEpoch ??= existing.EncryptionEpoch;
        merged.EncryptionMessageType ??= existing.EncryptionMessageType;
        merged.Nonce ??= existing.Nonce;

        // Same revision is not a newer edit. Keep the stored body and edit time
        // when the incoming copy did not carry its own edit.
        if (incomingRevision == existingRevision && incoming.EditedAt is null && existing.EditedAt is { } edited)
        {
            merged.Content = existing.Content;
            merged.EditedAt = edited;
        }
        else
        {
            merged.EditedAt ??= existing.EditedAt;
        }

        merged.UpdatedAt ??= existing.UpdatedAt;
        return merged;
    }

    internal static SnChatMessage NormalizeRetraction(SnChatMessage message)
    {
        if (message.DeletedAt is { } deletedAt)
        {
            return RetractedMessage(message, deletedAt);
        }

        if (message.Type is not ("messages.delete" or "message.delete")
            || message.Meta is null || !message.Meta.TryGetValue("message_id", out var target)
            || target.ValueKind != JsonValueKind.String || !Guid.TryParse(target.GetString(), out var id)
            || id == Guid.Empty)
        {
            return message;
        }

        return RetractedMessage(new SnChatMessage { Id = id, ChatRoomId = message.ChatRoomId },
            message.DeletedAt ?? message.UpdatedAt ?? message.CreatedAt ?? DateTimeOffset.UtcNow);
    }

    internal static SnChatMessage RetractedMessage(SnChatMessage message, DateTimeOffset deletedAt)
        => new()
        {
            Id = message.Id,
            ChatRoomId = message.ChatRoomId,
            ClientMessageId = message.ClientMessageId,
            RoomSequence = message.RoomSequence,
            SenderId = message.SenderId,
            CreatedAt = message.CreatedAt,
            DeletedAt = message.DeletedAt ?? deletedAt,
            Type = "text",
            Content = "（已删除）",
        };

    private static DateTimeOffset MessageRevision(SnChatMessage message)
    {
        var updated = message.UpdatedAt ?? message.CreatedAt ?? DateTimeOffset.MinValue;
        if (message.EditedAt is { } edited && edited > updated)
        {
            updated = edited;
        }

        return message.DeletedAt is { } deleted && deleted > updated ? deleted : updated;
    }

    private static void ApplyDtoToEntity(
        ChatMessageEntity entity,
        SnChatMessage dto,
        Guid roomId,
        bool replaceBlobs,
        string? preSerializedPayload = null)
    {
        entity.MessageId = dto.Id;
        entity.RoomId = roomId;
        entity.RoomSequence = dto.RoomSequence;
        entity.CreatedAt = dto.CreatedAt;
        entity.CreatedAtUnixMs = dto.CreatedAt?.ToUnixTimeMilliseconds();
        entity.EffectiveTimeUnixMs = (dto.CreatedAt ?? entity.SyncedAt).ToUnixTimeMilliseconds();
        entity.UpdatedAt = dto.UpdatedAt;
        entity.DeletedAt = dto.DeletedAt;
        entity.Type = dto.Type;
        entity.Content = dto.Content;
        entity.SenderId = dto.SenderId;
        entity.SenderAccountId = ExtractSenderAccountId(dto);
        entity.SenderDisplayName = ExtractSenderDisplayName(dto);
        entity.ClientMessageId = string.IsNullOrWhiteSpace(dto.ClientMessageId)
            ? null
            : dto.ClientMessageId;
        entity.IsEncrypted = dto.IsEncrypted;
        entity.RepliedMessageId = dto.RepliedMessageId;
        entity.ForwardedMessageId = dto.ForwardedMessageId;
        var crypto = dto.GetEncryptionMeta();
        entity.EncryptionScheme = crypto?.Scheme ?? dto.EncryptionScheme;
        entity.EncryptionEpoch = crypto?.Epoch ?? dto.EncryptionEpoch;
        entity.EncryptionMessageType = dto.EncryptionMessageType;
        entity.Nonce = dto.Nonce;
        entity.PayloadHash = ComputeFastDtoFingerprint(dto, roomId);

        if (replaceBlobs)
        {
            var nextCiphertext = crypto?.Ciphertext ?? dto.Ciphertext;
            if (!BytesEqual(entity.Ciphertext, nextCiphertext))
            {
                entity.Ciphertext = CloneBytes(nextCiphertext);
            }

            var nextHeader = crypto?.Header ?? dto.EncryptionHeader;
            if (!BytesEqual(entity.EncryptionHeader, nextHeader))
            {
                entity.EncryptionHeader = CloneBytes(nextHeader);
            }

            var nextSignature = crypto?.Signature ?? dto.EncryptionSignature;
            if (!BytesEqual(entity.EncryptionSignature, nextSignature))
            {
                entity.EncryptionSignature = CloneBytes(nextSignature);
            }
        }

        var nextPayload = preSerializedPayload ?? SerializePayloadWithoutBlobs(dto);
        if (!string.Equals(entity.PayloadJson, nextPayload, StringComparison.Ordinal))
        {
            entity.SetPayloadJson(nextPayload, dto.Type);
        }
        else
        {
            // Ensure routing matches current dto.Type (e.g. normal message -> ColdPayload, retraction -> HotPayloadJson).
            entity.SetPayloadJson(entity.PayloadJson, dto.Type);
        }
    }

    internal static string? ExtractSenderAccountId(SnChatMessage dto)
    {
        var id = dto.Sender?.AccountId is { } direct && direct != Guid.Empty
            ? direct
            : dto.Sender?.Account?.Id is { } nested && nested != Guid.Empty
                ? nested
                : Guid.Empty;
        return id == Guid.Empty ? null : id.ToString("D").ToLowerInvariant();
    }

    internal static string? ExtractSenderDisplayName(SnChatMessage dto)
    {
        var sender = dto.Sender;
        if (sender is null) return null;

        ReadOnlySpan<string?> candidates =
        [
            sender.Nick,
            sender.Username,
            sender.Account?.Nick,
            sender.Account?.Name,
        ];
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Length <= 128 ? candidate : candidate[..128];
            }
        }

        return null;
    }

    /// <summary>
    /// Zero-allocation 64-bit FNV-1a fingerprint over all persisted <see cref="SnChatMessage"/> fields
    /// (including reactions, attachments, reply/forward/thread metadata, sender, and crypto headers).
    /// Allows <c>ChatWritePump</c> to skip 11 KB JSON serialization and cold-table fetches in nanoseconds
    /// when a sync batch re-delivers an unchanged message.
    /// </summary>
    internal static long ComputeFastDtoFingerprint(SnChatMessage dto, Guid effectiveRoomId)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        var h = fnvOffset;

        static void MixLong(ref ulong hash, long v)
        {
            hash ^= (ulong)v;
            hash *= fnvPrime;
        }

        static void MixGuid(ref ulong hash, Guid g)
        {
            Span<byte> bytes = stackalloc byte[16];
            g.TryWriteBytes(bytes);
            MixLong(ref hash, System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(bytes[..8]));
            MixLong(ref hash, System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]));
        }

        static void MixString(ref ulong hash, string? s)
        {
            if (s is null)
            {
                MixLong(ref hash, -1);
                return;
            }

            MixLong(ref hash, s.Length);
            foreach (var ch in s)
            {
                hash ^= ch;
                hash *= fnvPrime;
            }
        }

        static void MixTime(ref ulong hash, DateTimeOffset? t)
        {
            if (t is not { } v)
            {
                MixLong(ref hash, long.MinValue);
                return;
            }

            MixLong(ref hash, v.UtcTicks);
            MixLong(ref hash, v.Offset.Ticks);
        }

        static void MixBytes(ref ulong hash, byte[]? b)
        {
            if (b is null)
            {
                MixLong(ref hash, -1);
                return;
            }

            MixLong(ref hash, b.Length);
            if (b.Length > 0)
            {
                var step = Math.Max(1, b.Length / 16);
                for (var i = 0; i < b.Length; i += step)
                {
                    hash ^= b[i];
                    hash *= fnvPrime;
                }
            }
        }

        MixGuid(ref h, effectiveRoomId);
        MixGuid(ref h, dto.Id);
        MixLong(ref h, dto.RoomSequence);
        MixTime(ref h, dto.CreatedAt);
        MixTime(ref h, dto.UpdatedAt);
        MixTime(ref h, dto.EditedAt);
        MixTime(ref h, dto.DeletedAt);
        MixString(ref h, dto.Type);
        MixString(ref h, dto.Content);
        MixGuid(ref h, dto.SenderId);
        MixString(ref h, string.IsNullOrWhiteSpace(dto.ClientMessageId) ? null : dto.ClientMessageId);
        MixLong(ref h, dto.IsEncrypted ? 1 : 0);
        MixGuid(ref h, dto.RepliedMessageId ?? Guid.Empty);
        MixString(ref h, dto.RepliedMessage?.Content);
        MixGuid(ref h, dto.ForwardedMessageId ?? Guid.Empty);
        MixString(ref h, dto.ForwardedMessage?.Content);
        MixGuid(ref h, dto.ThreadId ?? Guid.Empty);
        MixLong(ref h, dto.IsThreadRoot ? 1 : 0);
        MixLong(ref h, dto.ThreadRepliesCount);

        var crypto = dto.GetEncryptionMeta();
        MixString(ref h, crypto?.Scheme ?? dto.EncryptionScheme);
        MixLong(ref h, crypto?.Epoch ?? dto.EncryptionEpoch ?? -1);
        MixString(ref h, dto.EncryptionMessageType);
        MixString(ref h, dto.Nonce);
        MixBytes(ref h, crypto?.Ciphertext ?? dto.Ciphertext);
        MixBytes(ref h, crypto?.Header ?? dto.EncryptionHeader);
        MixBytes(ref h, crypto?.Signature ?? dto.EncryptionSignature);

        if (dto.Sender is { } sender)
        {
            MixGuid(ref h, sender.Id);
            MixGuid(ref h, sender.AccountId);
            MixString(ref h, sender.Nick);
            MixString(ref h, sender.Username);
            MixGuid(ref h, sender.Account?.Id ?? Guid.Empty);
            MixString(ref h, sender.Account?.Nick);
            MixString(ref h, sender.Account?.Name);
        }
        else
        {
            MixLong(ref h, 0);
        }

        if (dto.Attachments is { } atts)
        {
            MixLong(ref h, atts.Count);
            for (var i = 0; i < atts.Count; i++)
            {
                var a = atts[i];
                MixString(ref h, a.Id);
                MixString(ref h, a.Name);
                MixString(ref h, a.Url);
                MixLong(ref h, a.Size);
            }
        }
        else
        {
            MixLong(ref h, -1);
        }

        if (dto.ReactionsCount is { } rc)
        {
            MixLong(ref h, rc.Count);
            long orderIndependent = 0;
            foreach (var (k, v) in rc)
            {
                var entry = fnvOffset;
                MixString(ref entry, k);
                MixLong(ref entry, v);
                orderIndependent ^= (long)entry;
            }
            MixLong(ref h, orderIndependent);
        }
        else
        {
            MixLong(ref h, -1);
        }

        if (dto.ReactionsMade is { } rm)
        {
            MixLong(ref h, rm.Count);
            long orderIndependent = 0;
            foreach (var (k, v) in rm)
            {
                var entry = fnvOffset;
                MixString(ref entry, k);
                MixLong(ref entry, v ? 1 : 0);
                orderIndependent ^= (long)entry;
            }
            MixLong(ref h, orderIndependent);
        }
        else
        {
            MixLong(ref h, -1);
        }

        if (dto.Reactions is { } reactions)
        {
            MixLong(ref h, reactions.Count);
            for (var i = 0; i < reactions.Count; i++)
            {
                MixGuid(ref h, reactions[i].Id);
                MixString(ref h, reactions[i].Symbol);
            }
        }
        else
        {
            MixLong(ref h, -1);
        }

        if (dto.Meta is { } meta)
        {
            MixLong(ref h, meta.Count);
            long metaOrderIndependent = 0;
            foreach (var (k, v) in meta)
            {
                var entry = fnvOffset;
                MixString(ref entry, k);
                MixString(ref entry, v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText());
                metaOrderIndependent ^= (long)entry;
            }
            MixLong(ref h, metaOrderIndependent);
        }
        else
        {
            MixLong(ref h, -1);
        }

        var signed = (long)h;
        return signed == 0 ? 1L : signed;
    }

    private static bool BytesEqual(byte[]? a, byte[]? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.AsSpan().SequenceEqual(b);
    }

    /// <summary>
    /// Serialize DTO for PayloadJson with encryption byte[] omitted.
    /// Does <b>not</b> mutate <paramref name="dto"/>. Fast path skips blob encode when none present;
    /// otherwise serializes a shallow projection without blob fields (no full-graph blob base64).
    /// </summary>
    public static string SerializePayloadWithoutBlobs(SnChatMessage dto)
    {
        ArgumentNullException.ThrowIfNull(dto);

        if (dto.Ciphertext is null && dto.EncryptionHeader is null && dto.EncryptionSignature is null && dto.EncryptionMeta is null)
        {
            return JsonSerializer.Serialize(dto, JsonOptions);
        }

        // Projection: same public shape, blobs left null so WhenWritingNull omits them.
        // New instance — never mutates caller's dto (shared instances / throw safety).
        var projection = new SnChatMessage
        {
            CreatedAt = dto.CreatedAt,
            UpdatedAt = dto.UpdatedAt,
            DeletedAt = dto.DeletedAt,
            Id = dto.Id,
            RoomSequence = dto.RoomSequence,
            Type = dto.Type,
            Content = dto.Content,
            IsEncrypted = dto.IsEncrypted,
            Ciphertext = null,
            EncryptionHeader = null,
            EncryptionSignature = null,
            EncryptionScheme = dto.EncryptionScheme,
            EncryptionEpoch = dto.EncryptionEpoch,
            EncryptionMessageType = dto.EncryptionMessageType,
            ClientMessageId = dto.ClientMessageId,
            Meta = dto.Meta,
            MembersMentioned = dto.MembersMentioned,
            Nonce = dto.Nonce,
            EditedAt = dto.EditedAt,
            Attachments = dto.Attachments,
            ReactionsCount = dto.ReactionsCount,
            ReactionsMade = dto.ReactionsMade,
            Reactions = dto.Reactions,
            RepliedMessageId = dto.RepliedMessageId,
            RepliedMessage = dto.RepliedMessage,
            ForwardedMessageId = dto.ForwardedMessageId,
            ForwardedMessage = dto.ForwardedMessage,
            ThreadId = dto.ThreadId,
            IsThreadRoot = dto.IsThreadRoot,
            ThreadRepliesCount = dto.ThreadRepliesCount,
            SenderId = dto.SenderId,
            Sender = dto.Sender,
            ChatRoomId = dto.ChatRoomId,
            ChatRoom = dto.ChatRoom,
            ResourceIdentifier = dto.ResourceIdentifier,
        };

        return JsonSerializer.Serialize(projection, JsonOptions);
    }

    private static byte[]? CloneBytes(byte[]? source)
        => source is { Length: > 0 } ? (byte[])source.Clone() : source is { Length: 0 } ? [] : null;

    private static Guid? ReadThreadId(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.TryGetProperty("thread_id", out var value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out var id)
                ? id
                : null;
        }
        catch { return null; }
    }

    private static bool ReadBool(string? payload, string name)
    {
        if (string.IsNullOrWhiteSpace(payload)) return false;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.True;
        }
        catch { return false; }
    }

    private static int ReadInt(string? payload, string name)
    {
        if (string.IsNullOrWhiteSpace(payload)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.TryGetProperty(name, out var value)
                && value.TryGetInt32(out var result)
                ? result
                : 0;
        }
        catch { return 0; }
    }
}
