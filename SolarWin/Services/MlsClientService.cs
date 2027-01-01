using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Services;

/// <summary>
/// SolarWin's RFC 9420 client orchestration. Cryptographic state and MLS operations live in
/// the official-client-compatible Rust engine; this class only coordinates Dyson contracts.
/// </summary>
public sealed class MlsClientService : IMlsClientService, IAsyncDisposable
{
    private const string Ciphersuite = "MLS_128_DHKEMX25519_AES128GCM_SHA256_Ed25519";
    private const string Scheme = "chat.mls.v2";
    private const int MinimumKeyPackages = 3;
    private const int PendingPageSize = 100;
    private const int MaxPendingPageSize = 500;
    private static readonly TimeSpan PendingRequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SuccessfulRefillInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FailedRefillInterval = TimeSpan.FromMinutes(1);
    private readonly ISolarApiClient _api;
    private readonly IAccountSessionService _accounts;
    private readonly AuthSessionGate _authSession;
    private readonly IMlsDeviceIdProvider _deviceIds;
    private readonly IMlsSecureStore _secureStore;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _pendingPull = new(1, 1);
    private readonly SemaphoreSlim _pendingDrainer = new(1, 1);
    private readonly object _pendingDrainLock = new();
    private long? _activePendingDrain;
    private readonly CancellationTokenSource _shutdown = new();
    private Context? _context;

    public MlsClientService(
        ISolarApiClient api,
        IAccountSessionService accounts,
        AuthSessionGate authSession,
        IMlsDeviceIdProvider deviceIds,
        IMlsSecureStore secureStore)
    {
        _api = api;
        _accounts = accounts;
        _authSession = authSession;
        _deviceIds = deviceIds;
        _secureStore = secureStore;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var version = _authSession.Version;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        using var session = _authSession.LinkCancellation(version, lifetime.Token);
        var token = session.Token;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var context = await EnsureContextLockedAsync(version, token).ConfigureAwait(false);
            await RefillKeyPackagesBestEffortLockedAsync(context, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }

        await RecoverFanoutAsync(version, token).ConfigureAwait(false);
        await DrainPendingAsync(version, token).ConfigureAwait(false);
    }

