using CommunityToolkit.Mvvm.Input;
using SolarWin.Data.Entities;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

public partial class ChatDetailViewModel
{
    // Navigation can create a second view model while the old room still has HTTP requests in flight.
    private static readonly RoomSendQueue Outbox = new();
    private int _queuedSends;

    [RelayCommand(CanExecute = nameof(CanSend), AllowConcurrentExecutions = true)]
    private Task SendAsync()
    {
        if (!CanSend || RoomId == Guid.Empty || RejectPlaintextSendWhenEncrypted(mlsSupported: true))
            return Task.CompletedTask;

        var text = Draft.Trim();
        var file = PendingImageFileId;
        if (text.Length == 0 && string.IsNullOrWhiteSpace(file)) return Task.CompletedTask;
        var message = CreateLocalEcho(text, file, PendingImageName, PendingAttachmentMimeType, ReplyTarget, RoomId);
        return QueueOutgoingAsync(message, clearComposer: true);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RetryMessageAsync(MessageItemViewModel? item)
    {
        if (item is not { IsPending: true, IsSendFailed: true } || !Messages.Contains(item)
            || item.Message.ChatRoomId != RoomId || RejectPlaintextSendWhenEncrypted(mlsSupported: true))
            return Task.CompletedTask;
        return QueueOutgoingAsync(item.Message, retry: item);
    }

    private async Task QueueOutgoingAsync(SnChatMessage message, bool clearComposer = false,
        MessageItemViewModel? retry = null, string? stickerFileId = null)
    {
        var room = message.ChatRoomId;
        var session = _roomSessionVersion;
        var generation = _loadGeneration;
        if (_roomAccountId is not { } account || room == Guid.Empty) return;
        var key = new RoomSendQueue.Key(account, session, room);
        var encrypted = _requiresUnavailableMlsState;
        bool Current() => _authSession.Version == session && !_authSession.IsTransitioning
            && _authService.CurrentAccount?.Id == account && _roomAccountId == account
            && _roomSessionVersion == session && RoomId == room;
        if (!Current()) return;

        // Always reserve space for incoming traffic, even during a long outage.
        if (retry is null && Messages.Count + _queuedSends >= MaxUiMessages - 1
            && _queuedSends + Messages.Count(static row => row.IsSendFailed) >= MaxUiMessages - 1)
        {
            _toast.Show("未发送的消息过多，请先重试失败的消息。");
            return;
        }

        using var stop = _authSession.LinkCancellation(session, CancellationToken.None);
        var token = stop.Token;
        var clientId = message.ClientMessageId ??= Guid.NewGuid().ToString("N");
        var nonce = message.Nonce ??= Guid.NewGuid().ToString("N")[..16];
        var attachments = message.Attachments?.Select(file => file.Id)
            .OfType<string>().Where(id => !string.IsNullOrWhiteSpace(id)).ToArray() ?? [];
        var text = message.Content;
        var reply = message.RepliedMessageId;
        var thread = message.ThreadId;
        var isThreadRoot = message.IsThreadRoot;
        var writer = _cache.CaptureWriter();
        MessageItemViewModel? FindEcho() =>
            Messages.FirstOrDefault(row => row.Message.ClientMessageId == clientId);

        async Task ShowAsync()
        {
            if (!Current()) throw new OperationCanceledException();
            if (retry is not null) return;
            var prepared = await MessagePrepPipeline.PrepareSingleAsync(message, WorkPriority.High, token);
            if (!Current()) throw new OperationCanceledException();
            await AddMessageInternalAsync(message, playSendAnimation: true, source: ChatMessageSource.LocalSend,
                expectedWriter: writer, precomputed: prepared);
            if (Current() && !string.IsNullOrWhiteSpace(stickerFileId) && text is not null)
            {
                RememberStickerFileId(text, stickerFileId);
                FindEcho()?.SeedStickerFromFileId(text, stickerFileId);
            }
        }

        void CheckRoom()
        {
            token.ThrowIfCancellationRequested();
            if (!Current()) throw new OperationCanceledException();
            // Recheck when dequeued: never downgrade a message after a room-state transition.
            if (!_roomEncryptionStateKnown || encrypted != _requiresUnavailableMlsState
                || encrypted && (!_mlsReady || _room?.Id != room))
                throw new InvalidOperationException("房间加密状态已变化，请确认后重试。");
        }

        async Task SubmitAsync()
        {
            CheckRoom();
            // A late socket acknowledgement may have resolved a retry while it was queued.
            if (retry is not null && FindEcho() is { IsPending: false }) return;
            var request = await CreateOutgoingRequestAsync(text, attachments, reply, thread, isThreadRoot,
                clientId, nonce, token);
            CheckRoom();
            await _api.SendMessageAsync(room.ToString("D"), request, token);
            if (!Current()) return;
            if (FindEcho() is { IsPending: true } pending) pending.MarkDelivered();
            if (generation == _loadGeneration) ScheduleSendReconciliation(room, clientId);
        }

        if (!Outbox.TryEnqueue(key, ShowAsync, SubmitAsync, out var completion))
        {
            _toast.Show("待发送消息较多，请稍后重试。");
            return;
        }

        _queuedSends++;
        IsSending = true;
        ErrorMessage = null;
        retry?.MarkSendRetrying();
        if (clearComposer)
        {
            Draft = string.Empty;
            ClearPendingImage();
        }
        if (retry is null) ReplyTarget = null;

        try
        {
            await completion;
        }
        catch (Exception ex)
        {
            if (!Current()) return;
            var failed = FindEcho();
            if (failed is { IsPending: false }) return;
            // A canceled preparation can fail before the optimistic row was created.
            if (failed is null)
            {
                failed = new MessageItemViewModel(message, account, _imageLoader);
                Messages.Add(failed);
                TrimUiHeadIfNeeded();
            }
            failed.MarkSendFailed();
            ErrorMessage = ex is SolarApiException api ? api.ApiMessage ?? api.Message : ex.Message;
        }
        finally
        {
            if (Current())
            {
                IsSending = --_queuedSends > 0;
                TrimUiHeadIfNeeded();
            }
        }
    }

    private readonly HashSet<string> _unconfirmedSends = new(StringComparer.Ordinal);
    private bool _sendSyncScheduled;

    private void ScheduleSendReconciliation(Guid room, string clientId)
    {
        _unconfirmedSends.Add(clientId);
        if (_sendSyncScheduled) return;
        _sendSyncScheduled = true;
        _ = ReconcileAfterSendAsync(_loadGeneration, room);
    }

    private SnChatMessage CreateLocalEcho(
        string? text,
        string? attachmentId,
        string? attachmentName,
        string? attachmentMimeType,
        MessageItemViewModel? repliedTo,
        Guid roomId)
    {
        var account = _authService.CurrentAccount;
        return new SnChatMessage
        {
            Id = Guid.Empty,
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Nonce = Guid.NewGuid().ToString("N")[..16],
            ChatRoomId = roomId,
            Type = string.IsNullOrWhiteSpace(attachmentId)
                ? "text"
                : attachmentMimeType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true
                    ? "video"
                    : "image",
            Content = text,
            CreatedAt = DateTimeOffset.Now,
            SenderId = account?.Id ?? Guid.Empty,
            Sender = account is null
                ? null
                : new SnChatMember
                {
                    AccountId = account.Id,
                    Account = account,
                    Nick = account.Nick,
                },
            Attachments = string.IsNullOrWhiteSpace(attachmentId)
                ? null
                :
                [
                    new SnCloudFile
                    {
                        Id = attachmentId,
                        Name = attachmentName,
                        MimeType = attachmentMimeType ?? "application/octet-stream",
                    },
                ],
            RepliedMessageId = repliedTo?.Message.Id is { } rid && rid != Guid.Empty ? rid : null,
            RepliedMessage = repliedTo?.Message,
        };

    }
}
