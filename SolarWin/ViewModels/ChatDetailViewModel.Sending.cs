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
    private ChatSendTracker? _outgoing;
    private ChatSendTracker Outgoing => _outgoing ??= _cache.PendingSends;
    private RoomSendQueue.Key CurrentLane => new(_roomAccountId ?? Guid.Empty, _roomSessionVersion, RoomId);

    private void AttachOutgoingState()
    {
        DetachOutgoingState();
        Outgoing.Changed += OnOutgoingStateChanged;
    }

    private void DetachOutgoingState()
    {
        if (_outgoing is not null) _outgoing.Changed -= OnOutgoingStateChanged;
    }

    private void ConfirmOutgoingMessage(SnChatMessage message)
    {
        if (message.Id != Guid.Empty && !string.IsNullOrEmpty(message.ClientMessageId)
            && (message.ChatRoomId == Guid.Empty || message.ChatRoomId == RoomId))
            Outgoing.Confirm(CurrentLane, message.ClientMessageId);
    }

    private void RestoreOutgoingMessages()
    {
        if (!CanReceiveOutgoing(CurrentLane)) return;
        // Old versions persisted local echoes without a delivery status. Never resend
        // these automatically and don't let an orphan show a permanent spinner.
        foreach (var row in Messages)
        {
            if (row.ShowPending && Outgoing.Find(CurrentLane, row.Message.ClientMessageId) is null)
                row.MarkSendUncertain();
        }
        foreach (var entry in Outgoing.Snapshot(CurrentLane)) ApplyOutgoingState(entry);
        TrimUiHeadIfNeeded();
    }

    private bool CanReceiveOutgoing(RoomSendQueue.Key key) =>
        key == CurrentLane && key.Room != Guid.Empty && key.Account != Guid.Empty
        && key.Account == _authService.CurrentAccount?.Id
        && key.Session == _authSession.Version && !_authSession.IsTransitioning;

    private void OnOutgoingStateChanged(ChatSendTracker.Entry entry)
    {
        if (!CanReceiveOutgoing(entry.Key)) return;
        ApplyOutgoingState(entry);
        TrimUiHeadIfNeeded();
        if (entry.State == ChatSendTracker.Status.Accepted && entry.Message.ClientMessageId is { } id)
            ScheduleSendReconciliation(entry.Key.Room, id);
    }

    private void ApplyOutgoingState(ChatSendTracker.Entry entry)
    {
        var message = entry.Message;
        var row = Messages.FirstOrDefault(item => item.Message.ClientMessageId == message.ClientMessageId);
        if (row is null)
        {
            row = new MessageItemViewModel(message, entry.Key.Account, _imageLoader,
                entry.Prepared ?? MessagePrepPipeline.PrepareSingle(message));
            Messages.Add(row);
        }
        if (!row.IsPending) return;
        if (!string.IsNullOrWhiteSpace(entry.StickerFileId) && message.Content is { } text)
            row.SeedStickerFromFileId(text, entry.StickerFileId);
        switch (entry.State)
        {
            case ChatSendTracker.Status.Failed: row.MarkSendFailed(); break;
            case ChatSendTracker.Status.Accepted: row.MarkSubmitted(); break;
            case ChatSendTracker.Status.Sending when row.IsSendFailed: row.MarkSendRetrying(); break;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSend), AllowConcurrentExecutions = true, FlowExceptionsToTaskScheduler = true)]
    private Task SendAsync()
    {
        if (!CanSend || RoomId == Guid.Empty)
            return Task.CompletedTask;

        var hasEmbeds = PendingEmbeds.Count > 0;
        if (RejectPlaintextSendWhenEncrypted(mlsSupported: !hasEmbeds))
            return Task.CompletedTask;

        var text = Draft.Trim();
        var attachmentsSnapshot = PendingAttachments.ToList();
        if (attachmentsSnapshot.Count == 0 && !string.IsNullOrWhiteSpace(PendingImageFileId))
        {
            attachmentsSnapshot.Add(new ChatPendingAttachmentItem
            {
                FileId = PendingImageFileId!,
                Name = PendingImageName ?? PendingImageFileId!,
                MimeType = PendingAttachmentMimeType ?? "application/octet-stream",
            });
        }

        var embedsSnapshot = PendingEmbeds.ToList();
        if (text.Length == 0 && attachmentsSnapshot.Count == 0 && embedsSnapshot.Count == 0)
            return Task.CompletedTask;

        var message = CreateLocalEcho(text, attachmentsSnapshot, embedsSnapshot, ReplyTarget, RoomId);
        return QueueOutgoingAsync(message, clearComposer: true);
    }

    [RelayCommand(AllowConcurrentExecutions = true, FlowExceptionsToTaskScheduler = true)]
    private Task RetryMessageAsync(MessageItemViewModel? item)
    {
        if (item is not { IsPending: true, IsSendFailed: true } || !Messages.Contains(item)
            || item.Message.ChatRoomId != RoomId
            || RejectPlaintextSendWhenEncrypted(mlsSupported: !item.HasEmbeds))
            return Task.CompletedTask;
        return QueueOutgoingAsync(item.Message, retry: item);
    }

    private async Task QueueOutgoingAsync(SnChatMessage message, bool clearComposer = false,
        MessageItemViewModel? retry = null, string? stickerFileId = null)
    {
        var room = message.ChatRoomId;
        var session = _roomSessionVersion;
        if (_roomAccountId is not { } account || room == Guid.Empty) return;
        var key = new RoomSendQueue.Key(account, session, room);
        var encrypted = _requiresUnavailableMlsState;
        bool Current() => _authSession.Version == session && !_authSession.IsTransitioning
            && _authService.CurrentAccount?.Id == account && _roomAccountId == account
            && _roomSessionVersion == session && RoomId == room;
        if (!Current()) return;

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
        var tracker = Outgoing;
        var previous = tracker.Find(key, clientId);
        if (previous is { Encrypted: true } && !encrypted)
        {
            _toast.Show("房间加密状态已变化，已阻止明文重试。");
            return;
        }
        var entry = new ChatSendTracker.Entry(key, message, stickerFileId ?? previous?.StickerFileId, encrypted);
        if (!tracker.TryReserve(entry, out var reserved))
        {
            _toast.Show("待发送或失败的消息较多，请先处理未完成的发送。");
            return;
        }

        async Task ShowAsync()
        {
            if (!Current()) throw new OperationCanceledException();
            entry.Prepared = reserved?.Prepared
                ?? await MessagePrepPipeline.PrepareSingleAsync(message, WorkPriority.High, token);
            if (!Current()) throw new OperationCanceledException();
            if (!ReferenceEquals(tracker.Find(key, clientId), entry)) return;
            if (retry is null)
            {
                if (!string.IsNullOrWhiteSpace(stickerFileId) && text is not null)
                    RememberStickerFileId(text, stickerFileId);
                await AddMessageInternalAsync(message, playSendAnimation: true, persist: false,
                    source: ChatMessageSource.LocalSend, precomputed: entry.Prepared);
            }
            tracker.Publish(entry, ChatSendTracker.Status.Sending);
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
            if (!ReferenceEquals(tracker.Find(key, clientId), entry)) return;
            var request = await CreateOutgoingRequestAsync(text, attachments, reply, thread, isThreadRoot,
                clientId, nonce, message, token);
            CheckRoom();
            await _api.SendMessageAsync(room.ToString("D"), request, token);
            if (!Current()) return;
            tracker.Publish(entry, ChatSendTracker.Status.Accepted);
        }

        if (!Outbox.TryEnqueue(key, ShowAsync, SubmitAsync, out var completion))
        {
            tracker.UndoReserve(entry, reserved);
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
            if (PendingEmbeds.Count > 0)
            {
                PendingEmbeds.Clear();
                NotifyPendingEmbedsChanged();
            }
        }
        if (retry is null) ReplyTarget = null;

        try
        {
            await completion;
        }
        catch (OperationCanceledException)
        {
            if (!Current()) return;
            tracker.Publish(entry, ChatSendTracker.Status.Failed);
        }
        catch (Exception ex)
        {
            if (!Current()) return;
            if (!tracker.Publish(entry, ChatSendTracker.Status.Failed)) return;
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
        List<ChatPendingAttachmentItem> list = string.IsNullOrWhiteSpace(attachmentId)
            ? []
            :
            [
                new ChatPendingAttachmentItem
                {
                    FileId = attachmentId,
                    Name = attachmentName ?? attachmentId,
                    MimeType = attachmentMimeType ?? "application/octet-stream",
                },
            ];
        return CreateLocalEcho(text, list, [], repliedTo, roomId);
    }

    private SnChatMessage CreateLocalEcho(
        string? text,
        IReadOnlyList<ChatPendingAttachmentItem> attachments,
        IReadOnlyList<ChatComposeEmbed> embeds,
        MessageItemViewModel? repliedTo,
        Guid roomId)
    {
        var account = _authService.CurrentAccount;
        var primaryAttachment = attachments.Count > 0 ? attachments[0] : null;
        var messageType = primaryAttachment is null
            ? "text"
            : primaryAttachment.MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                ? "video"
                : primaryAttachment.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                    ? "image"
                    : "text";

        return new SnChatMessage
        {
            Id = Guid.Empty,
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Nonce = Guid.NewGuid().ToString("N")[..16],
            ChatRoomId = roomId,
            Type = messageType,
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
            Attachments = attachments.Count == 0
                ? null
                : attachments.Select(static a => new SnCloudFile
                {
                    Id = a.FileId,
                    Name = a.Name,
                    MimeType = a.MimeType,
                    Size = a.Size,
                }).ToList(),
            Meta = SerializePendingEmbedsToMeta(embeds),
            RepliedMessageId = repliedTo?.Message.Id is { } rid && rid != Guid.Empty ? rid : null,
            RepliedMessage = repliedTo?.Message,
        };
    }
}