    private async Task RecoverFanoutAsync(long version, CancellationToken cancellationToken)
    {
        string[] groups;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = await EnsureContextLockedAsync(version, cancellationToken).ConfigureAwait(false);
            var native = await context.Engine.GetMemberAddOutboxAsync(null, cancellationToken).ConfigureAwait(false);
            context.PendingNativeOutboxGroups = native
                .Select(item => item.GroupId)
                .Where(id => !string.IsNullOrEmpty(id))
                .ToHashSet(StringComparer.Ordinal);
            groups = context.PendingLegacyOutboxGroups
                .Concat(context.PendingNativeOutboxGroups)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
        finally { _gate.Release(); }

        foreach (var group in groups)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var context = await EnsureContextLockedAsync(version, cancellationToken).ConfigureAwait(false);
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                operation.CancelAfter(PendingRequestTimeout);
                await ResumeFanoutLockedAsync(context, group, operation.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && version == _authSession.Version
                && (ex is MlsClientException or MlsNativeException or SolarApiException or HttpRequestException or IOException or OperationCanceledException))
            {
                System.Diagnostics.Debug.WriteLine($"[MLS] Pending member-add will retry: {ex.GetType().Name}");
            }
            finally { _gate.Release(); }
        }
    }

    public async Task<SnChatRoom> EnableRoomAsync(Guid roomId, CancellationToken cancellationToken = default)
    {
        using var session = _authSession.LinkCancellation(_authSession.Version, cancellationToken);
        cancellationToken = session.Token;
        var existing = await _api.GetChatRoomAsync(roomId, cancellationToken).ConfigureAwait(false);
        if (existing.EncryptionMode != ChatRoomEncryptionMode.Mls)
        {
            if (existing.Type == ChatRoomType.Direct)
            {
                await EnsureDirectPeerReadyAsync(existing, cancellationToken).ConfigureAwait(false);
            }
            try
            {
                await _api.EnableRoomMlsAsync(roomId, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (SolarApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                // CHAT_E2EE_ALREADY_ENABLED: already at the desired end state, continue with local bootstrap.
            }
        }
        var room = await _api.GetChatRoomAsync(roomId, cancellationToken).ConfigureAwait(false);
        await EnsureRoomAsync(room, addMissingMembers: true, cancellationToken).ConfigureAwait(false);
        return room;
    }

    private async Task EnsureDirectPeerReadyAsync(SnChatRoom room, CancellationToken cancellationToken)
    {
        var self = _accounts.ActiveAccountId;
        var members = await _api.GetChatMembersAsync(room.Id, cancellationToken).ConfigureAwait(false);
        var peers = members.Select(x => x.AccountId).Where(x => x != Guid.Empty && x != self).Distinct().ToList();
        if (peers.Count == 0) return;
        var readiness = await _api.CheckMlsUsersReadyAsync(new BatchCheckMlsReadyRequest { AccountIds = peers }, cancellationToken).ConfigureAwait(false);
        var notReady = peers.Where(id => readiness.Users?.FirstOrDefault(u => u.AccountId == id)?.IsReady != true).ToList();
        if (notReady.Count > 0)
        {
            throw new MlsClientException("对方还没有发布 MLS 密钥包的设备，暂不能为此私聊启用端到端加密；请让对方先用支持加密的客户端登录。", recoverable: true);
        }
    }

    public bool IsRoomReadyLocally(SnChatRoom? room)
    {
        if (room is null || !MlsRoomSendPolicy.RequiresLocalMlsState(room))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(room.MlsGroupId))
        {
            return false;
        }

        var context = _context;
        return context is not null
               && context.SessionVersion == _authSession.Version
               && context.AccountId == _accounts.ActiveAccountId
               && context.VerifiedActiveGroups.ContainsKey(room.MlsGroupId)
               && !context.Inbox.BlockedGroups.Contains(room.MlsGroupId);
    }

    public async Task EnsureRoomAsync(SnChatRoom room, bool addMissingMembers = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(room);
        var groupId = RequireMlsGroup(room);
        var version = _authSession.Version;
        using var session = _authSession.LinkCancellation(version, cancellationToken);
        cancellationToken = session.Token;
        await RefreshPendingPageAsync(version, force: false, cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = await EnsureContextLockedAsync(version, cancellationToken).ConfigureAwait(false);
            await ResumeFanoutLockedAsync(context, groupId, cancellationToken).ConfigureAwait(false);
            if (addMissingMembers)
                await RefillKeyPackagesLockedAsync(context, force: context.IsNewIdentity, cancellationToken).ConfigureAwait(false);
            else
                QueueRefillIfDueLocked(context);
            await PreparePendingGroupLockedAsync(context, groupId, cancellationToken).ConfigureAwait(false);
            var groupBytes = Encoding.UTF8.GetBytes(groupId);
            if (!await IsActiveAsync(context.Engine, groupBytes, cancellationToken).ConfigureAwait(false))
            {
                await BootstrapOrRecoverLockedAsync(context, room, cancellationToken).ConfigureAwait(false);
            }
            if (addMissingMembers)
            {
                await AddRoomMembersLockedAsync(context, room, cancellationToken).ConfigureAwait(false);
            }
            await PublishGroupInfoLockedAsync(context, groupId, cancellationToken).ConfigureAwait(false);
            context.VerifiedActiveGroups[groupId] = 1;
        }
        finally { _gate.Release(); }
    }

    public async Task<MlsOutgoingMessage> EncryptMessageAsync(
        SnChatRoom room,
        string? content,
        IReadOnlyList<string> attachmentIds,
        Guid? repliedMessageId,
        Guid? forwardedMessageId = null,
        CancellationToken cancellationToken = default,
        string? clientMessageId = null)
    {
        var groupId = RequireMlsGroup(room);
        var version = _authSession.Version;
        using var session = _authSession.LinkCancellation(version, cancellationToken);
        cancellationToken = session.Token;
        // Keep the send-time epoch check. A pending GET already in flight can satisfy
        // several sends, but a snapshot that predates this send cannot.
        await RefreshPendingPageAsync(version, force: true, cancellationToken,
            completedAfter: Stopwatch.GetTimestamp()).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = await EnsureContextLockedAsync(version, cancellationToken).ConfigureAwait(false);
            await ResumeFanoutLockedAsync(context, groupId, cancellationToken).ConfigureAwait(false);
            await PreparePendingGroupLockedAsync(context, groupId, cancellationToken).ConfigureAwait(false);
            var groupBytes = Encoding.UTF8.GetBytes(groupId);

            clientMessageId = string.IsNullOrWhiteSpace(clientMessageId) ? Guid.NewGuid().ToString("N") : clientMessageId;
            var plaintextEnvelope = new Dictionary<string, object?>
            {
                ["content"] = string.IsNullOrWhiteSpace(content) ? null : content,
                ["attachments_id"] = attachmentIds,
                ["client_message_id"] = clientMessageId,
                ["replied_message_id"] = repliedMessageId,
                ["forwarded_message_id"] = forwardedMessageId,
            };
            var plaintext = JsonSerializer.SerializeToUtf8Bytes(plaintextEnvelope, JsonDefaults.Options);
            try
            {
                MlsNativeEncryptResult encrypted;
                try
                {
                    encrypted = await context.Engine.EncryptWithEpochAsync(groupBytes, context.Identity.Signer, plaintext, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (MlsNativeException)
                {
                    if (!await IsActiveAsync(context.Engine, groupBytes, cancellationToken).ConfigureAwait(false))
                    {
                        await BootstrapOrRecoverLockedAsync(context, room, cancellationToken).ConfigureAwait(false);
                        encrypted = await context.Engine.EncryptWithEpochAsync(groupBytes, context.Identity.Signer, plaintext, cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        throw;
                    }
                }

                var ciphertext = encrypted.Ciphertext;
                var epoch = encrypted.Epoch;
                context.VerifiedActiveGroups[groupId] = 1;
                var deviceId = await _deviceIds.GetDeviceIdAsync(cancellationToken).ConfigureAwait(false);
                _authSession.ThrowIfChanged(version);
                var header = JsonSerializer.SerializeToUtf8Bytes(new { v = 1, scheme = "mls", device_id = deviceId, epoch }, JsonDefaults.Options);
                var attachments = attachmentIds.Count == 0 ? null : attachmentIds.ToList();
                return new MlsOutgoingMessage(new SendMessageRequest
                {
                    Content = null,
                    Nonce = null,
                    ClientMessageId = clientMessageId,
                    RepliedMessageId = repliedMessageId,
                    ForwardedMessageId = forwardedMessageId,
                    AttachmentsId = attachments,
                    Meta = new Dictionary<string, object?>
                    {
                        ["attachments_id"] = attachments,
                        ["replied_message_id"] = repliedMessageId,
                        ["forwarded_message_id"] = forwardedMessageId,
                    },
                    EncryptionMeta = new SnChatEncryptionMeta
                    {
                        Ciphertext = ciphertext,
                        Header = header,
                        Signature = null,
                        Scheme = Scheme,
                        Epoch = epoch,
                    },
                }, clientMessageId, epoch);
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> TryDecryptMessageAsync(SnChatRoom room, SnChatMessage message, CancellationToken cancellationToken = default, Guid? expectedAccountId = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        var meta = message.GetEncryptionMeta();
        if (!message.IsEncrypted && meta is null) return true;
        if (meta is null || !string.Equals(meta.Scheme, Scheme, StringComparison.Ordinal)) return false;

        var groupId = RequireMlsGroup(room);
        var accountId = expectedAccountId ?? _accounts.ActiveAccountId;
        if (accountId is null || accountId != _accounts.ActiveAccountId) return false;
        var version = _authSession.Version;
        using var session = _authSession.LinkCancellation(version, cancellationToken);
        cancellationToken = session.Token;
        var key = message.Id == Guid.Empty ? null : Convert.ToHexString(SHA256.HashData(meta.Ciphertext));
        if (key is not null)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _authSession.ThrowIfChanged(version);
                if (_context is { } active && active.AccountId == accountId && active.SessionVersion == version
                    && active.ProcessedMessages.Contains((groupId, message.Id, key)))
                {
                    return !string.IsNullOrEmpty(message.Content);
                }
            }
            finally { _gate.Release(); }
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await RefreshPendingPageAsync(version, force: attempt != 0, cancellationToken,
                allowDecryptionDuringBackoff: attempt == 0).ConfigureAwait(false);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var context = await EnsureContextLockedAsync(version, cancellationToken).ConfigureAwait(false);
                if (accountId != context.AccountId) return false;
                if (key is not null && context.ProcessedMessages.Contains((groupId, message.Id, key)))
                    return !string.IsNullOrEmpty(message.Content);

                await PreparePendingGroupLockedAsync(context, groupId, cancellationToken).ConfigureAwait(false);
                var groupBytes = Encoding.UTF8.GetBytes(groupId);

                try
                {
                    var result = await context.Engine.ProcessAsync(groupBytes, meta.Ciphertext, cancellationToken).ConfigureAwait(false);
                    if (result.ApplicationMessage is not { } plaintext) return false;
                    if (!string.Equals(result.MessageType, "application", StringComparison.Ordinal)
                        || version != _authSession.Version || _authSession.IsTransitioning)
                    {
                        CryptographicOperations.ZeroMemory(plaintext);
                        _authSession.ThrowIfChanged(version);
                        return false;
                    }
                    ApplyPlaintextEnvelope(message, plaintext);
                    if (key is not null) context.ProcessedMessages.Add((groupId, message.Id, key));
                    return true;
                }
                catch (MlsNativeException) when (meta.Epoch is { } remoteEpoch)
                {
                    if (attempt != 0) return false;
                    long localEpoch;
                    try
                    {
                        localEpoch = await context.Engine.GetEpochAsync(groupBytes, cancellationToken).ConfigureAwait(false);
                    }
                    catch (MlsNativeException)
                    {
                        return false;
                    }

                    if (remoteEpoch <= localEpoch) return false;
                }
                catch (MlsNativeException)
                {
                    return false;
                }
            }
            finally { _gate.Release(); }
        }

        return false;
    }

    public async Task<int> TryDecryptMessagesBatchAsync(
        SnChatRoom room,
        IReadOnlyList<SnChatMessage> messages,
        CancellationToken cancellationToken = default,
        Guid? expectedAccountId = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0) return 0;
        if (messages.Count == 1)
        {
            return await TryDecryptMessageAsync(room, messages[0], cancellationToken, expectedAccountId).ConfigureAwait(false) ? 1 : 0;
        }

        var groupId = RequireMlsGroup(room);
        var accountId = expectedAccountId ?? _accounts.ActiveAccountId;
        if (accountId is null || accountId != _accounts.ActiveAccountId) return 0;

        var version = _authSession.Version;
        using var session = _authSession.LinkCancellation(version, cancellationToken);
        cancellationToken = session.Token;

        var pending = new List<(SnChatMessage Message, SnChatEncryptionMeta Meta, string? DedupKey)>(messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            var meta = msg.GetEncryptionMeta();
            if (meta is null || !string.Equals(meta.Scheme, Scheme, StringComparison.Ordinal)) continue;
            var key = msg.Id == Guid.Empty ? null : Convert.ToHexString(SHA256.HashData(meta.Ciphertext));
            pending.Add((msg, meta, key));
        }

        if (pending.Count == 0) return 0;
        if (pending.Count == 1)
        {
            return await TryDecryptMessageAsync(room, pending[0].Message, cancellationToken, expectedAccountId).ConfigureAwait(false) ? 1 : 0;
        }

        var decryptedCount = 0;
        var groupBytes = Encoding.UTF8.GetBytes(groupId);

        for (var attempt = 0; attempt < 2 && pending.Count > 0; attempt++)
        {
            await RefreshPendingPageAsync(version, force: attempt != 0, cancellationToken,
                allowDecryptionDuringBackoff: attempt == 0).ConfigureAwait(false);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var context = await EnsureContextLockedAsync(version, cancellationToken).ConfigureAwait(false);
                if (accountId != context.AccountId) return decryptedCount;

                // Filter out messages already processed in this session before touching SQLCipher.
                var batchEntries = new List<(SnChatMessage Message, SnChatEncryptionMeta Meta, string? DedupKey)>(pending.Count);
                for (var i = 0; i < pending.Count; i++)
                {
                    var entry = pending[i];
                    if (entry.DedupKey is not null && context.ProcessedMessages.Contains((groupId, entry.Message.Id, entry.DedupKey)))
                    {
                        if (!string.IsNullOrEmpty(entry.Message.Content)) decryptedCount++;
                        continue;
                    }

                    batchEntries.Add(entry);
                }

                if (batchEntries.Count == 0) return decryptedCount;

                await PreparePendingGroupLockedAsync(context, groupId, cancellationToken).ConfigureAwait(false);

                var ciphertexts = new byte[batchEntries.Count][];
                for (var i = 0; i < batchEntries.Count; i++)
                {
                    ciphertexts[i] = batchEntries[i].Meta.Ciphertext;
                }

                var batchResult = await context.Engine.ProcessBatchAsync(groupBytes, ciphertexts, cancellationToken).ConfigureAwait(false);
                if (!batchResult.Active) return decryptedCount;

                var retryable = new List<(SnChatMessage Message, SnChatEncryptionMeta Meta, string? DedupKey)>();
                var itemCount = Math.Min(batchEntries.Count, batchResult.Items.Length);
                for (var i = 0; i < itemCount; i++)
                {
                    var entry = batchEntries[i];
                    var item = batchResult.Items[i];
                    if (item.Ok && item.ApplicationMessage is { } plaintext)
                    {
                        if (!string.Equals(item.MessageType, "application", StringComparison.Ordinal)
                            || version != _authSession.Version || _authSession.IsTransitioning)
                        {
                            CryptographicOperations.ZeroMemory(plaintext);
                            // Zero any remaining plaintexts before aborting on session change.
                            for (var j = i + 1; j < itemCount; j++)
                            {
                                if (batchResult.Items[j].ApplicationMessage is { } rem) CryptographicOperations.ZeroMemory(rem);
                            }

                            _authSession.ThrowIfChanged(version);
                            continue;
                        }

                        ApplyPlaintextEnvelope(entry.Message, plaintext);
                        if (entry.DedupKey is not null) context.ProcessedMessages.Add((groupId, entry.Message.Id, entry.DedupKey));
                        decryptedCount++;
                    }
                    else if (!item.Ok && attempt == 0 && entry.Meta.Epoch is { } remoteEpoch && remoteEpoch > batchResult.LocalEpoch)
                    {
                        retryable.Add(entry);
                    }
                }

                pending = retryable;
            }
            finally { _gate.Release(); }
        }

        return decryptedCount;
    }

    public async Task<int> ProcessPendingEnvelopesAsync(CancellationToken cancellationToken = default)
    {
        var version = _authSession.Version;
        using var session = _authSession.LinkCancellation(version, cancellationToken);
        return await DrainPendingAsync(version, session.Token).ConfigureAwait(false);
    }

    public async Task ResetAndRebootstrapAsync(SnChatRoom room, CancellationToken cancellationToken = default)
    {
        var groupId = RequireMlsGroup(room);
        var version = _authSession.Version;
        using var session = _authSession.LinkCancellation(version, cancellationToken);
        cancellationToken = session.Token;
        await _pendingPull.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ResetGroupLockedAsync().ConfigureAwait(false);
        }
        finally { _pendingPull.Release(); }

        async Task ResetGroupLockedAsync()
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var context = await EnsureContextLockedAsync(version, cancellationToken).ConfigureAwait(false);
                var groupBytes = Encoding.UTF8.GetBytes(groupId);
                long epoch = 0;
                try { epoch = await context.Engine.GetEpochAsync(groupBytes, cancellationToken).ConfigureAwait(false); } catch (MlsNativeException) { }
                await _api.ResetMlsGroupAsync(groupId, new ResetMlsGroupBody
                {
                    NewEpoch = 0,
                    StateVersion = epoch + 1,
                    Reason = "solarwin_manual_recovery",
                }, cancellationToken).ConfigureAwait(false);
                try { await context.Engine.DeleteGroupAsync(groupBytes, cancellationToken).ConfigureAwait(false); }
                catch (MlsNativeException ex) when (ex.Message == "No group found in storage") { }
                try
                {
                    var nativeOutbox = await context.Engine.GetMemberAddOutboxAsync(groupBytes, cancellationToken).ConfigureAwait(false);
                    foreach (var item in nativeOutbox)
                    {
                        await context.Engine.ClearMemberAddOutboxAsync(groupBytes, item.OperationId, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (MlsNativeException)
                {
                }

                context.PendingNativeOutboxGroups?.Remove(groupId);
                foreach (var pending in context.Outbox.Snapshot().Where(item => item.GroupId == groupId))
                {
                    context.Outbox.Remove(pending.OperationId);
                }
                context.PendingLegacyOutboxGroups.Remove(groupId);
                context.Journal.ClearGroup(groupId);
                context.VerifiedActiveGroups.TryRemove(groupId, out _);
                context.Inbox.ForgetGroup(groupId);
                context.ProcessedMessages.Clear();
                await BootstrapOrRecoverLockedAsync(context, room, cancellationToken).ConfigureAwait(false);
                await AddRoomMembersLockedAsync(context, room, cancellationToken).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
    }

    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await ClearContextLockedAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task<Context> EnsureContextLockedAsync(long version, CancellationToken cancellationToken)
    {
        _authSession.ThrowIfChanged(version);
        var accountId = _accounts.ActiveAccountId ?? throw new MlsClientException("尚未登录，无法初始化 MLS。", recoverable: true);
        if (_context is { } current && current.AccountId == accountId && current.SessionVersion == version) return current;
        await ClearContextLockedAsync().ConfigureAwait(false);

        var stored = await _secureStore.LoadAsync(accountId, cancellationToken).ConfigureAwait(false);
        var isNew = stored is null;
        var databaseKey = stored?.DatabaseKey
            ?? await _secureStore.GetOrCreateDatabaseKeyAsync(accountId, cancellationToken).ConfigureAwait(false);
        IMlsNativeEngine? engine = null;
        try
        {
            var directory = Path.GetDirectoryName(_secureStore.GetDatabasePath(accountId))!;
            var journal = new MlsEnvelopeJournal(Path.Combine(directory, "envelope-receipts.json"));
            var fanout = new MlsFanoutOutbox(Path.Combine(directory, "member-add-outbox.json"));
            engine = await MlsNativeEngine.OpenAsync(_secureStore.GetDatabasePath(accountId), databaseKey, cancellationToken).ConfigureAwait(false);
            if (stored is null)
            {
                var identity = await engine.GenerateIdentityAsync(cancellationToken).ConfigureAwait(false);
                stored = new MlsSecureIdentity(databaseKey, identity.Signer, identity.PublicKey);
                await _secureStore.SaveAsync(accountId, stored, cancellationToken).ConfigureAwait(false);
            }
            _authSession.ThrowIfChanged(version);
            _context = new Context(accountId, version, stored, engine, isNew, journal, fanout);
            return _context;
        }
        catch
        {
            if (engine is not null) await engine.DisposeAsync().ConfigureAwait(false);
            if (stored is not null) ZeroIdentity(stored);
            else CryptographicOperations.ZeroMemory(databaseKey);
            throw;
        }
    }

    private void QueueRefillIfDueLocked(Context context)
    {
        var now = Stopwatch.GetTimestamp();
        if (context.RefillInProgress || (context.NextRefillAt is { } due && now < due)) return;
        context.RefillInProgress = true;
        _ = Task.Run(async () =>
        {
            try
            {
                using var session = _authSession.LinkCancellation(context.SessionVersion, _shutdown.Token);
                await _gate.WaitAsync(session.Token).ConfigureAwait(false);
                try
                {
                    if (ReferenceEquals(context, _context)
                        && (context.NextRefillAt is not { } queuedDue || Stopwatch.GetTimestamp() >= queuedDue))
                    {
                        await RefillKeyPackagesBestEffortLockedAsync(context, session.Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    context.RefillInProgress = false;
                    _gate.Release();
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                System.Diagnostics.Debug.WriteLine($"[MLS] key package refill stopped: {ex.GetType().Name}");
            }
        });
    }

    private async Task RefillKeyPackagesBestEffortLockedAsync(Context context, CancellationToken cancellationToken)
    {
        using var refill = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        refill.CancelAfter(PendingRequestTimeout);
        // Reserve the retry interval first so repeated room opens cannot queue duplicate requests.
        context.NextRefillAt = Stopwatch.GetTimestamp() + (long)(FailedRefillInterval.TotalSeconds * Stopwatch.Frequency);
        try
        {
            await RefillKeyPackagesLockedAsync(context, context.IsNewIdentity, refill.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && context.SessionVersion == _authSession.Version
            && (ex is MlsClientException or SolarApiException or MlsNativeException or HttpRequestException or IOException or OperationCanceledException))
        {
            System.Diagnostics.Debug.WriteLine($"[MLS] Key package refill will retry: {ex.GetType().Name}");
        }
    }

    private async Task RefillKeyPackagesLockedAsync(Context context, bool force, CancellationToken cancellationToken)
    {
        var deviceId = await _deviceIds.GetDeviceIdAsync(cancellationToken).ConfigureAwait(false);
        _authSession.ThrowIfChanged(context.SessionVersion);
        var needed = force ? MinimumKeyPackages : 0;
        if (!force)
        {
            var status = await _api.GetMlsKeyPackageStatusAsync(cancellationToken).ConfigureAwait(false);
            var own = status.DevicesNeedingKeyPackages?.FirstOrDefault(x => string.Equals(x.DeviceId, deviceId, StringComparison.Ordinal));
            if (own is not null)
            {
                needed = Math.Max(0, MinimumKeyPackages - own.AvailableCount);
            }
            else
            {
                var available = await _api.GetMlsDeviceKeyPackagesAsync(context.AccountId, consume: false, cancellationToken).ConfigureAwait(false);
                var ownCount = available.Count(x => string.Equals(x.DeviceId, deviceId, StringComparison.Ordinal));
                needed = Math.Max(0, MinimumKeyPackages - ownCount);
            }
        }
        for (var i = 0; i < needed; i++)
        {
            var keyPackage = await context.Engine.CreateKeyPackageAsync(context.Identity.Signer, context.Identity.PublicKey, Encoding.UTF8.GetBytes(deviceId), cancellationToken).ConfigureAwait(false);
            _authSession.ThrowIfChanged(context.SessionVersion);
            await _api.PublishMlsKeyPackageAsync(new PublishMlsKeyPackageBody
            {
                KeyPackage = keyPackage,
                DeviceId = deviceId,
                DeviceLabel = Environment.MachineName,
                Ciphersuite = Ciphersuite,
                Meta = new() { ["client"] = JsonSerializer.SerializeToElement("SolarWin") },
            }, cancellationToken).ConfigureAwait(false);
        }
        context.IsNewIdentity = false;
        context.NextRefillAt = Stopwatch.GetTimestamp() + (long)(SuccessfulRefillInterval.TotalSeconds * Stopwatch.Frequency);
    }

    private async Task BootstrapOrRecoverLockedAsync(Context context, SnChatRoom room, CancellationToken cancellationToken)
    {
        var groupId = RequireMlsGroup(room);
        var groupBytes = Encoding.UTF8.GetBytes(groupId);
        var deviceId = await _deviceIds.GetDeviceIdAsync(cancellationToken).ConfigureAwait(false);
        var server = await _api.BootstrapMlsGroupAsync(groupId, new BootstrapMlsGroupBody
        {
            Epoch = 0,
            StateVersion = 1,
            Meta = new() { ["bootstrap_device_id"] = JsonSerializer.SerializeToElement(deviceId) },
        }, cancellationToken).ConfigureAwait(false);

        var owner = ReadString(server.Meta, "bootstrap_device_id");
        if (!string.IsNullOrWhiteSpace(owner) && !string.Equals(owner, deviceId, StringComparison.Ordinal))
        {
            if (await IsActiveAsync(context.Engine, groupBytes, cancellationToken).ConfigureAwait(false)) return;
            throw new MlsClientException("此 MLS 群组已由另一台设备创建，当前设备尚未收到 Welcome。", recoverable: true);
        }

        await context.Engine.CreateGroupAsync(context.Identity.Signer, context.Identity.PublicKey, Encoding.UTF8.GetBytes(deviceId), groupBytes, cancellationToken).ConfigureAwait(false);
        var epoch = await context.Engine.GetEpochAsync(groupBytes, cancellationToken).ConfigureAwait(false);
        await _api.AddMlsDeviceMembershipAsync(deviceId, new AddMlsDeviceMembershipBody { GroupId = groupId, Epoch = epoch }, cancellationToken).ConfigureAwait(false);
        await PublishGroupInfoLockedAsync(context, groupId, cancellationToken).ConfigureAwait(false);
    }

    private async Task AddRoomMembersLockedAsync(Context context, SnChatRoom room, CancellationToken cancellationToken)
    {
        var groupId = RequireMlsGroup(room);
        var deviceId = await _deviceIds.GetDeviceIdAsync(cancellationToken).ConfigureAwait(false);
        var members = await _api.GetChatMembersAsync(room.Id, cancellationToken).ConfigureAwait(false);
        var distinctAccountIds = members.Select(x => x.AccountId).Where(x => x != Guid.Empty).Distinct().ToList();
        var packages = new List<byte[]>();
        var targets = new Dictionary<Guid, List<string>>();
        if (distinctAccountIds.Count > 0)
        {
            var results = new List<MlsDeviceKeyPackageResponse>[distinctAccountIds.Count];
            using var concurrency = new SemaphoreSlim(4, 4);
            var fetchTasks = new Task[distinctAccountIds.Count];
            for (var i = 0; i < distinctAccountIds.Count; i++)
            {
                var idx = i;
                var accountId = distinctAccountIds[idx];
                fetchTasks[idx] = Task.Run(async () =>
                {
                    await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        results[idx] = await _api.GetMlsDeviceKeyPackagesAsync(accountId, consume: true, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        concurrency.Release();
                    }
                }, cancellationToken);
            }

            await Task.WhenAll(fetchTasks).ConfigureAwait(false);

            for (var i = 0; i < distinctAccountIds.Count; i++)
            {
                var accountId = distinctAccountIds[i];
                var devices = results[i];
                if (devices is null) continue;
                foreach (var device in devices)
                {
                    if (device.KeyPackage is { Length: > 0 } && !string.Equals(device.DeviceId, deviceId, StringComparison.Ordinal))
                    {
                        packages.Add(device.KeyPackage);
                        targets.GetOrAdd(accountId).Add(device.DeviceId!);
                    }
                }
            }
        }
        if (packages.Count == 0) return;

        var groupBytes = Encoding.UTF8.GetBytes(groupId);
        var operationId = Guid.NewGuid().ToString("N");
        var recipients = targets.ToDictionary(
            pair => pair.Key.ToString("D"),
            pair => pair.Value,
            StringComparer.OrdinalIgnoreCase);
        context.PendingNativeOutboxGroups?.Add(groupId);
        await context.Engine.AddMembersWithOutboxAsync(
            groupBytes, context.Identity.Signer, packages, operationId, recipients, cancellationToken).ConfigureAwait(false);
        context.PendingNativeOutboxGroups?.Add(groupId);
        await ResumeFanoutLockedAsync(context, groupId, cancellationToken).ConfigureAwait(false);
        await PublishGroupInfoLockedAsync(context, groupId, cancellationToken).ConfigureAwait(false);
    }

    private async Task ResumeFanoutLockedAsync(Context context, string groupId, CancellationToken cancellationToken)
    {
        if (context.PendingNativeOutboxGroups is null)
        {
            var allPending = await context.Engine.GetMemberAddOutboxAsync(null, cancellationToken).ConfigureAwait(false);
            context.PendingNativeOutboxGroups = allPending
                .Select(item => item.GroupId)
                .Where(id => !string.IsNullOrEmpty(id))
                .ToHashSet(StringComparer.Ordinal);
        }

        var hasLegacy = context.PendingLegacyOutboxGroups.Contains(groupId);
        var hasNative = context.PendingNativeOutboxGroups.Contains(groupId);
        if (!hasLegacy && !hasNative)
        {
            return;
        }

        // Drain records written by releases that stored the ciphertext in JSON.
        if (hasLegacy)
        {
            foreach (var legacy in context.Outbox.Snapshot().Where(item => item.GroupId == groupId))
            {
                await DeliverAsync(legacy).ConfigureAwait(false);
                context.Outbox.Remove(legacy.OperationId);
            }

            context.PendingLegacyOutboxGroups.Remove(groupId);
        }

        if (hasNative)
        {
            var groupBytes = Encoding.UTF8.GetBytes(groupId);
            var native = await context.Engine.GetMemberAddOutboxAsync(groupBytes, cancellationToken).ConfigureAwait(false);
            foreach (var item in native)
            {
                var pending = new MlsFanoutOutbox.Pending
                {
                    OperationId = item.OperationId,
                    GroupId = item.GroupId,
                    Epoch = item.Epoch,
                    Commit = item.Commit,
                    Welcome = item.Welcome,
                    Targets = item.Targets,
                };
                await DeliverAsync(pending).ConfigureAwait(false);
                await context.Engine.ClearMemberAddOutboxAsync(groupBytes, item.OperationId, cancellationToken).ConfigureAwait(false);
            }

            context.PendingNativeOutboxGroups.Remove(groupId);
        }

        async Task DeliverAsync(MlsFanoutOutbox.Pending pending)
        {
            var version = context.SessionVersion;
            _authSession.ThrowIfChanged(version);
            try
            {
                await SendFanoutAsync(pending, version, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && version == _authSession.Version
                && (ex is SolarApiException or HttpRequestException or IOException or OperationCanceledException))
            {
                throw new MlsClientException("有尚未分发的 MLS 成员更新，网络恢复后会继续发送。", recoverable: true, innerException: ex);
            }
        }
    }

    private async Task SendFanoutAsync(MlsFanoutOutbox.Pending pending, long version, CancellationToken cancellationToken)
    {
        _authSession.ThrowIfChanged(version);
        await _api.FanoutMlsCommitAsync(pending.GroupId, new FanoutMlsCommitBody
        {
            Epoch = pending.Epoch,
            Ciphertext = pending.Commit,
            Header = HeaderBytes(new { v = 1, type = 2, epoch = pending.Epoch, scheme = Scheme }),
            ClientMessageId = pending.OperationId,
            Meta = new()
            {
                ["reason"] = JsonSerializer.SerializeToElement("member_add"),
                ["client_message_id"] = JsonSerializer.SerializeToElement(pending.OperationId),
            },
        }, cancellationToken).ConfigureAwait(false);

        foreach (var target in pending.Targets)
        {
            if (!Guid.TryParse(target.Key, out var accountId))
            {
                continue;
            }

            _authSession.ThrowIfChanged(version);
            await _api.FanoutMlsWelcomeAsync(pending.GroupId, new FanoutMlsWelcomeBody
            {
                RecipientAccountId = accountId,
                Payloads = target.Value.Select(id => new FanoutEnvelopeItemBody
                {
                    RecipientDeviceId = id,
                    Ciphertext = pending.Welcome,
                    Header = HeaderBytes(new { v = 1, type = 1, scheme = Scheme }),
                    ClientMessageId = pending.OperationId,
                }).ToList(),
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<Context> RefreshPendingPageAsync(
        long version, bool force, CancellationToken cancellationToken, long? completedAfter = null,
        bool allowDecryptionDuringBackoff = false, int take = PendingPageSize)
    {
        await _pendingPull.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Context context;
            HashSet<Guid> previouslyPending;
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                context = await EnsureContextLockedAsync(version, cancellationToken).ConfigureAwait(false);
                if ((!force && context.Inbox.IsFresh)
                    || (completedAfter is { } started && context.Inbox.LastRefreshTimestamp >= started)
                    || (allowDecryptionDuringBackoff && context.DecryptPollRetryAt > Stopwatch.GetTimestamp()))
                {
                    return context;
                }
                previouslyPending = context.Inbox.CaptureIds();
            }
            finally { _gate.Release(); }

            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            request.CancelAfter(PendingRequestTimeout);
            _authSession.ThrowIfChanged(version);
            IReadOnlyList<SnE2eeEnvelope> page;
            try
            {
                page = await _api.GetPendingMlsEnvelopesAsync(take, request.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && (ex is SolarApiException or HttpRequestException || ex is OperationCanceledException && request.IsCancellationRequested))
            {
                context.DecryptPollRetryAt = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency;
                throw new MlsClientException("暂时无法读取 MLS 信封，请稍后重试。", recoverable: true, innerException: ex);
            }
            context.DecryptPollRetryAt = 0;
            var receivedAt = Stopwatch.GetTimestamp();

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _authSession.ThrowIfChanged(version);
                if (!ReferenceEquals(_context, context)) throw new OperationCanceledException();
                context.Inbox.Replace(page, take, previouslyPending, receivedAt);
                return context;
            }
            finally { _gate.Release(); }
        }
        finally { _pendingPull.Release(); }
    }

    private async Task<int> DrainPendingAsync(long version, CancellationToken cancellationToken)
    {
        await _pendingDrainer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var applied = 0;
            var failedGroups = new HashSet<string>(StringComparer.Ordinal);
            var force = false;
            var take = PendingPageSize;
            while (true)
            {
                var context = await RefreshPendingPageAsync(version, force, cancellationToken, take: take).ConfigureAwait(false);
                bool more;
                bool full;
                while (true)
                {
                    await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        _authSession.ThrowIfChanged(version);
                        if (!ReferenceEquals(_context, context)) throw new OperationCanceledException();
                        if (context.Inbox.Next() is not { } envelope)
                        {
                            more = context.Inbox.CanAdvance;
                            full = context.Inbox.WasFull;
                            take = Math.Max(take, context.Inbox.RequestedPageSize);
                            break;
                        }
                        if (failedGroups.Contains(envelope.GroupId!))
                        {
                            context.Inbox.BlockedGroups.Add(envelope.GroupId!);
                            context.VerifiedActiveGroups.TryRemove(envelope.GroupId!, out _);
                            continue;
                        }
                        if (await ProcessEnvelopeLockedAsync(context, envelope, cancellationToken).ConfigureAwait(false))
                            applied++;
                        else
                            failedGroups.Add(envelope.GroupId!);
                    }
                    finally { _gate.Release(); }
                }

                if (!more)
                {
                    // The endpoint offers only take. A larger window can expose other
                    // groups behind a blocked prefix without acknowledging bad envelopes.
                    if (!full || take >= MaxPendingPageSize) break;
                    take = MaxPendingPageSize;
                }

                // Acknowledging a page opens space at the head of the take-only endpoint.
                force = true;
            }

            return applied;
        }
        finally { _pendingDrainer.Release(); }
    }

    private async Task PreparePendingGroupLockedAsync(Context context, string groupId, CancellationToken cancellationToken)
    {
        while (context.Inbox.Next(groupId) is { } envelope)
        {
            await ProcessEnvelopeLockedAsync(context, envelope, cancellationToken).ConfigureAwait(false);
        }

        if (context.Inbox.BlockedGroups.Contains(groupId))
        {
            throw new MlsClientException("此群组的 MLS 状态尚未同步完成，请稍后重试或在加密设置中恢复。", recoverable: true);
        }
        if (context.Inbox.WasFull)
        {
            QueuePendingDrain(context.SessionVersion);
            throw new MlsClientException("MLS 信封较多，正在继续同步。请稍后重试。", recoverable: true);
        }
    }

    private void QueuePendingDrain(long version)
    {
        lock (_pendingDrainLock)
        {
            if (_activePendingDrain == version) return;
            _activePendingDrain = version;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var session = _authSession.LinkCancellation(version, _shutdown.Token);
                await DrainPendingAsync(version, session.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is MlsClientException or MlsNativeException or SolarApiException
                or System.Net.Http.HttpRequestException or OperationCanceledException or IOException or ObjectDisposedException)
            {
                System.Diagnostics.Debug.WriteLine($"[MLS] pending drain will retry: {ex.GetType().Name}");
            }
            finally
            {
                lock (_pendingDrainLock)
                {
                    if (_activePendingDrain == version) _activePendingDrain = null;
                }
            }
        });
    }

    private async Task<bool> ProcessEnvelopeLockedAsync(Context context, SnE2eeEnvelope envelope, CancellationToken cancellationToken)
    {
        var groupId = envelope.GroupId!;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = operation.Token;
        var version = context.SessionVersion;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _authSession.ThrowIfChanged(version);
            if (envelope.Id == Guid.Empty || envelope.Ciphertext is not { Length: > 0 } ciphertext
                || envelope.Type is not (4 or 5 or 7) || context.Journal.IsUncertain(envelope.Id))
            {
                context.Inbox.BlockedGroups.Add(groupId);
                context.VerifiedActiveGroups.TryRemove(groupId, out _);
                return false;
            }

            var groupBytes = Encoding.UTF8.GetBytes(groupId);
            if (!context.Journal.IsApplied(envelope.Id))
            {
                context.Journal.Mark(envelope.Id, applied: false, groupId);
                try
                {
                    if (envelope.Type == 5)
                    {
                        await context.Engine.JoinWelcomeAsync(context.Identity.Signer, ciphertext, null, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        var result = await context.Engine.ProcessAsync(groupBytes, ciphertext, cancellationToken).ConfigureAwait(false);
                        if (result.ApplicationMessage is { } plaintext) CryptographicOperations.ZeroMemory(plaintext);
                    }
                }
                catch (MlsNativeException ex) when (IsDeterministicNativeRejection(ex))
                {
                    // Clean structured error response from the Rust engine (not a process crash or
                    // broken FFI bridge): state was not committed, so clear the unapplied mark
                    // while still blocking the group for this drain pass.
                    context.Journal.Remove(envelope.Id);
                    throw;
                }

                context.Journal.Mark(envelope.Id, applied: true, groupId);
            }

            operation.CancelAfter(PendingRequestTimeout);
            if (envelope.Type == 5)
            {
                var epoch = await context.Engine.GetEpochAsync(groupBytes, token).ConfigureAwait(false);
                var deviceId = await _deviceIds.GetDeviceIdAsync(token).ConfigureAwait(false);
                _authSession.ThrowIfChanged(version);
                await _api.AddMlsDeviceMembershipAsync(deviceId, new AddMlsDeviceMembershipBody { GroupId = groupId, Epoch = epoch }, token).ConfigureAwait(false);
            }
            // Defer uploading group_info when more envelopes for this same group are already queued behind it.
            if (!context.Inbox.HasMoreForGroup(groupId, envelope.Id))
            {
                await PublishGroupInfoLockedAsync(context, groupId, token).ConfigureAwait(false);
            }
            _authSession.ThrowIfChanged(version);
            await _api.AckMlsEnvelopeAsync(envelope.Id, token).ConfigureAwait(false);
            context.Inbox.Acknowledge(envelope.Id);
            context.Journal.Remove(envelope.Id);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested
            || version != _authSession.Version || _authSession.IsTransitioning) { throw; }
        catch (Exception ex) when (ex is MlsNativeException or MlsClientException or SolarApiException
            or System.Net.Http.HttpRequestException or OperationCanceledException or IOException)
        {
            context.Inbox.BlockedGroups.Add(groupId);
            context.VerifiedActiveGroups.TryRemove(groupId, out _);
            System.Diagnostics.Debug.WriteLine($"[MLS] pending group blocked: {ex.GetType().Name}");
            return false;
        }
    }

    private async Task PublishGroupInfoLockedAsync(Context context, string groupId, CancellationToken cancellationToken)
    {
        var groupBytes = Encoding.UTF8.GetBytes(groupId);
        var snapshot = await context.Engine.ExportGroupSnapshotAsync(groupBytes, context.Identity.Signer, cancellationToken).ConfigureAwait(false);
        if (!snapshot.Active || snapshot.GroupInfo is null || snapshot.RatchetTree is null) return;
        _authSession.ThrowIfChanged(context.SessionVersion);
        await _api.UploadMlsGroupInfoAsync(groupId, new UploadGroupInfoBody
        {
            Epoch = snapshot.Epoch,
            GroupInfo = snapshot.GroupInfo,
            RatchetTree = snapshot.RatchetTree,
        }, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsDeterministicNativeRejection(MlsNativeException ex)
        => !ex.Message.StartsWith("MLS 原生桥接", StringComparison.Ordinal)
           && !ex.Message.StartsWith("无法加载 MLS 原生引擎", StringComparison.Ordinal)
           && !ex.Message.StartsWith("无法打开 MLS SQLCipher", StringComparison.Ordinal);

    private static async Task<bool> IsActiveAsync(IMlsNativeEngine engine, byte[] groupId, CancellationToken cancellationToken)
    {
        try { return await engine.IsGroupActiveAsync(groupId, cancellationToken).ConfigureAwait(false); }
        catch (MlsNativeException) { return false; }
    }

    private static string RequireMlsGroup(SnChatRoom room)
    {
        if (room.EncryptionMode != ChatRoomEncryptionMode.Mls || string.IsNullOrWhiteSpace(room.MlsGroupId))
            throw new MlsClientException("房间未启用 MLS 或缺少 mls_group_id。", recoverable: false);
        return room.MlsGroupId;
    }

    private static string? ReadString(Dictionary<string, JsonElement>? values, string key)
        => values is not null && values.TryGetValue(key, out var value) ? value.ToString() : null;

    private static byte[] HeaderBytes(object value) => JsonSerializer.SerializeToUtf8Bytes(value, JsonDefaults.Options);

    private static void ApplyPlaintextEnvelope(SnChatMessage message, byte[] plaintext)
    {
        try
        {
        using var document = JsonDocument.Parse(plaintext);
        var root = document.RootElement;
        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String) message.Content = content.GetString();
        if (root.TryGetProperty("client_message_id", out var client) && client.ValueKind == JsonValueKind.String) message.ClientMessageId ??= client.GetString();
        if (root.TryGetProperty("replied_message_id", out var replied) && replied.ValueKind == JsonValueKind.String && Guid.TryParse(replied.GetString(), out var repliedId)) message.RepliedMessageId ??= repliedId;
        if (root.TryGetProperty("forwarded_message_id", out var forwarded) && forwarded.ValueKind == JsonValueKind.String && Guid.TryParse(forwarded.GetString(), out var forwardedId)) message.ForwardedMessageId ??= forwardedId;
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private static void ZeroIdentity(MlsSecureIdentity identity)
    {
        CryptographicOperations.ZeroMemory(identity.DatabaseKey);
        CryptographicOperations.ZeroMemory(identity.Signer);
        CryptographicOperations.ZeroMemory(identity.PublicKey);
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await ClearContextLockedAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); _gate.Dispose(); }
    }

    private async Task ClearContextLockedAsync()
    {
        if (_context is not null)
        {
            var context = _context;
            _context = null;
            try { await context.Engine.DisposeAsync().ConfigureAwait(false); }
            finally { ZeroIdentity(context.Identity); }
        }
    }

    private sealed class Context(Guid accountId, long sessionVersion, MlsSecureIdentity identity, IMlsNativeEngine engine,
        bool isNewIdentity, MlsEnvelopeJournal journal, MlsFanoutOutbox outbox)
    {
        public Guid AccountId { get; } = accountId;
        public long SessionVersion { get; } = sessionVersion;
        public MlsSecureIdentity Identity { get; } = identity;
        public IMlsNativeEngine Engine { get; } = engine;
        public bool IsNewIdentity { get; set; } = isNewIdentity;
        public bool RefillInProgress { get; set; }
        public long? NextRefillAt { get; set; }
        // Only accessed under the pending fetch gate. Sends still require a fresh check.
        public long DecryptPollRetryAt { get; set; }
        public MlsEnvelopeJournal Journal { get; } = journal;
        public MlsFanoutOutbox Outbox { get; } = outbox;
        public HashSet<string> PendingLegacyOutboxGroups { get; } = outbox
            .Snapshot()
            .Select(item => item.GroupId)
            .Where(id => !string.IsNullOrEmpty(id))
            .ToHashSet(StringComparer.Ordinal);
        public HashSet<string>? PendingNativeOutboxGroups { get; set; }
        public System.Collections.Concurrent.ConcurrentDictionary<string, byte> VerifiedActiveGroups { get; } = new(StringComparer.Ordinal);
        public MlsPendingInbox Inbox { get; } = new();
        public BoundedMlsSet<(string GroupId, Guid MessageId, string CiphertextHash)> ProcessedMessages { get; } = new(4096);
    }
}

public sealed class MlsClientException(string message, bool recoverable, Exception? innerException = null) : Exception(message, innerException)
{
    public bool Recoverable { get; } = recoverable;
}

internal static class DictionaryListExtensions
{
    public static List<TValue> GetOrAdd<TKey, TValue>(this Dictionary<TKey, List<TValue>> dictionary, TKey key)
        where TKey : notnull
    {
        if (!dictionary.TryGetValue(key, out var list)) dictionary[key] = list = [];
        return list;
    }
}
