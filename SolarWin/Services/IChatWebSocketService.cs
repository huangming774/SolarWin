using System.Text.Json;

namespace SolarWin.Services;

public enum ChatWsConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Error,
}

/// <summary>
/// Solar Network gateway WebSocket (<c>wss://api.solian.app/ws</c>), same as Solian client.
/// </summary>
public interface IChatWebSocketService : IAsyncDisposable
{
    ChatWsConnectionState State { get; }

    event EventHandler<ChatWsConnectionState>? StateChanged;

    event EventHandler<ChatWsPacket>? PacketReceived;

    event Func<ChatWsPacket, CancellationToken, Task>? OrderedPacketReceived;

    Task ConnectAsync(CancellationToken cancellationToken = default);

    Task DisconnectAsync();

    Task<bool> TrySendPingAsync(CancellationToken cancellationToken = default);

    Task<bool> TrySendPacketAsync(string type, object? data, string? endpoint = null, CancellationToken cancellationToken = default);

    Task<bool> TrySendReadReceiptAsync(Guid roomId, CancellationToken cancellationToken = default);
}

public sealed class ChatWsPacket
{
    public required string Type { get; init; }

    public JsonElement? Data { get; init; }

    public string? Endpoint { get; init; }

    public string? ErrorMessage { get; init; }

    internal bool TryGetRetraction(out Guid roomId, out Guid targetId, out DateTimeOffset deletedAt)
    {
        roomId = targetId = Guid.Empty;
        deletedAt = default;
        if (Data is not { ValueKind: JsonValueKind.Object } data)
        {
            return false;
        }

        static bool IsDelete(string? type) => type?.Equals("messages.delete", StringComparison.OrdinalIgnoreCase) == true
            || type?.Equals("message.delete", StringComparison.OrdinalIgnoreCase) == true;

        if (!IsDelete(Type) && !(data.TryGetProperty("type", out var kind)
            && kind.ValueKind == JsonValueKind.String && IsDelete(kind.GetString())))
        {
            return false;
        }

        if (data.TryGetProperty("chat_room_id", out var room) && room.ValueKind == JsonValueKind.String)
        {
            room.TryGetGuid(out roomId);
        }

        if (data.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("message_id", out var target) && target.ValueKind == JsonValueKind.String)
        {
            target.TryGetGuid(out targetId);
        }
        else if (data.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
        {
            id.TryGetGuid(out targetId);
        }

        deletedAt = DateTimeOffset.UtcNow;
        if (data.TryGetProperty("deleted_at", out var time) && time.ValueKind == JsonValueKind.String
            && time.TryGetDateTimeOffset(out var parsed))
        {
            deletedAt = parsed;
        }

        return targetId != Guid.Empty;
    }

    public string RawJson { get; init; } = string.Empty;
}
