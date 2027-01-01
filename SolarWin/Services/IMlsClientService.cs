using SolarWin.Models;

namespace SolarWin.Services;

public sealed record MlsOutgoingMessage(SendMessageRequest Request, string ClientMessageId, long Epoch);

public interface IMlsClientService
{
    bool IsRoomReadyLocally(SnChatRoom? room) => room is null || !MlsRoomSendPolicy.RequiresLocalMlsState(room);
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task EnsureRoomAsync(SnChatRoom room, bool addMissingMembers = false, CancellationToken cancellationToken = default);
    Task<SnChatRoom> EnableRoomAsync(Guid roomId, CancellationToken cancellationToken = default);
    Task<MlsOutgoingMessage> EncryptMessageAsync(
        SnChatRoom room,
        string? content,
        IReadOnlyList<string> attachmentIds,
        Guid? repliedMessageId,
        Guid? forwardedMessageId = null,
        CancellationToken cancellationToken = default,
        string? clientMessageId = null);
    Task<bool> TryDecryptMessageAsync(SnChatRoom room, SnChatMessage message, CancellationToken cancellationToken = default, Guid? expectedAccountId = null);
    Task<int> TryDecryptMessagesBatchAsync(SnChatRoom room, IReadOnlyList<SnChatMessage> messages, CancellationToken cancellationToken = default, Guid? expectedAccountId = null);
    Task<int> ProcessPendingEnvelopesAsync(CancellationToken cancellationToken = default);
    Task ResetAndRebootstrapAsync(SnChatRoom room, CancellationToken cancellationToken = default);
    Task ResetAsync(CancellationToken cancellationToken = default);
}
