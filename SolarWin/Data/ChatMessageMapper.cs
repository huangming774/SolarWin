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

        ApplyDtoToEntity(entity, dto, effectiveRoomId, replaceBlobs: true);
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

    private static void ApplyDtoToEntity(
        ChatMessageEntity entity,
        SnChatMessage dto,
        Guid roomId,
        bool replaceBlobs)
    {
        entity.MessageId = dto.Id;
        entity.RoomId = roomId;
        entity.RoomSequence = dto.RoomSequence;
        entity.CreatedAt = dto.CreatedAt;
        entity.UpdatedAt = dto.UpdatedAt;
        entity.DeletedAt = dto.DeletedAt;
        entity.Type = dto.Type;
        entity.Content = dto.Content;
        entity.SenderId = dto.SenderId;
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

        if (replaceBlobs)
        {
            entity.Ciphertext = CloneBytes(crypto?.Ciphertext ?? dto.Ciphertext);
            entity.EncryptionHeader = CloneBytes(crypto?.Header ?? dto.EncryptionHeader);
            entity.EncryptionSignature = CloneBytes(crypto?.Signature ?? dto.EncryptionSignature);
        }

        entity.PayloadJson = SerializePayloadWithoutBlobs(dto);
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
