using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Services;

/// <summary>
/// Solar Network HTTP client: Bearer auth, 401→refresh, 429→Retry-After, 5xx→retry (3).
/// </summary>
public sealed class SolarApiClient : ISolarApiClient
{
    public const string HttpClientName = "SolarApi";
    public const string BaseUrl = "https://api.solian.app";

    private const int MaxAttempts = 3;

    private static readonly MediaTypeHeaderValue JsonMediaType = new("application/json") { CharSet = "utf-8" };
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ITokenStorage _tokenStorage;
    private readonly IMlsDeviceIdProvider _mlsDeviceIdProvider;
    private readonly AuthSessionGate _session;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly ConcurrentDictionary<(string Path, long Session), Lazy<Task<byte[]>>> _chatOverviewRequests = new();
    private string? _overrideBearer;
    private volatile bool _preferApiUploadPrefix;


    public SolarApiClient(
        IHttpClientFactory httpClientFactory,
        ITokenStorage tokenStorage,
        IMlsDeviceIdProvider mlsDeviceIdProvider, AuthSessionGate session)
    {
        _httpClientFactory = httpClientFactory;
        _tokenStorage = tokenStorage;
        _mlsDeviceIdProvider = mlsDeviceIdProvider;
        _session = session;
    }

    public Task SetBearerTokenAsync(string? accessToken, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _overrideBearer = accessToken;
        return Task.CompletedTask;
    }

    public Task<TResponse> GetAsync<TResponse>(string relativePath, CancellationToken cancellationToken = default)
        => SendAsync<TResponse>(HttpMethod.Get, relativePath, content: null, cancellationToken);

    public Task<TResponse> PostAsync<TRequest, TResponse>(string relativePath, TRequest body, CancellationToken cancellationToken = default)
        => SendAsync<TResponse>(HttpMethod.Post, relativePath, CreateJsonContentFactory(body), cancellationToken);

    public async Task PostAsync<TRequest>(string relativePath, TRequest body, CancellationToken cancellationToken = default)
    {
        using var response = await SendCoreAsync(
                HttpMethod.Post,
                relativePath,
                CreateJsonContentFactory(body),
                allowRefresh: true,
                cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
    }

    public async Task PostAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        using var response = await SendCoreAsync(HttpMethod.Post, relativePath, contentFactory: null, allowRefresh: true, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
    }

    public Task<TResponse> PostAsync<TResponse>(string relativePath, CancellationToken cancellationToken = default)
        => SendAsync<TResponse>(HttpMethod.Post, relativePath, content: null, cancellationToken);

    public Task<TResponse> PatchAsync<TRequest, TResponse>(string relativePath, TRequest body, CancellationToken cancellationToken = default)
        => SendAsync<TResponse>(HttpMethod.Patch, relativePath, CreateJsonContentFactory(body), cancellationToken);

    public async Task PatchAsync<TRequest>(string relativePath, TRequest body, CancellationToken cancellationToken = default)
    {
        using var response = await SendCoreAsync(
                HttpMethod.Patch,
                relativePath,
                CreateJsonContentFactory(body),
                allowRefresh: true,
                cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        using var response = await SendCoreAsync(HttpMethod.Delete, relativePath, contentFactory: null, allowRefresh: true, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
    }

    public async Task DeleteAsync<TRequest>(string relativePath, TRequest body, CancellationToken cancellationToken = default)
    {
        using var response = await SendCoreAsync(
                HttpMethod.Delete,
                relativePath,
                CreateJsonContentFactory(body),
                allowRefresh: true,
                cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
    }

    public async Task<TResponse> SendAsync<TResponse>(
        HttpMethod method,
        string relativePath,
        HttpContent? content = null,
        CancellationToken cancellationToken = default)
    {
        var version = _session.Version;
        using var response = await SendCoreAsync(method, relativePath, content, allowRefresh: true, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        var result = await ReadResponseAsync<TResponse>(response, cancellationToken).ConfigureAwait(false);
        _session.ThrowIfChanged(version);
        return result;
    }

    /// <summary>SendAsync for callers that re-create their body per retry attempt (large uploads).</summary>
    private async Task<TResponse> SendAsync<TResponse>(
        HttpMethod method,
        string relativePath,
        Func<HttpContent> contentFactory,
        CancellationToken cancellationToken)
    {
        var version = _session.Version;
        using var response = await SendCoreAsync(method, relativePath, contentFactory, allowRefresh: true, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        var result = await ReadResponseAsync<TResponse>(response, cancellationToken).ConfigureAwait(false);
        _session.ThrowIfChanged(version);
        return result;
    }

    // —— Business ——

    public Task<SnAccount> GetMeAsync(CancellationToken cancellationToken = default)
        => GetAsync<SnAccount>("/stargate/auth/me", cancellationToken);

    public Task<SnAccount> GetPassportMeAsync(CancellationToken cancellationToken = default)
        => GetAsync<SnAccount>("/stargate/accounts/me", cancellationToken);

    public async Task<SnAccountProfile> GetMyProfileAsync(CancellationToken cancellationToken = default)
    {
        // Prefer Passport account which embeds profile.
        try
        {
            var passport = await GetPassportMeAsync(cancellationToken).ConfigureAwait(false);
            if (passport.Profile is not null)
            {
                return passport.Profile;
            }
        }
        catch (SolarApiException)
        {
            // fall through to /stargate/auth/me
        }

        var me = await GetMeAsync(cancellationToken).ConfigureAwait(false);
        return me.Profile
            ?? throw new SolarApiException("当前账户没有可用的 profile 数据。");
    }

    public Task<SnAccountProfile> UpdateMyProfileAsync(ProfileRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PatchAsync<ProfileRequest, SnAccountProfile>("/stargate/accounts/me/profile", request, cancellationToken);
    }

    public Task<SnAccountStatus> GetMyStatusAsync(CancellationToken cancellationToken = default)
        => GetAsync<SnAccountStatus>("/passport/accounts/me/statuses", cancellationToken);

    public Task<SnAccountStatus> SetMyStatusAsync(StatusRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<StatusRequest, SnAccountStatus>("/passport/accounts/me/statuses", request, cancellationToken);
    }

    public async Task<SnCheckInResult?> GetCheckInAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SnCheckInResult>("/passport/accounts/me/check-in?version=1", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task<SnCheckInResult> DoCheckInAsync(CancellationToken cancellationToken = default)
        => PostAsync<SnCheckInResult>("/passport/accounts/me/check-in?version=1", cancellationToken);

    public async Task<List<SnAccount>> SearchAccountsAsync(
        string query,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        take = take <= 0 ? 20 : Math.Min(take, 50);
        var path =
            $"/stargate/accounts/search?query={Uri.EscapeDataString(query.Trim())}&take={take}";
        return await GetListAsync<SnAccount>(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnChatRoom>> GetChatRoomsAsync(CancellationToken cancellationToken = default)
    {
        // Official Solian web accepts array OR { data|items|rooms: [] }.
        var utf8 = await GetChatOverviewUtf8Async("/messager/chat", cancellationToken).ConfigureAwait(false);
        return JsonListParser.ParseList<SnChatRoom>(utf8);
    }

    public Task<SnChatRoom> GetChatRoomAsync(Guid roomId, CancellationToken cancellationToken = default)
        => GetAsync<SnChatRoom>($"/messager/chat/{roomId:D}", cancellationToken);

    public Task<SnChatRoom> CreateChatRoomAsync(ChatRoomRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<ChatRoomRequest, SnChatRoom>("/messager/chat", request, cancellationToken);
    }

    public Task<SnChatRoom> UpdateChatRoomAsync(Guid roomId, ChatRoomRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PatchAsync<ChatRoomRequest, SnChatRoom>($"/messager/chat/{roomId:D}", request, cancellationToken);
    }

    public Task DeleteChatRoomAsync(Guid roomId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/messager/chat/{roomId:D}", cancellationToken);

    public Task<SnChatRoom> CreateDirectChatAsync(Guid relatedUserId, CancellationToken cancellationToken = default)
    {
        var body = new DirectMessageRequest { RelatedUserId = relatedUserId };
        return PostAsync<DirectMessageRequest, SnChatRoom>("/messager/chat/direct", body, cancellationToken);
    }

    public async Task<SnChatRoom?> GetDirectChatAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SnChatRoom>($"/messager/chat/direct/{accountId:D}", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<List<SnChatMessage>> GetMessagesAsync(
        string roomId,
        int offset,
        int take,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);

        var path = $"/messager/chat/{Uri.EscapeDataString(roomId)}/messages?offset={offset}&take={take}";
        return await GetListAsync<SnChatMessage>(path, cancellationToken).ConfigureAwait(false);
    }

    public Task<SnChatMessage> GetMessageAsync(Guid roomId, Guid messageId, CancellationToken cancellationToken = default)
        => GetAsync<SnChatMessage>($"/messager/chat/{roomId:D}/messages/{messageId:D}", cancellationToken);

    public async Task<Dictionary<string, ChatSummaryResponse>> GetChatSummaryAsync(CancellationToken cancellationToken = default)
    {
        var utf8 = await GetChatOverviewUtf8Async("/messager/chat/summary", cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonListParser.ParseStringKeyDictionary<ChatSummaryResponse>(utf8);
        }
        catch (JsonException ex)
        {
            throw new SolarApiException("Failed to deserialize chat summary.", HttpStatusCode.OK, null, ex);
        }
    }

    private async Task<byte[]> GetChatOverviewUtf8Async(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var session = _session.Version;
        _session.ThrowIfChanged(session);

        // Share raw UTF-8 response bytes while in flight (zero UTF-16 string allocation).
        var request = _chatOverviewRequests.GetOrAdd((path, session), key =>
            new Lazy<Task<byte[]>>(() => LoadChatOverviewUtf8Async(key)));
        var result = await request.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        _session.ThrowIfChanged(session);
        return result;
    }

    private async Task<byte[]> LoadChatOverviewUtf8Async((string Path, long Session) key)
    {
        try
        {
            _session.ThrowIfChanged(key.Session);
            using var requestCancellation = _session.LinkCancellation(key.Session, CancellationToken.None);
            return await GetBytesAsync(key.Path, requestCancellation.Token, key.Session).ConfigureAwait(false);
        }
        finally
        {
            _chatOverviewRequests.TryRemove(key, out _);
        }
    }

    private static readonly string[] UnreadCountKeys = ["count", "unread", "data", "total"];

    public async Task<int> GetChatUnreadCountAsync(CancellationToken cancellationToken = default)
    {
        var json = await GetStringAsync("/messager/chat/unread", cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Number && root.TryGetInt32(out var count)) return count;
        if (root.ValueKind == JsonValueKind.Object)
            foreach (var key in UnreadCountKeys)
                if (root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out count))
                    return count;
        throw new SolarApiException("Unread count response has an unsupported shape.");
    }
    public Task MarkAllChatRoomsReadAsync(CancellationToken cancellationToken = default)
        => PostAsync("/messager/chat/read-all", cancellationToken);

    public Task SendMessageAsync(string roomId, SendMessageRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        ArgumentNullException.ThrowIfNull(request);
        var path = $"/messager/chat/{Uri.EscapeDataString(roomId)}/messages";
        return PostAsync(path, request, cancellationToken);
    }

    public Task<ChatThreadResponse> GetChatThreadAsync(
        Guid roomId,
        Guid messageId,
        int offset = 0,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        offset = Math.Max(0, offset);
        take = take <= 0 ? 20 : Math.Min(take, 100);
        return GetAsync<ChatThreadResponse>(
            $"/messager/chat/{roomId:D}/messages/{messageId:D}/thread?offset={offset}&take={take}",
            cancellationToken);
    }

    public Task EditMessageAsync(Guid roomId, Guid messageId, SendMessageRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PatchAsync($"/messager/chat/{roomId:D}/messages/{messageId:D}", request, cancellationToken);
    }

    public Task DeleteMessageAsync(
        Guid roomId,
        Guid messageId,
        DeleteMessageRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        var path = $"/messager/chat/{roomId:D}/messages/{messageId:D}";
        return request is null
            ? DeleteAsync(path, cancellationToken)
            : DeleteAsync(path, request, cancellationToken);
    }

    public Task ModerateDeleteMessageAsync(
        Guid roomId,
        Guid messageId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var body = new DeleteChatRoomMessageRequest { Reason = reason };
        return DeleteAsync($"/messager/chat/rooms/{roomId:D}/messages/{messageId:D}", body, cancellationToken);
    }

    public Task<SnChatReaction> ReactToMessageAsync(
        Guid roomId,
        Guid messageId,
        MessageReactionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<MessageReactionRequest, SnChatReaction>(
            $"/messager/chat/{roomId:D}/messages/{messageId:D}/reactions",
            request,
            cancellationToken);
    }

    public Task RemoveMessageReactionAsync(
        Guid roomId,
        Guid messageId,
        string symbol,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        return DeleteAsync(
            $"/messager/chat/{roomId:D}/messages/{messageId:D}/reactions/{Uri.EscapeDataString(symbol)}",
            cancellationToken);
    }

    public async Task<List<SnChatReaction>> GetMessageReactionsAsync(
        Guid roomId,
        Guid messageId,
        int offset = 0,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        var path = $"/messager/chat/{roomId:D}/messages/{messageId:D}/reactions?offset={offset}&take={take}";
        return await GetListAsync<SnChatReaction>(path, cancellationToken).ConfigureAwait(false);
    }

    public Task<SnChatMessagePin> PinMessageAsync(
        Guid roomId,
        Guid messageId,
        DateTimeOffset? expiresAt = null,
        CancellationToken cancellationToken = default)
    {
        var body = new PinMessageRequest { MessageId = messageId, ExpiresAt = expiresAt };
        return PostAsync<PinMessageRequest, SnChatMessagePin>($"/messager/chat/{roomId:D}/pins", body, cancellationToken);
    }

    public Task UnpinMessageAsync(Guid roomId, Guid pinId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/messager/chat/{roomId:D}/pins/{pinId:D}", cancellationToken);

    public async Task<List<SnChatMessagePin>> GetPinnedMessagesAsync(
        Guid roomId,
        bool includeExpired = false,
        CancellationToken cancellationToken = default)
    {
        var path = $"/messager/chat/{roomId:D}/pins?includeExpired={(includeExpired ? "true" : "false")}";
        return await GetListAsync<SnChatMessagePin>(path, cancellationToken).ConfigureAwait(false);
    }

    public Task<SnChatMessage> SendPlaceholderMessageAsync(
        Guid roomId,
        string kind,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        var body = new SendPlaceholderMessageRequest { Kind = kind };
        return PostAsync<SendPlaceholderMessageRequest, SnChatMessage>(
            $"/messager/chat/{roomId:D}/messages/placeholder",
            body,
            cancellationToken);
    }

    public Task<SnChatMessage> RedirectMessagesAsync(
        Guid roomId,
        IEnumerable<Guid> messageIds,
        CancellationToken cancellationToken = default)
    {
        var body = new RedirectMessagesRequest { MessageIds = messageIds.ToList() };
        return PostAsync<RedirectMessagesRequest, SnChatMessage>(
            $"/messager/chat/{roomId:D}/messages/redirect",
            body,
            cancellationToken);
    }

    public async Task<SnChatMessage> SendVoiceMessageAsync(
        Guid roomId,
        Stream file,
        string fileName,
        string contentType,
        int durationMs,
        string? nonce = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);

        await using var ownedBuffer = file.CanSeek ? null : new MemoryStream();
        if (ownedBuffer is not null)
        {
            await file.CopyToAsync(ownedBuffer, cancellationToken).ConfigureAwait(false);
            file = ownedBuffer;
        }

        file.Position = 0;
        var fileSize = file.Length;
        MultipartFormDataContent BuildMultipart()
            => BuildVoiceMessageContent(file, fileSize, fileName, contentType, durationMs, nonce);

        return await SendAsync<SnChatMessage>(
                HttpMethod.Post,
                $"/messager/chat/{roomId:D}/messages/voice",
                BuildMultipart,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task MarkChatRoomReadAsync(string roomId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        var id = Uri.EscapeDataString(roomId);
        try
        {
            await PostAsync($"/messager/chat/{id}/read", cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            await PostAsync($"/messager/chat/{id}/messages/read", cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<SyncResponse> SyncRoomMessagesAsync(
        string roomId,
        SyncRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        ArgumentNullException.ThrowIfNull(request);
        var path = $"/messager/chat/{Uri.EscapeDataString(roomId)}/sync";
        try
        {
            return await PostAsync<SyncRequest, SyncResponse>(path, request, cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.Message.Contains("deserialize", StringComparison.OrdinalIgnoreCase))
        {
            // Lenient: pull raw JSON and only keep messages array.
            var json = await PostForStringAsync(path, request, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var messages = new List<SnChatMessage>();
            if (root.TryGetProperty("messages", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                messages = JsonListParser.DeserializeArrayLenient<SnChatMessage>(arr);
            }

            var totalCount = root.TryGetProperty("total_count", out var total)
                && total.ValueKind == JsonValueKind.Number && total.TryGetInt32(out var count) ? count : -1;
            return new SyncResponse { Messages = messages, TotalCount = totalCount };
        }
    }

    public Task<GlobalSyncResponse> SyncAllChatMessagesAsync(SyncRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<SyncRequest, GlobalSyncResponse>("/messager/chat/sync", request, cancellationToken);
    }

    public Task<ChatRoomSyncResponse> SyncChatRoomsAsync(long lastSyncTimestamp, CancellationToken cancellationToken = default)
    {
        var body = new ChatRoomSyncRequest { LastSyncTimestamp = lastSyncTimestamp };
        return PostAsync<ChatRoomSyncRequest, ChatRoomSyncResponse>("/messager/chat/rooms/sync", body, cancellationToken);
    }

    public async Task<List<SnChatMember>> GetChatMembersAsync(Guid roomId, CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnChatMember>($"/messager/chat/{roomId:D}/members", cancellationToken).ConfigureAwait(false);
    }

    public Task<SnChatMember> GetMyChatMembershipAsync(Guid roomId, CancellationToken cancellationToken = default)
        => GetAsync<SnChatMember>($"/messager/chat/{roomId:D}/members/me", cancellationToken);

    public Task<OnlineMembersResponse> GetOnlineMembersAsync(Guid roomId, CancellationToken cancellationToken = default)
        => GetAsync<OnlineMembersResponse>($"/messager/chat/{roomId:D}/members/online", cancellationToken);

    public Task LeaveChatRoomAsync(Guid roomId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/messager/chat/{roomId:D}/members/me/profile", cancellationToken);

    public Task RemoveChatMemberAsync(Guid roomId, Guid memberId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/messager/chat/{roomId:D}/members/{memberId:D}", cancellationToken);

    public Task TimeoutChatMemberAsync(
        Guid roomId,
        Guid memberId,
        ChatTimeoutRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync($"/messager/chat/{roomId:D}/members/{memberId:D}/timeout", request, cancellationToken);
    }

    public Task ClearChatMemberTimeoutAsync(Guid roomId, Guid memberId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/messager/chat/{roomId:D}/members/{memberId:D}/timeout", cancellationToken);

    public Task TimeoutAccountInRoomAsync(
        Guid roomId,
        Guid accountId,
        ChatTimeoutRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync($"/messager/chat/rooms/{roomId:D}/members/{accountId:D}/timeout", request, cancellationToken);
    }

    public Task<SnChatMember> UpdateMyChatNotifyAsync(
        Guid roomId,
        ChatMemberNotifyRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PatchAsync<ChatMemberNotifyRequest, SnChatMember>(
            $"/messager/chat/{roomId:D}/members/me/notify",
            request,
            cancellationToken);
    }

    public Task<SnChatMember> UpdateMyChatProfileAsync(
        Guid roomId,
        ChatMemberProfileRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PatchAsync<ChatMemberProfileRequest, SnChatMember>(
            $"/messager/chat/{roomId:D}/members/me/profile",
            request,
            cancellationToken);
    }

    public Task InviteToChatRoomAsync(Guid roomId, CancellationToken cancellationToken = default)
        => PostAsync($"/messager/chat/invites/{roomId:D}", cancellationToken);

    public async Task<List<SnChatRoom>> GetChatInvitesAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnChatRoom>("/messager/chat/invites", cancellationToken).ConfigureAwait(false);
    }

    public Task AcceptChatInviteAsync(Guid roomId, CancellationToken cancellationToken = default)
        => PostAsync($"/messager/chat/invites/{roomId:D}/accept", cancellationToken);

    public Task DeclineChatInviteAsync(Guid roomId, CancellationToken cancellationToken = default)
        => PostAsync($"/messager/chat/invites/{roomId:D}/decline", cancellationToken);

    public async Task<List<RoomSubscriptionEntry>> GetRoomSubscriptionsAsync(
        Guid roomId,
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<RoomSubscriptionEntry>($"/messager/chat/{roomId:D}/subscriptions", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<AccountSubscriptionEntry>> GetMyChatSubscriptionsAsync(
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<AccountSubscriptionEntry>("/messager/chat/accounts/me/subscriptions", cancellationToken).ConfigureAwait(false);
    }

    public Task<ChatAccountStatusResponse> GetMyChatStatusAsync(CancellationToken cancellationToken = default)
        => GetAsync<ChatAccountStatusResponse>("/messager/chat/accounts/me/status", cancellationToken);

    public async Task<List<SnChatGroup>> GetChatGroupsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnChatGroup>("/messager/chat/groups", cancellationToken).ConfigureAwait(false);
    }

    public Task<SnChatGroup> UpdateChatGroupAsync(
        Guid groupId,
        UpdateGroupRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PatchAsync<UpdateGroupRequest, SnChatGroup>(
            $"/messager/chat/groups/{groupId:D}",
            request,
            cancellationToken);
    }

    public Task DeleteChatGroupAsync(Guid groupId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/messager/chat/groups/{groupId:D}", cancellationToken);

    public Task MoveRoomToGroupAsync(Guid roomId, Guid? groupId, CancellationToken cancellationToken = default)
    {
        var body = new MoveToGroupRequest { GroupId = groupId };
        return PatchAsync($"/messager/chat/rooms/{roomId:D}/group", body, cancellationToken);
    }

    public Task<List<Autocompletion>> AutocompleteChatAsync(
        Guid roomId,
        string content,
        CancellationToken cancellationToken = default)
    {
        var body = new AutocompletionRequest { Content = content };
        return PostListAsync<AutocompletionRequest, Autocompletion>(
            $"/messager/chat/{roomId:D}/autocomplete",
            body,
            cancellationToken);
    }

    public async Task<List<ChatBotCommand>> GetBotCommandsAsync(Guid roomId, CancellationToken cancellationToken = default)
    {
        // OpenAPI: object map { "botKey": [ SnBotCommand, ... ], ... } — sometimes a bare array.
        using var response = await SendCoreAsync(
                HttpMethod.Get,
                $"/messager/chat/{roomId:D}/bots/commands",
                contentFactory: null,
                allowRefresh: true,
                cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        if (stream.CanSeek && stream.Length == 0)
        {
            return [];
        }

        try
        {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return ParseBotCommandsMap(doc.RootElement);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<ChatBotCommand> ParseBotCommandsMap(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return JsonListParser.DeserializeArrayLenient<ChatBotCommand>(root);
        }

        var list = new List<ChatBotCommand>();
        if (root.ValueKind == JsonValueKind.Object)
        {
            // Prefer nested data if present without re-serializing to a raw JSON string.
            if (root.TryGetProperty("data", out var data) && data.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                return ParseBotCommandsMap(data);
            }

            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var cmd in JsonListParser.DeserializeArrayLenient<ChatBotCommand>(prop.Value))
                    {
                        cmd.BotKey = prop.Name;
                        list.Add(cmd);
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    try
                    {
                        var cmd = prop.Value.Deserialize<ChatBotCommand>(JsonDefaults.Options);
                        if (cmd is not null)
                        {
                            cmd.BotKey ??= prop.Name;
                            list.Add(cmd);
                        }
                    }
                    catch (JsonException)
                    {
                        // skip
                    }
                }
            }
        }

        return list;
    }

    public Task MarkDeviceJoinedRoomAsync(Guid roomId, CancellationToken cancellationToken = default)
        => PostAsync($"/messager/chat/{roomId:D}/devices/me/joined", cancellationToken);

    public Task EnableRoomMlsAsync(
        Guid roomId,
        string? mlsGroupId = null,
        Dictionary<string, JsonElement>? e2eePolicy = null,
        CancellationToken cancellationToken = default)
    {
        var body = new EnableMlsRequest
        {
            MlsGroupId = mlsGroupId,
            E2eePolicy = e2eePolicy,
        };
        return PostAsync($"/messager/chat/{roomId:D}/mls/enable", body, cancellationToken);
    }

    public async Task<SnMlsKeyPackage> PublishMlsKeyPackageAsync(
        PublishMlsKeyPackageBody request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var deviceId = await _mlsDeviceIdProvider.GetDeviceIdAsync(cancellationToken).ConfigureAwait(false);
        var body = MlsRequestFactory.BindDeviceId(request, deviceId);
        return await SendMlsWithBodyAsync<PublishMlsKeyPackageBody, SnMlsKeyPackage>(
                MlsApiRoutes.PublishKeyPackage(), body, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<MlsKeyPackageStatusResponse> GetMlsKeyPackageStatusAsync(CancellationToken cancellationToken = default)
        => SendMlsForResponseAsync<MlsKeyPackageStatusResponse>(MlsApiRoutes.KeyPackageStatus(), cancellationToken);

    public Task<List<MlsDeviceKeyPackageResponse>> GetMlsDeviceKeyPackagesAsync(
        Guid accountId,
        bool? consume = null,
        CancellationToken cancellationToken = default)
        => SendMlsForResponseAsync<List<MlsDeviceKeyPackageResponse>>(
            MlsApiRoutes.AccountDeviceKeys(accountId, consume), cancellationToken);

    public Task<BatchCheckMlsReadyResponse> CheckMlsUsersReadyAsync(
        BatchCheckMlsReadyRequest request,
        CancellationToken cancellationToken = default)
        => SendMlsWithBodyAsync<BatchCheckMlsReadyRequest, BatchCheckMlsReadyResponse>(
            MlsApiRoutes.UsersReadyBatch(), request, cancellationToken);

    public Task<CheckMlsReadyResponse> CheckMlsUserReadyAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
        => SendMlsForResponseAsync<CheckMlsReadyResponse>(MlsApiRoutes.UserReady(accountId), cancellationToken);

    public Task<List<MlsDeviceKeyPackageResponse>> GetMlsCapableDevicesAsync(
        string groupId,
        CancellationToken cancellationToken = default)
        => SendMlsForResponseAsync<List<MlsDeviceKeyPackageResponse>>(
            MlsApiRoutes.GroupCapableDevices(groupId), cancellationToken);

    public Task<SnMlsGroupState> BootstrapMlsGroupAsync(
        string groupId,
        BootstrapMlsGroupBody request,
        CancellationToken cancellationToken = default)
        => SendMlsWithBodyAsync<BootstrapMlsGroupBody, SnMlsGroupState>(
            MlsApiRoutes.BootstrapGroup(groupId), request, cancellationToken);

    public Task<SnMlsGroupState> CommitMlsGroupAsync(
        string groupId,
        CommitMlsGroupBody request,
        CancellationToken cancellationToken = default)
        => SendMlsWithBodyAsync<CommitMlsGroupBody, SnMlsGroupState>(
            MlsApiRoutes.CommitGroup(groupId), request, cancellationToken);

    public Task<List<SnE2eeEnvelope>> FanoutMlsWelcomeAsync(
        string groupId,
        FanoutMlsWelcomeBody request,
        CancellationToken cancellationToken = default)
        => SendMlsWithBodyAsync<FanoutMlsWelcomeBody, List<SnE2eeEnvelope>>(
            MlsApiRoutes.FanoutWelcome(groupId), request, cancellationToken);

    public Task<SnMlsDeviceMembership> MarkMlsReshareRequiredAsync(
        string groupId,
        MarkMlsReshareRequiredBody request,
        CancellationToken cancellationToken = default)
        => SendMlsWithBodyAsync<MarkMlsReshareRequiredBody, SnMlsDeviceMembership>(
            MlsApiRoutes.MarkReshareRequired(groupId), request, cancellationToken);

    public Task<List<SnMlsDeviceMembership>> GetMyMlsReshareRequiredAsync(
        CancellationToken cancellationToken = default)
        => SendMlsForResponseAsync<List<SnMlsDeviceMembership>>(
            MlsApiRoutes.MyReshareRequired(), cancellationToken);

    public Task CompleteMlsReshareAsync(string groupId, CancellationToken cancellationToken = default)
        => SendMlsNoResponseAsync(MlsApiRoutes.CompleteReshare(groupId), content: null, cancellationToken);

    public Task UploadMlsGroupInfoAsync(
        string groupId,
        UploadGroupInfoBody request,
        CancellationToken cancellationToken = default)
        => SendMlsWithBodyNoResponseAsync(MlsApiRoutes.UploadGroupInfo(groupId), request, cancellationToken);

    public Task<MlsGroupInfoResponse> GetMlsGroupInfoAsync(string groupId, CancellationToken cancellationToken = default)
        => SendMlsForResponseAsync<MlsGroupInfoResponse>(MlsApiRoutes.GetGroupInfo(groupId), cancellationToken);

    public Task<List<SnE2eeEnvelope>> FanoutMlsMessageAsync(
        FanoutEnvelopeBody request,
        CancellationToken cancellationToken = default)
        => SendMlsWithBodyAsync<FanoutEnvelopeBody, List<SnE2eeEnvelope>>(
            MlsApiRoutes.FanoutMessage(), request, cancellationToken);

    public Task<List<SnE2eeEnvelope>> FanoutMlsCommitAsync(
        string groupId,
        FanoutMlsCommitBody request,
        CancellationToken cancellationToken = default)
        => SendMlsWithBodyAsync<FanoutMlsCommitBody, List<SnE2eeEnvelope>>(
            MlsApiRoutes.FanoutCommit(groupId), request, cancellationToken);

    public Task<List<SnE2eeEnvelope>> FanoutMlsGroupMessageAsync(
        string groupId,
        FanoutMlsGroupMessageBody request,
        CancellationToken cancellationToken = default)
        => SendMlsWithBodyAsync<FanoutMlsGroupMessageBody, List<SnE2eeEnvelope>>(
            MlsApiRoutes.FanoutGroupMessage(groupId), request, cancellationToken);

    public Task<List<SnE2eeEnvelope>> GetPendingMlsEnvelopesAsync(
        int take = 100,
        CancellationToken cancellationToken = default)
        => SendMlsForResponseAsync<List<SnE2eeEnvelope>>(MlsApiRoutes.PendingEnvelopes(take), cancellationToken);

    public Task<SnE2eeEnvelope> AckMlsEnvelopeAsync(
        Guid envelopeId,
        CancellationToken cancellationToken = default)
        => SendMlsForResponseAsync<SnE2eeEnvelope>(MlsApiRoutes.AckEnvelope(envelopeId), cancellationToken);

    public Task RevokeMlsDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
        => SendMlsNoResponseAsync(MlsApiRoutes.RevokeDevice(deviceId), content: null, cancellationToken);

    public Task<SnMlsDeviceMembership> AddMlsDeviceMembershipAsync(
        string deviceId,
        AddMlsDeviceMembershipBody request,
        CancellationToken cancellationToken = default)
        => SendMlsWithBodyAsync<AddMlsDeviceMembershipBody, SnMlsDeviceMembership>(
            MlsApiRoutes.AddDeviceMembership(deviceId), request, cancellationToken);

    public Task<SnMlsGroupState> ResetMlsGroupAsync(
        string groupId,
        ResetMlsGroupBody request,
        CancellationToken cancellationToken = default)
        => SendMlsWithBodyAsync<ResetMlsGroupBody, SnMlsGroupState>(
            MlsApiRoutes.ResetGroup(groupId), request, cancellationToken);

    private Task<TResponse> SendMlsForResponseAsync<TResponse>(
        MlsApiEndpoint endpoint,
        CancellationToken cancellationToken)
        => SendAsync<TResponse>(endpoint.Method, endpoint.Path, content: null, cancellationToken);

    private Task<TResponse> SendMlsWithBodyAsync<TRequest, TResponse>(
        MlsApiEndpoint endpoint,
        TRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync<TResponse>(
            endpoint.Method,
            endpoint.Path,
            JsonContent.Create(request, options: JsonDefaults.Options),
            cancellationToken);
    }

    private Task SendMlsWithBodyNoResponseAsync<TRequest>(
        MlsApiEndpoint endpoint,
        TRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendMlsNoResponseAsync(
            endpoint,
            JsonContent.Create(request, options: JsonDefaults.Options),
            cancellationToken);
    }

    private async Task SendMlsNoResponseAsync(
        MlsApiEndpoint endpoint,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        using var response = await SendCoreAsync(
                endpoint.Method,
                endpoint.Path,
                content,
                allowRefresh: true,
                cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
    }

    public async Task<List<SnChatRoom>> GetRealmChatRoomsAsync(string slug, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        return await GetListAsync<SnChatRoom>($"/messager/realms/{Uri.EscapeDataString(slug)}/chat", cancellationToken).ConfigureAwait(false);
    }

    public Task<JoinCallResponse> JoinRealtimeCallAsync(Guid roomId, CancellationToken cancellationToken = default)
        => GetAsync<JoinCallResponse>($"/messager/chat/realtime/{roomId:D}/join", cancellationToken);

    public async Task<JoinCallResponse?> GetRealtimeCallAsync(Guid roomId, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<JoinCallResponse>($"/messager/chat/realtime/{roomId:D}", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<List<CallParticipant>> GetRealtimeParticipantsAsync(
        Guid roomId,
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<CallParticipant>($"/messager/chat/realtime/{roomId:D}/participants", cancellationToken).ConfigureAwait(false);
    }

    public Task InviteToRealtimeCallAsync(Guid roomId, Guid targetAccountId, CancellationToken cancellationToken = default)
        => PostAsync($"/messager/chat/realtime/{roomId:D}/invite/{targetAccountId:D}", cancellationToken);

    public Task KickFromRealtimeCallAsync(
        Guid roomId,
        Guid targetAccountId,
        KickParticipantRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        var path = $"/messager/chat/realtime/{roomId:D}/kick/{targetAccountId:D}";
        return request is null
            ? PostAsync(path, cancellationToken)
            : PostAsync(path, request, cancellationToken);
    }

    public Task MuteRealtimeParticipantAsync(Guid roomId, Guid targetAccountId, CancellationToken cancellationToken = default)
        => PostAsync($"/messager/chat/realtime/{roomId:D}/mute/{targetAccountId:D}", cancellationToken);

    public Task UnmuteRealtimeParticipantAsync(Guid roomId, Guid targetAccountId, CancellationToken cancellationToken = default)
        => PostAsync($"/messager/chat/realtime/{roomId:D}/unmute/{targetAccountId:D}", cancellationToken);

    private async Task<string> GetStringAsync(string relativePath, CancellationToken cancellationToken, long? expectedSession = null)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, relativePath, contentFactory: null, allowRefresh: true, cancellationToken, expectedSession)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<byte[]> GetBytesAsync(string relativePath, CancellationToken cancellationToken, long? expectedSession = null)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, relativePath, contentFactory: null, allowRefresh: true, cancellationToken, expectedSession)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<T>> GetListAsync<T>(string relativePath, CancellationToken cancellationToken, long? expectedSession = null)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, relativePath, contentFactory: null, allowRefresh: true, cancellationToken, expectedSession)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonListParser.ParseListAsync<T>(stream, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<TResponse>> PostListAsync<TRequest, TResponse>(
        string relativePath,
        TRequest body,
        CancellationToken cancellationToken)
    {
        using var response = await SendCoreAsync(
                HttpMethod.Post,
                relativePath,
                CreateJsonContentFactory(body),
                allowRefresh: true,
                cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonListParser.ParseListAsync<TResponse>(stream, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> PostForStringAsync<TRequest>(string relativePath, TRequest body, CancellationToken cancellationToken)
    {
        using var response = await SendCoreAsync(
                HttpMethod.Post,
                relativePath,
                CreateJsonContentFactory(body),
                allowRefresh: true,
                cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnNotification>> GetNotificationsAsync(
        int offset,
        int take,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        // unmark=false: listing must not auto-mark as read
        var path = $"/ring/notifications?offset={offset}&take={take}&unmark=false";
        return await GetListAsync<SnNotification>(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> GetNotificationCountAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<int>("/ring/notifications/count", cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException)
        {
            // Fallback: count unviewed from first page
            var list = await GetNotificationsAsync(0, 50, cancellationToken).ConfigureAwait(false);
            return list.Count(n => n.ViewedAt is null);
        }
    }

    public Task MarkAllNotificationsReadAsync(CancellationToken cancellationToken = default)
        => PostAsync("/ring/notifications/all/read", cancellationToken);

    public async Task<List<NotificationPreference>> GetNotificationPreferencesAsync(
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<NotificationPreference>("/ring/notifications/preferences", cancellationToken).ConfigureAwait(false);
    }

    public Task<NotificationPreference> GetNotificationPreferenceAsync(
        string topic,
        CancellationToken cancellationToken = default)
        => GetAsync<NotificationPreference>(
            $"/ring/notifications/preferences/{Uri.EscapeDataString(topic.Trim())}",
            cancellationToken);

    public Task<NotificationPreference> SetNotificationPreferenceAsync(
        string topic,
        NotificationPreferenceLevel preference,
        CancellationToken cancellationToken = default)
        => SendAsync<NotificationPreference>(
            HttpMethod.Put,
            $"/ring/notifications/preferences/{Uri.EscapeDataString(topic.Trim())}",
            JsonContent.Create(new NotificationPreferenceRequest { Preference = preference }, options: JsonDefaults.Options),
            cancellationToken);

    public Task ResetNotificationPreferenceAsync(
        string topic,
        CancellationToken cancellationToken = default)
        => DeleteAsync($"/ring/notifications/preferences/{Uri.EscapeDataString(topic.Trim())}", cancellationToken);

    public async Task<List<NotificationPushSubscription>> GetNotificationPushSubscriptionsAsync(
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<NotificationPushSubscription>("/ring/notifications/subscription", cancellationToken).ConfigureAwait(false);
    }

    public Task<NotificationPushSubscription> RegisterNotificationPushSubscriptionAsync(
        NotificationPushSubscriptionRequest request,
        bool force = false,
        CancellationToken cancellationToken = default)
        => SendAsync<NotificationPushSubscription>(
            HttpMethod.Put,
            $"/ring/notifications/subscription?force={(force ? "true" : "false")}",
            JsonContent.Create(request, options: JsonDefaults.Options),
            cancellationToken);

    public async Task<NotificationPushSubscription?> GetCurrentNotificationPushSubscriptionAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<NotificationPushSubscription>(
                "/ring/notifications/subscription/current", cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<NotificationPushSubscription?> RegisterSopNotificationSubscriptionAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await SendCoreAsync(
                HttpMethod.Post,
                "/ring/notifications/sop/subscription",
                content: null,
                allowRefresh: true,
                cancellationToken).ConfigureAwait(false);
            await EnsureSuccessAsync(response).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) return null;
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("subscription", out var subscription))
            {
                return subscription.Deserialize<NotificationPushSubscription>(JsonDefaults.Options);
            }

            return JsonSerializer.Deserialize<NotificationPushSubscription>(json, JsonDefaults.Options);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            return null;
        }
    }

    public Task DeleteNotificationPushSubscriptionAsync(
        Guid subscriptionId,
        CancellationToken cancellationToken = default)
        => DeleteAsync($"/ring/notifications/subscription/{subscriptionId:D}", cancellationToken);

    public async Task<List<PostWatchPreference>> GetPostWatchPreferencesAsync(
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<PostWatchPreference>("/sphere/posts/watch", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<PostWatchPreference>> UpdatePostWatchPreferencesAsync(
        PostWatchPreferencesRequest request,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendCoreAsync(
            HttpMethod.Put,
            "/sphere/posts/watch",
            CreateJsonContentFactory(request),
            allowRefresh: true,
            cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonListParser.ParseListAsync<PostWatchPreference>(stream, cancellationToken).ConfigureAwait(false);
    }

    // —— Drive ——

    public async Task<List<SnCloudFile>> GetMyFilesAsync(
        string? parentId,
        int offset,
        int take,
        bool recycled = false,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 50 : take;
        offset = Math.Max(0, offset);
        var recycledFlag = recycled ? "true" : "false";
        var query = $"offset={offset}&take={take}&order=date&orderDesc=true&recycled={recycledFlag}";

        // Gateway: /api → /drive
        string path;
        if (string.IsNullOrWhiteSpace(parentId))
        {
            path = $"/drive/files/me?{query}";
        }
        else
        {
            path = $"/drive/files/{Uri.EscapeDataString(parentId)}/children?{query}";
        }

        try
        {
            return await GetFileListFlexibleAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException)
        {
            // Fallback to documented /api prefix (some gateways still accept it).
            var fallback = string.IsNullOrWhiteSpace(parentId)
                ? $"/api/files/me?{query}"
                : $"/api/files/{Uri.EscapeDataString(parentId!)}/children?{query}";
            return await GetFileListFlexibleAsync(fallback, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<List<SnCloudFile>> GetIndexedDriveFilesAsync(
        string? folderId = null,
        int offset = 0,
        int take = 40,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 40 : take;
        offset = Math.Max(0, offset);
        var query = $"offset={offset}&take={take}&order=name&orderDesc=false&recycled=false";
        var primary = string.IsNullOrWhiteSpace(folderId)
            ? $"/drive/files/root/children?{query}"
            : $"/drive/files/{Uri.EscapeDataString(folderId.Trim())}/children?{query}";
        try
        {
            return await GetFileListFlexibleAsync(primary, cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException)
        {
            var fallback = string.IsNullOrWhiteSpace(folderId)
                ? $"/api/files/root/children?{query}"
                : $"/api/files/{Uri.EscapeDataString(folderId!.Trim())}/children?{query}";
            return await GetFileListFlexibleAsync(fallback, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<SnCloudFile> GetCloudFileInfoAsync(
        string fileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);
        var escaped = Uri.EscapeDataString(fileId.Trim());
        try
        {
            return await GetAsync<SnCloudFile>($"/drive/files/{escaped}", cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException)
        {
            return await GetAsync<SnCloudFile>($"/api/files/{escaped}", cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<SnCloudFile> CreateFolderAsync(string name, string? parentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var request = new CreateFolderRequest
        {
            Name = name.Trim(),
            ParentId = string.IsNullOrWhiteSpace(parentId) ? null : parentId,
        };

        try
        {
            return await PostAsync<CreateFolderRequest, SnCloudFile>("/drive/folders", request, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            return await PostAsync<CreateFolderRequest, SnCloudFile>("/folders", request, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public Task<SnCloudFile> RenameFileAsync(string fileId, string newName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        var body = new RenameFileRequest { Name = newName.Trim() };
        var path = $"/drive/files/{Uri.EscapeDataString(fileId)}";
        return PatchAsync<RenameFileRequest, SnCloudFile>(path, body, cancellationToken);
    }

    public Task RecycleFilesAsync(IEnumerable<string> fileIds, CancellationToken cancellationToken = default)
    {
        var ids = NormalizeFileIds(fileIds);
        var body = new FileBatchIdsRequest { FileIds = ids };
        return PostWithDriveFallbackAsync("/drive/files/recycle/batch", "/api/files/recycle/batch", body, cancellationToken);
    }

    public Task RestoreFilesAsync(IEnumerable<string> fileIds, CancellationToken cancellationToken = default)
    {
        var ids = NormalizeFileIds(fileIds);
        var body = new FileBatchIdsRequest { FileIds = ids };
        return PostWithDriveFallbackAsync("/drive/files/restore/batch", "/api/files/restore/batch", body, cancellationToken);
    }

    public Task DeleteFilesPermanentlyAsync(IEnumerable<string> fileIds, CancellationToken cancellationToken = default)
    {
        var ids = NormalizeFileIds(fileIds);
        var body = new FileBatchIdsRequest { FileIds = ids };
        return PostWithDriveFallbackAsync("/drive/files/delete/batch", "/api/files/delete/batch", body, cancellationToken);
    }

    public Task MoveFilesAsync(
        IEnumerable<string> fileIds,
        string? parentId,
        bool? indexed = null,
        CancellationToken cancellationToken = default)
    {
        var ids = NormalizeFileIds(fileIds);
        var body = new MoveFilesRequest
        {
            FileIds = ids,
            ParentId = string.IsNullOrWhiteSpace(parentId) ? null : parentId,
            Indexed = indexed,
        };
        return PostWithDriveFallbackAsync("/drive/files/move/batch", "/api/files/move/batch", body, cancellationToken);
    }

    public async Task<SnCloudFile> UploadFileDirectAsync(
        Stream content,
        string fileName,
        string contentType,
        long fileSize,
        string? parentId,
        IProgress<double>? progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        contentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;
        progress?.Report(0);

        // Only non-seekable input is buffered (once). Seekable streams are re-read per
        // retry attempt — previously the payload was copied 3-4x its size into memory.
        await using var ownedBuffer = content.CanSeek ? null : new MemoryStream();
        if (ownedBuffer is not null)
        {
            await content.CopyToAsync(ownedBuffer, cancellationToken).ConfigureAwait(false);
            content = ownedBuffer;
        }

        content.Position = 0;
        if (fileSize <= 0)
        {
            fileSize = content.Length;
        }

        MultipartFormDataContent BuildMultipart()
            => BuildDirectUploadContent(content, fileSize, fileName, contentType, parentId, progress);

        try
        {
            return await SendAsync<SnCloudFile>(HttpMethod.Post, "/drive/files/upload/direct", BuildMultipart, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            return await SendAsync<SnCloudFile>(HttpMethod.Post, "/api/files/upload/direct", BuildMultipart, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<SnCloudFile> UploadFileChunkedAsync(
        Stream content,
        string fileName,
        string contentType,
        long fileSize,
        string? parentId,
        IProgress<double>? progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        contentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;

        // Only non-seekable input is buffered (once). Hashing and chunking run
        // incrementally over the stream instead of holding the whole file + copies.
        await using var ownedBuffer = content.CanSeek ? null : new MemoryStream();
        if (ownedBuffer is not null)
        {
            await content.CopyToAsync(ownedBuffer, cancellationToken).ConfigureAwait(false);
            content = ownedBuffer;
        }

        content.Position = 0;
        if (fileSize <= 0)
        {
            fileSize = content.Length;
        }

        progress?.Report(0.02);
        var hash = Convert.ToHexString(
                await System.Security.Cryptography.SHA256
                    .HashDataAsync(content, cancellationToken)
                    .ConfigureAwait(false))
            .ToLowerInvariant();
        content.Position = 0;

        const long defaultChunk = 5 * 1024 * 1024;
        var createBody = new CreateUploadTaskRequest
        {
            Hash = hash,
            FileName = fileName,
            FileSize = fileSize,
            ContentType = contentType,
            ChunkSize = defaultChunk,
            ParentId = string.IsNullOrWhiteSpace(parentId) ? null : parentId,
            Index = true,
        };

        CreateUploadTaskResponse task;
        var useApiPrefix = _preferApiUploadPrefix;
        try
        {
            task = await PostAsync<CreateUploadTaskRequest, CreateUploadTaskResponse>(
                    useApiPrefix ? "/api/files/upload/create" : "/drive/files/upload/create",
                    createBody,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            useApiPrefix = !useApiPrefix;
            try
            {
                task = await PostAsync<CreateUploadTaskRequest, CreateUploadTaskResponse>(
                        useApiPrefix ? "/api/files/upload/create" : "/drive/files/upload/create",
                        createBody,
                        cancellationToken)
                    .ConfigureAwait(false);
                _preferApiUploadPrefix = useApiPrefix;
            }
            catch (SolarApiException fallbackEx) when (fallbackEx.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                // Gateway may not expose chunked create — fall back to direct.
                return await UploadFileDirectAsync(content, fileName, contentType, fileSize, parentId, progress, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        // Instant dedupe hit: server returned existing CloudFile-shaped payload.
        if (task.IsExistingFile || (string.IsNullOrWhiteSpace(task.TaskId) && !string.IsNullOrWhiteSpace(task.Id)))
        {
            progress?.Report(1);
            try
            {
                return await GetAsync<SnCloudFile>(
                        $"/drive/files/{Uri.EscapeDataString(task.Id!)}",
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                return new SnCloudFile
                {
                    Id = task.Id,
                    Name = task.Name ?? fileName,
                    Size = fileSize,
                    MimeType = contentType,
                };
            }
        }

        if (string.IsNullOrWhiteSpace(task.TaskId))
        {
            // Ambiguous response — try deserialize as SnCloudFile via re-post complete path or direct.
            return await UploadFileDirectAsync(content, fileName, contentType, fileSize, parentId, progress, cancellationToken)
                .ConfigureAwait(false);
        }

        var chunkSize = task.ChunkSize > 0 ? task.ChunkSize : defaultChunk;
        var chunksCount = task.ChunksCount > 0
            ? task.ChunksCount
            : (int)Math.Ceiling(fileSize / (double)chunkSize);

        // One chunk-sized staging buffer, reused — not the whole file + per-chunk copies.
        var staging = new byte[(int)Math.Min(chunkSize, fileSize)];
        for (var i = 0; i < chunksCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var offset = (long)i * chunkSize;
            if (offset >= fileSize)
            {
                break;
            }

            var length = (int)Math.Min(chunkSize, fileSize - offset);
            await content.ReadExactlyAsync(staging.AsMemory(0, length), cancellationToken).ConfigureAwait(false);

            await UploadChunkAsync(task.TaskId!, i, staging, length, cancellationToken).ConfigureAwait(false);
            // Progress: 5% create + 90% chunks + 5% complete
            progress?.Report(0.05 + 0.90 * ((i + 1) / (double)chunksCount));
        }

        progress?.Report(0.96);
        var completePrimary = _preferApiUploadPrefix
            ? $"/api/files/upload/complete/{Uri.EscapeDataString(task.TaskId)}"
            : $"/drive/files/upload/complete/{Uri.EscapeDataString(task.TaskId)}";
        var completeFallback = _preferApiUploadPrefix
            ? $"/drive/files/upload/complete/{Uri.EscapeDataString(task.TaskId)}"
            : $"/api/files/upload/complete/{Uri.EscapeDataString(task.TaskId)}";
        try
        {
            return await PostAsync<SnCloudFile>(completePrimary, cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            _preferApiUploadPrefix = !_preferApiUploadPrefix;
            return await PostAsync<SnCloudFile>(completeFallback, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task UploadChunkAsync(string taskId, int chunkIndex, byte[] buffer, int length, CancellationToken cancellationToken)
    {
        MultipartFormDataContent BuildMultipart()
        {
            var multipart = new MultipartFormDataContent();
            var part = new ByteArrayContent(buffer, 0, length);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            multipart.Add(part, "chunk", $"chunk_{chunkIndex}");
            return multipart;
        }

        var escapedTaskId = Uri.EscapeDataString(taskId);
        var useApi = _preferApiUploadPrefix;
        var primaryPath = useApi
            ? $"/api/files/upload/chunk/{escapedTaskId}/{chunkIndex}"
            : $"/drive/files/upload/chunk/{escapedTaskId}/{chunkIndex}";
        try
        {
            using var response = await SendCoreAsync(HttpMethod.Post, primaryPath, BuildMultipart, allowRefresh: true, cancellationToken)
                .ConfigureAwait(false);
            await EnsureSuccessAsync(response).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            useApi = !useApi;
            var fallbackPath = useApi
                ? $"/api/files/upload/chunk/{escapedTaskId}/{chunkIndex}"
                : $"/drive/files/upload/chunk/{escapedTaskId}/{chunkIndex}";
            using var response = await SendCoreAsync(HttpMethod.Post, fallbackPath, BuildMultipart, allowRefresh: true, cancellationToken)
                .ConfigureAwait(false);
            await EnsureSuccessAsync(response).ConfigureAwait(false);
            _preferApiUploadPrefix = useApi;
        }
    }

    private async Task PostWithDriveFallbackAsync<TBody>(
        string drivePath,
        string apiPath,
        TBody body,
        CancellationToken cancellationToken)
    {
        try
        {
            await PostAsync(drivePath, body, cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            await PostAsync(apiPath, body, cancellationToken).ConfigureAwait(false);
        }
    }

    private static List<string> NormalizeFileIds(IEnumerable<string> fileIds)
    {
        var ids = fileIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
        {
            throw new ArgumentException("At least one file id is required.", nameof(fileIds));
        }

        return ids;
    }

    public async Task DownloadToStreamAsync(
        string url,
        Stream destination,
        IProgress<double>? progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentNullException.ThrowIfNull(destination);

        var sessionVersion = _session.Version;
        var client = _httpClientFactory.CreateClient(HttpClientName);
        using var initialRequest = HttpClientTransportDefaults.CreateRequest(client, HttpMethod.Get, url);
        var target = initialRequest.RequestUri!.IsAbsoluteUri
            ? initialRequest.RequestUri
            : new Uri(client.BaseAddress!, initialRequest.RequestUri);
        var isTrusted = TrustedMediaOrigin.IsTrusted(target.AbsoluteUri);
        if (isTrusted)
        {
            await AttachBearerAsync(initialRequest, cancellationToken).ConfigureAwait(false);
        }

        var response = await client
            .SendAsync(initialRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            if (isTrusted && response.StatusCode == HttpStatusCode.Unauthorized)
            {
                var rejectedToken = initialRequest.Headers.Authorization?.Parameter;
                response.Dispose();
                var refreshed = await TryRefreshAccessTokenAsync(rejectedToken, sessionVersion, cancellationToken).ConfigureAwait(false);
                if (!refreshed)
                {
                    throw new SolarApiException("未授权，且刷新 token 失败。", HttpStatusCode.Unauthorized);
                }

                using var retryRequest = HttpClientTransportDefaults.CreateRequest(client, HttpMethod.Get, url);
                await AttachBearerAsync(retryRequest, cancellationToken).ConfigureAwait(false);
                response = await client
                    .SendAsync(retryRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
            }

            await EnsureSuccessAsync(response).ConfigureAwait(false);

            var total = response.Content.Headers.ContentLength ?? -1;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

            var buffer = ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                long readTotal = 0;
                long lastReportTick = 0;
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, 81920), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    readTotal += read;
                    if (total > 0 && progress is not null)
                    {
                        var now = Environment.TickCount64;
                        if (lastReportTick == 0 || now - lastReportTick >= 50 || readTotal >= total)
                        {
                            lastReportTick = now;
                            progress.Report(Math.Clamp((double)readTotal / total, 0, 1));
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        finally
        {
            response.Dispose();
        }

        progress?.Report(1);
    }

    private static MultipartFormDataContent BuildVoiceMessageContent(
        Stream body,
        long fileSize,
        string fileName,
        string contentType,
        int durationMs,
        string? nonce)
    {
        body.Position = 0;
        var multipart = new MultipartFormDataContent();
        var voiceStream = new ProgressStream(body, fileSize, progress: null, leaveOpen: true);
        var fileContent = new StreamContent(voiceStream, 65536);
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        multipart.Add(fileContent, "File", fileName);
        multipart.Add(new StringContent(durationMs.ToString(CultureInfo.InvariantCulture)), "DurationMs");
        if (!string.IsNullOrWhiteSpace(nonce))
        {
            multipart.Add(new StringContent(nonce), "Nonce");
        }

        return multipart;
    }

    private static MultipartFormDataContent BuildDirectUploadContent(
        Stream body,
        long fileSize,
        string fileName,
        string contentType,
        string? parentId,
        IProgress<double>? progress)
    {
        if (body.CanSeek)
        {
            body.Position = 0;
        }

        var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(fileName), "file_name");
        multipart.Add(new StringContent(contentType), "content_type");
        multipart.Add(new StringContent(fileSize.ToString(CultureInfo.InvariantCulture)), "file_size");
        multipart.Add(new StringContent("true"), "index");
        if (!string.IsNullOrWhiteSpace(parentId))
        {
            multipart.Add(new StringContent(parentId), "parent_id");
        }

        // leaveOpen: caller owns the stream; it is re-read from position 0 on retry.
        var progressStream = new ProgressStream(body, fileSize, progress, leaveOpen: true);
        var fileContent = new StreamContent(progressStream, 65536);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        multipart.Add(fileContent, "file", fileName);
        return multipart;
    }

    private async Task<List<SnCloudFile>> GetFileListFlexibleAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await GetListAsync<SnCloudFile>(path, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new SolarApiException("Unexpected file list response shape.", HttpStatusCode.OK, null, ex);
        }
    }

    public async Task<SnWallet?> GetWalletAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var json = await GetStringAsync("/stargate/wallets", cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            return JsonSerializer.Deserialize<SnWallet>(json, JsonDefaults.Options);
        }
        catch (SolarApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<List<SnWallet>> GetWalletsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnWallet>("/stargate/wallets/all", cancellationToken).ConfigureAwait(false);
    }

    public Task<SnWallet> GetWalletByIdAsync(Guid walletId, CancellationToken cancellationToken = default)
        => GetAsync<SnWallet>($"/stargate/wallets/{walletId:D}", cancellationToken);

    public Task<SnWallet> CreateWalletAsync(
        CreateWalletRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<CreateWalletRequest, SnWallet>("/stargate/wallets", request, cancellationToken);
    }

    public Task SetDefaultWalletAsync(Guid walletId, CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/wallets/{walletId:D}/default", cancellationToken);

    public Task<SnWallet> SetWalletPublicIdEnabledAsync(
        Guid walletId,
        bool enabled,
        CancellationToken cancellationToken = default)
        => PostAsync<SnWallet>(
            $"/stargate/wallets/{walletId:D}/public-id/{(enabled ? "enable" : "disable")}",
            cancellationToken);

    public Task<WalletPinStatusResponse> GetWalletPinStatusAsync(CancellationToken cancellationToken = default)
        => GetAsync<WalletPinStatusResponse>("/stargate/accounts/me/pin-status", cancellationToken);

    public Task<SnWalletStats> GetWalletStatsAsync(
        Guid walletId,
        string currency,
        int period = 30,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        period = Math.Clamp(period, 1, 366);
        var path = $"/stargate/wallets/stats?period={period}&wallets={walletId:D}&currencies={Uri.EscapeDataString(currency.Trim())}";
        return GetAsync<SnWalletStats>(path, cancellationToken);
    }

    public async Task<List<SnWalletExchangeOption>> GetWalletExchangeOptionsAsync(
        CancellationToken cancellationToken = default)
        => await GetListAsync<SnWalletExchangeOption>("/stargate/wallets/exchange", cancellationToken).ConfigureAwait(false);

    public Task<SnWalletExchangeResponse> ExchangeWalletCurrencyAsync(
        WalletExchangeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<WalletExchangeRequest, SnWalletExchangeResponse>(
            "/stargate/wallets/exchange",
            request,
            cancellationToken);
    }

    public Task<WalletTransferRequestData> CreateWalletTransferRequestAsync(
        CreateWalletTransferRequestBody request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<CreateWalletTransferRequestBody, WalletTransferRequestData>(
            "/stargate/wallets/transfer/requests",
            request,
            cancellationToken);
    }

    public Task<WalletTransferRequestData> GetWalletTransferRequestAsync(
        Guid requestId,
        CancellationToken cancellationToken = default)
        => GetAsync<WalletTransferRequestData>(
            $"/stargate/wallets/transfer/requests/{requestId:D}",
            cancellationToken);

    public async Task<List<SnWalletTransaction>> GetTransactionsAsync(
        Guid walletId,
        int offset,
        int take,
        string? direction = null,
        string? type = null,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        var path = $"/stargate/wallets/transactions?wallet={walletId:D}&offset={offset}&take={take}";
        if (!string.IsNullOrWhiteSpace(direction))
        {
            path += $"&direction={Uri.EscapeDataString(direction.Trim())}";
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            path += $"&type={Uri.EscapeDataString(type.Trim())}";
        }

        return await GetListAsync<SnWalletTransaction>(path, cancellationToken).ConfigureAwait(false);
    }

    public Task<SnWalletTransaction> TransferWalletAsync(
        WalletTransferRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<WalletTransferRequest, SnWalletTransaction>(
            "/stargate/wallets/transfer",
            request,
            cancellationToken);
    }

    public Task<SnWalletTransaction> GetWalletTransactionAsync(
        Guid transactionId,
        CancellationToken cancellationToken = default)
        => GetAsync<SnWalletTransaction>(
            $"/stargate/wallets/transactions/{transactionId:D}",
            cancellationToken);

    public Task<SnWalletTransaction> ConfirmWalletTransactionAsync(
        Guid transactionId,
        CancellationToken cancellationToken = default)
        => PostAsync<SnWalletTransaction>(
            $"/stargate/wallets/transactions/{transactionId:D}/confirm",
            cancellationToken);

    public Task<SnWalletTransaction> RejectWalletTransactionAsync(
        Guid transactionId,
        CancellationToken cancellationToken = default)
        => PostAsync<SnWalletTransaction>(
            $"/stargate/wallets/transactions/{transactionId:D}/reject",
            cancellationToken);

    public async Task<List<SnWalletFund>> GetWalletFundsAsync(
        int offset = 0,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        return await GetListAsync<SnWalletFund>(
            $"/stargate/wallets/funds?offset={offset}&take={take}",
            cancellationToken).ConfigureAwait(false);
    }

    public Task<SnWalletFund> GetWalletFundAsync(Guid fundId, CancellationToken cancellationToken = default)
        => GetAsync<SnWalletFund>($"/stargate/wallets/funds/{fundId:D}", cancellationToken);

    public async Task<SnWalletFund> CreateWalletFundAsync(
        CreateWalletFundRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var version = _session.Version;
        using var response = await SendCoreAsync(
                HttpMethod.Post,
                "/stargate/wallets/funds",
                CreateJsonContentFactory(request),
                allowRefresh: true,
                cancellationToken,
                requestHeaders: (KeyValuePair<string, string>[])[new KeyValuePair<string, string>("X-Noop", "true")])
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        var result = await ReadResponseAsync<SnWalletFund>(response, cancellationToken).ConfigureAwait(false);
        _session.ThrowIfChanged(version);
        return result;
    }

    public Task<SnWalletOrder> CreateWalletFundOrderAsync(Guid fundId, CancellationToken cancellationToken = default)
        => PostAsync<SnWalletOrder>($"/stargate/wallets/funds/{fundId:D}/order", cancellationToken);

    public Task ReceiveWalletFundAsync(Guid fundId, CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/wallets/funds/{fundId:D}/receive", cancellationToken);

    public Task<SnWalletTransaction> ContributeWalletFundAsync(
        Guid fundId,
        decimal amount,
        CancellationToken cancellationToken = default)
        => PostAsync<WalletFundContributeRequest, SnWalletTransaction>(
            $"/stargate/wallets/funds/{fundId:D}/contribute",
            new WalletFundContributeRequest { Amount = amount },
            cancellationToken);

    public async Task<List<SnWalletFundRecipient>> GetWalletFundContributorsAsync(
        Guid fundId,
        CancellationToken cancellationToken = default)
        => await GetListAsync<SnWalletFundRecipient>(
            $"/stargate/wallets/funds/{fundId:D}/contributors",
            cancellationToken).ConfigureAwait(false);

    public async Task<List<SnWalletFundRecipient>> GetWalletFundRecipientsAsync(
        int offset = 0,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        return await GetListAsync<SnWalletFundRecipient>(
            $"/stargate/wallets/funds/recipients?offset={offset}&take={take}",
            cancellationToken).ConfigureAwait(false);
    }

    public Task DeleteWalletFundAsync(Guid fundId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/stargate/wallets/funds/{fundId:D}", cancellationToken);

    public async Task<List<SnWalletOrder>> GetMyWalletOrdersAsync(
        int offset = 0,
        int take = 20,
        string? status = null,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        var path = $"/stargate/orders/mine?offset={offset}&take={take}";
        if (!string.IsNullOrWhiteSpace(status))
        {
            path += $"&status={Uri.EscapeDataString(status.Trim())}";
        }

        return await GetListAsync<SnWalletOrder>(path, cancellationToken).ConfigureAwait(false);
    }

    public Task<SnWalletOrder> GetMyWalletOrderAsync(Guid orderId, CancellationToken cancellationToken = default)
        => GetAsync<SnWalletOrder>($"/stargate/orders/mine/{orderId:D}", cancellationToken);

    public Task<SnWalletOrder> PayWalletOrderAsync(
        Guid orderId,
        PayWalletOrderRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<PayWalletOrderRequest, SnWalletOrder>(
            $"/stargate/orders/{orderId:D}/pay",
            request,
            cancellationToken);
    }

    public async Task<List<SnWalletInvoice>> GetMyWalletInvoicesAsync(
        int offset = 0,
        int take = 20,
        string? status = null,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        var path = $"/stargate/invoices/mine?offset={offset}&take={take}";
        if (!string.IsNullOrWhiteSpace(status))
        {
            path += $"&status={Uri.EscapeDataString(status.Trim())}";
        }

        return await GetListAsync<SnWalletInvoice>(path, cancellationToken).ConfigureAwait(false);
    }

    public Task<SnWalletInvoice> GetMyWalletInvoiceAsync(Guid invoiceId, CancellationToken cancellationToken = default)
        => GetAsync<SnWalletInvoice>($"/stargate/invoices/mine/{invoiceId:D}", cancellationToken);

    public Task<SnWalletInvoice> PayMyWalletInvoiceAsync(Guid invoiceId, CancellationToken cancellationToken = default)
        => PostAsync<SnWalletInvoice>($"/stargate/invoices/mine/{invoiceId:D}/pay", cancellationToken);

    public Task ClaimWalletFundAsync(
        Guid fundId,
        CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/wallets/funds/{fundId:D}/receive", cancellationToken);

    public Task<SnStellarSubscriptionGroup> GetStellarSubscriptionGroupAsync(
        CancellationToken cancellationToken = default)
        => GetAsync<SnStellarSubscriptionGroup>(
            "/stargate/subscriptions/groups/solian.stellar",
            cancellationToken);

    public Task<SnStellarSubscription> CancelStellarSubscriptionAsync(
        string identifier,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        return PostAsync<SnStellarSubscription>(
            $"/stargate/subscriptions/{Uri.EscapeDataString(identifier.Trim())}/cancel",
            cancellationToken);
    }

    // —— Sphere / Feed ——

    public async Task<List<SnPost>> GetPostsAsync(
        int offset,
        int take,
        CancellationToken cancellationToken = default,
        string? tag = null,
        string? category = null,
        string? pub = null,
        string? query = null)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        var qs = new List<string> { $"offset={offset}", $"take={take}" };
        if (!string.IsNullOrWhiteSpace(tag))
        {
            qs.Add($"tags={Uri.EscapeDataString(tag.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(category))
        {
            qs.Add($"categories={Uri.EscapeDataString(category.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(pub))
        {
            qs.Add($"pub={Uri.EscapeDataString(pub.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            qs.Add($"query={Uri.EscapeDataString(query.Trim())}");
        }

        var path = $"/sphere/posts?{string.Join('&', qs)}";
        return await GetListAsync<SnPost>(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SnPostSubscription?> GetPostSubscriptionAsync(
        Guid postId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SnPostSubscription>(
                $"/sphere/posts/{postId:D}/subscription",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<List<SnPost>> GetHomeTimelineAsync(
        int offset = 0,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        // Live gateway (2026):
        // - /sphere/timeline returns { items: [ { type: "posts.new", data: SnPost } ] }
        // - /sphere/timeline/home and /me are often 404 on api.solian.app
        // - /sphere/posts is the reliable public list (offset/take)
        // Prefer public posts first so the feed is never empty due to event-shape quirks;
        // still merge timeline events when public returns nothing (e.g. filtered home).
        take = take <= 0 ? 40 : take;
        offset = Math.Max(0, offset);

        static bool CanFallbackFeedRoute(SolarApiException ex)
            => ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.BadRequest;

        try
        {
            var publicPosts = await GetPostsAsync(offset, take, cancellationToken).ConfigureAwait(false);
            if (publicPosts.Count > 0)
            {
                return publicPosts;
            }
        }
        catch (SolarApiException ex) when (CanFallbackFeedRoute(ex))
        {
            // try timeline paths below
        }

        foreach (var path in new[]
                 {
                     $"/sphere/timeline/home?offset={offset}&take={take}",
                     $"/sphere/timeline/me?offset={offset}&take={take}",
                 })
        {
            try
            {
                var list = await GetListAsync<SnPost>(path, cancellationToken).ConfigureAwait(false);
                if (list.Count > 0)
                {
                    return list;
                }
            }
            catch (SolarApiException ex) when (CanFallbackFeedRoute(ex))
            {
                // try next
            }
        }

        // Event feed: GET /sphere/timeline?take=
        try
        {
            var qs = new List<string> { $"take={take}" };
            if (offset > 0)
            {
                qs.Add($"offset={offset}");
            }

            var pageJson = await GetStringAsync(
                $"/sphere/timeline?{string.Join('&', qs)}",
                cancellationToken).ConfigureAwait(false);
            var page = JsonSerializer.Deserialize<SnTimelinePage>(pageJson, JsonDefaults.Options);
            var fromEvents = TimelinePostExtractor.ExtractPosts(page);
            if (fromEvents.Count > 0)
            {
                return fromEvents;
            }

            var bare = JsonListParser.ParseList<SnPost>(pageJson);
            if (bare.Count > 0)
            {
                return bare;
            }
        }
        catch (SolarApiException ex) when (CanFallbackFeedRoute(ex))
        {
            // fall through
        }

        return [];
    }

    public async Task<SnTimelinePage> GetTimelineAsync(
        string? cursor = null,
        int take = 20,
        string? mode = null,
        string? filter = null,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 40 : take;
        var qs = new List<string> { $"take={take}" };
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            qs.Add($"cursor={Uri.EscapeDataString(cursor)}");
        }

        if (!string.IsNullOrWhiteSpace(mode))
        {
            qs.Add($"mode={Uri.EscapeDataString(mode)}");
        }

        if (!string.IsNullOrWhiteSpace(filter))
        {
            qs.Add($"filter={Uri.EscapeDataString(filter)}");
        }

        var path = $"/sphere/timeline?{string.Join('&', qs)}";
        var json = await GetStringAsync(path, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<SnTimelinePage>(json, JsonDefaults.Options)
               ?? new SnTimelinePage();
    }

    public Task<SnPost> GetPostAsync(Guid postId, CancellationToken cancellationToken = default)
        => GetAsync<SnPost>($"/sphere/posts/{postId:D}", cancellationToken);

    public async Task<List<SnPost>> GetPostRepliesAsync(
        Guid postId,
        int offset,
        int take,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        var path = $"/sphere/posts/{postId:D}/replies?offset={offset}&take={take}";
        return await GetListAsync<SnPost>(path, cancellationToken).ConfigureAwait(false);
    }

    public Task<PostThreadResponse> GetPostThreadAsync(Guid postId, CancellationToken cancellationToken = default)
        => GetAsync<PostThreadResponse>($"/sphere/posts/{postId:D}/thread?ancestors=true&take=20", cancellationToken);

    public Task<SnPost> CreatePostAsync(CreatePostRequest request, string? pub = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var path = "/sphere/posts";
        if (!string.IsNullOrWhiteSpace(pub))
        {
            path += $"?pub={Uri.EscapeDataString(pub)}";
        }

        return PostAsync<CreatePostRequest, SnPost>(path, request, cancellationToken);
    }

    public async Task<SnPostReaction?> ReactToPostAsync(
        Guid postId,
        PostReactionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Symbol))
        {
            throw new ArgumentException("Reaction symbol is required.", nameof(request));
        }

        // Toggle: add returns 200 + body; remove returns 204 No Content.
        using var response = await SendCoreAsync(
                HttpMethod.Post,
                $"/sphere/posts/{postId:D}/reactions",
                JsonContent.Create(request, options: JsonDefaults.Options),
                allowRefresh: true,
                cancellationToken)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response).ConfigureAwait(false);

        if (response.StatusCode is System.Net.HttpStatusCode.NoContent
            or System.Net.HttpStatusCode.ResetContent)
        {
            return null;
        }

        // Some gateways may return empty 200 on remove.
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text) || text is "null" or "{}")
        {
            return null;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<SnPostReaction>(text, JsonDefaults.Options);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new SolarApiException("Failed to deserialize reaction response.", response.StatusCode, text, ex);
        }
    }

    public async Task<List<SnPostReaction>> GetPostReactionsAsync(
        Guid postId,
        int offset,
        int take,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        var path = $"/sphere/posts/{postId:D}/reactions?offset={offset}&take={take}";
        return await GetListAsync<SnPostReaction>(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task BoostPostAsync(Guid postId, string? content = null, CancellationToken cancellationToken = default)
    {
        // Body is optional; avoid failing on response shape (SnBoost / Instant variance).
        var body = new BoostRequest { Content = content };
        using var response = await SendCoreAsync(
                HttpMethod.Post,
                $"/sphere/posts/{postId:D}/boost",
                JsonContent.Create(body, options: JsonDefaults.Options),
                allowRefresh: true,
                cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
    }

    public Task UnboostPostAsync(Guid postId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/sphere/posts/{postId:D}/boost", cancellationToken);

    public Task<SnPostBookmark> BookmarkPostAsync(Guid postId, CancellationToken cancellationToken = default)
        => PostAsync<SnPostBookmark>($"/sphere/posts/{postId:D}/bookmark", cancellationToken);

    public Task UnbookmarkPostAsync(Guid postId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/sphere/posts/{postId:D}/bookmark", cancellationToken);

    public async Task<SnPostBookmark?> GetPostBookmarkAsync(Guid postId, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SnPostBookmark>($"/sphere/posts/{postId:D}/bookmark", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<List<SnPublisher>> GetAccountPublishersAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var path = $"/sphere/publishers/of/{accountId:D}";
        return await GetListAsync<SnPublisher>(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnPublisher>> GetMyPublishersAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnPublisher>("/sphere/publishers", cancellationToken).ConfigureAwait(false);
    }

    public Task<SnPublisher> GetPublisherAsync(string name, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Publisher name is required.", nameof(name));
        }

        return GetAsync<SnPublisher>(
            $"/sphere/publishers/{Uri.EscapeDataString(name.Trim().TrimStart('@'))}",
            cancellationToken);
    }

    public async Task<List<SnPublisher>> SearchPublishersAsync(
        string query,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        take = take <= 0 ? 20 : Math.Min(take, 50);
        var path =
            $"/sphere/publishers/search?query={Uri.EscapeDataString(query.Trim())}&take={take}";
        return await GetListAsync<SnPublisher>(path, cancellationToken).ConfigureAwait(false);
    }

    public Task<SnPublisher> CreateIndividualPublisherAsync(
        PublisherRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<PublisherRequest, SnPublisher>("/sphere/publishers/individual", request, cancellationToken);
    }

    public Task<SnPublisher> UpdatePublisherAsync(
        string name,
        PublisherRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PatchAsync<PublisherRequest, SnPublisher>(
            $"/sphere/publishers/{Uri.EscapeDataString(name.Trim())}",
            request,
            cancellationToken);
    }

    public Task DeletePublisherAsync(string name, CancellationToken cancellationToken = default)
        => DeleteAsync($"/sphere/publishers/{Uri.EscapeDataString(name.Trim())}", cancellationToken);

    public async Task<List<SnPublisherMember>> GetPublisherMembersAsync(
        string name,
        int offset = 0,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 50 : take;
        offset = Math.Max(0, offset);
        var path =
            $"/sphere/publishers/{Uri.EscapeDataString(name.Trim())}/members?offset={offset}&take={take}";
        return await GetListAsync<SnPublisherMember>(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SnPublisherMember?> GetMyPublisherMembershipAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SnPublisherMember>(
                $"/sphere/publishers/{Uri.EscapeDataString(name.Trim())}/members/me",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task RemovePublisherMemberAsync(string name, Guid memberId, CancellationToken cancellationToken = default)
        => DeleteAsync(
            $"/sphere/publishers/{Uri.EscapeDataString(name.Trim())}/members/{memberId:D}",
            cancellationToken);

    public Task LeavePublisherAsync(string name, CancellationToken cancellationToken = default)
        => DeleteAsync(
            $"/sphere/publishers/{Uri.EscapeDataString(name.Trim())}/members/me",
            cancellationToken);

    public Task UpdatePublisherMemberRoleAsync(
        string name,
        Guid memberId,
        PublisherMemberRole role,
        CancellationToken cancellationToken = default)
        => PatchAsync(
            $"/sphere/publishers/{Uri.EscapeDataString(name.Trim())}/members/{memberId:D}/role",
            (int)role,
            cancellationToken);

    public Task InvitePublisherMemberAsync(
        string name,
        PublisherMemberRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync(
            $"/sphere/publishers/invites/{Uri.EscapeDataString(name.Trim())}",
            request,
            cancellationToken);
    }

    public async Task<List<SnPublisherMember>> GetPublisherInvitesAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnPublisherMember>("/sphere/publishers/invites", cancellationToken).ConfigureAwait(false);
    }

    public Task AcceptPublisherInviteAsync(string name, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/publishers/invites/{Uri.EscapeDataString(name.Trim())}/accept", cancellationToken);

    public Task DeclinePublisherInviteAsync(string name, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/publishers/invites/{Uri.EscapeDataString(name.Trim())}/decline", cancellationToken);

    public async Task<PublisherStats?> GetPublisherStatsAsync(string name, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<PublisherStats>(
                $"/sphere/publishers/{Uri.EscapeDataString(name.Trim())}/stats",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<Dictionary<string, bool>> GetPublisherFeaturesAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var json = await GetStringAsync(
                $"/sphere/publishers/{Uri.EscapeDataString(name.Trim())}/features",
                cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            }

            return JsonSerializer.Deserialize<Dictionary<string, bool>>(json, JsonDefaults.Options)
                   ?? new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        }
        catch (SolarApiException)
        {
            return new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public Task<SnPublisherFeature> AddPublisherFeatureAsync(
        string name,
        PublisherFeatureRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<PublisherFeatureRequest, SnPublisherFeature>(
            $"/sphere/publishers/{Uri.EscapeDataString(name.Trim())}/features",
            request,
            cancellationToken);
    }

    public Task SubscribePublisherAsync(string name, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/publishers/{Uri.EscapeDataString(name.Trim())}/subscribe", cancellationToken);

    public Task UnsubscribePublisherAsync(string name, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/publishers/{Uri.EscapeDataString(name.Trim())}/unsubscribe", cancellationToken);

    public async Task<SnPublisherSubscription?> GetPublisherSubscriptionAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SnPublisherSubscription>(
                $"/sphere/publishers/{Uri.EscapeDataString(name.Trim())}/subscription",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<List<SnPublisherSubscription>> GetMyPublisherSubscriptionsAsync(
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnPublisherSubscription>("/sphere/publishers/subscriptions", cancellationToken).ConfigureAwait(false);
    }

    public Task SubscribePostAsync(Guid postId, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/posts/{postId:D}/subscribe", cancellationToken);

    public Task UnsubscribePostAsync(Guid postId, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/posts/{postId:D}/unsubscribe", cancellationToken);

    public async Task<List<SnPostSubscription>> GetMyPostSubscriptionsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetListAsync<SnPostSubscription>("/sphere/posts/subscriptions", cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            // api.solian.app does not expose a global /sphere/posts/subscriptions list route
            // (it matches /sphere/posts/{id} and returns 404 Post not found).
            return [];
        }
    }

    public Task SubscribeTagAsync(string slug, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/posts/tags/{Uri.EscapeDataString(slug.Trim())}/subscribe", cancellationToken);

    public Task UnsubscribeTagAsync(string slug, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/posts/tags/{Uri.EscapeDataString(slug.Trim())}/unsubscribe", cancellationToken);

    public Task SubscribeCategoryAsync(string slug, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/posts/categories/{Uri.EscapeDataString(slug.Trim())}/subscribe", cancellationToken);

    public Task UnsubscribeCategoryAsync(string slug, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/posts/categories/{Uri.EscapeDataString(slug.Trim())}/unsubscribe", cancellationToken);

    public async Task<List<SnPost>> GetBookmarkedPostsAsync(
        int offset = 0,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        return await GetListAsync<SnPost>(
            $"/sphere/posts/bookmarks?offset={offset}&take={take}",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnPost>> GetDraftPostsAsync(
        int offset = 0,
        int take = 20,
        string? pub = null,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        var path = $"/sphere/posts/drafts?offset={offset}&take={take}";
        if (!string.IsNullOrWhiteSpace(pub))
        {
            path += $"&pub={Uri.EscapeDataString(pub.Trim())}";
        }

        return await GetListAsync<SnPost>(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnPost>> GetFeaturedPostsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnPost>("/sphere/posts/featured", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnPostTag>> GetPostTagsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnPostTag>("/sphere/posts/tags", cancellationToken).ConfigureAwait(false);
    }

    public async Task<SnPostTag?> GetPostTagAsync(string slug, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SnPostTag>(
                $"/sphere/posts/tags/{Uri.EscapeDataString(slug.Trim())}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<List<SnPostCategory>> GetPostCategoriesAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnPostCategory>("/sphere/posts/categories", cancellationToken).ConfigureAwait(false);
    }

    public async Task<SnPostCategory?> GetPostCategoryAsync(string slug, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SnPostCategory>(
                $"/sphere/posts/categories/{Uri.EscapeDataString(slug.Trim())}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<List<SnPostCollection>> GetPublisherCollectionsAsync(
        string publisherName,
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnPostCollection>(
            $"/sphere/publishers/{Uri.EscapeDataString(publisherName.Trim())}/collections",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<SnPostCollection?> GetPublisherCollectionAsync(
        string publisherName,
        string slug,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SnPostCollection>(
                $"/sphere/publishers/{Uri.EscapeDataString(publisherName.Trim())}/collections/{Uri.EscapeDataString(slug.Trim())}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<List<SnPost>> GetCollectionPostsAsync(
        string publisherName,
        string slug,
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnPost>(
            $"/sphere/publishers/{Uri.EscapeDataString(publisherName.Trim())}/collections/{Uri.EscapeDataString(slug.Trim())}/posts",
            cancellationToken).ConfigureAwait(false);
    }

    public Task SubscribeCollectionAsync(string publisherName, string slug, CancellationToken cancellationToken = default)
        => PostAsync(
            $"/sphere/publishers/{Uri.EscapeDataString(publisherName.Trim())}/collections/{Uri.EscapeDataString(slug.Trim())}/subscribe",
            cancellationToken);

    public Task UnsubscribeCollectionAsync(string publisherName, string slug, CancellationToken cancellationToken = default)
        => PostAsync(
            $"/sphere/publishers/{Uri.EscapeDataString(publisherName.Trim())}/collections/{Uri.EscapeDataString(slug.Trim())}/unsubscribe",
            cancellationToken);

    public async Task<List<StickerPackOwnership>> GetMyStickerPacksAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<StickerPackOwnership>("/sphere/stickers/me", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<StickerPack>> SearchStickerPacksAsync(
        string query,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        // GET /sphere/stickers returns StickerPack[] (with icon).
        // GET /sphere/stickers/search returns SnSticker[] (individual stickers) — different shape.
        take = take <= 0 ? 20 : take;
        var path = string.IsNullOrWhiteSpace(query)
            ? $"/sphere/stickers?take={take}"
            : $"/sphere/stickers?query={Uri.EscapeDataString(query.Trim())}&take={take}";
        return await GetListAsync<StickerPack>(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnSticker>> SearchStickersAsync(
        string query,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        var path = string.IsNullOrWhiteSpace(query)
            ? $"/sphere/stickers/search?take={take}"
            : $"/sphere/stickers/search?query={Uri.EscapeDataString(query.Trim())}&take={take}";
        return await GetListAsync<SnSticker>(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnSticker>> GetStickerPackContentAsync(Guid packId, CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnSticker>(
            $"/sphere/stickers/{packId:D}/content",
            cancellationToken).ConfigureAwait(false);
    }

    public Task OwnStickerPackAsync(Guid packId, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/stickers/{packId:D}/own", cancellationToken);

    public async Task<SnSticker?> LookupStickerAsync(string identifier, CancellationToken cancellationToken = default)
    {
        var key = MessageTextScanner.NormalizeStickerIdentifier(identifier);
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        try
        {
            return await GetAsync<SnSticker>(
                    $"/sphere/stickers/lookup/{Uri.EscapeDataString(key)}",
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SolarApiException)
        {
            return null;
        }
    }

    public async Task<List<SnStickerBatchLookupItem>> LookupStickersBatchAsync(
        IEnumerable<string> placeholders,
        CancellationToken cancellationToken = default)
    {
        // Sphere POST /sphere/stickers/lookup/batch expects normalized "prefix+slug" identifiers
        // WITHOUT surrounding ':' colons (sending ":prefix+slug:" returns sticker: null).
        var list = placeholders
            .Select(MessageTextScanner.NormalizeStickerIdentifier)
            .Where(static p => p.Length > 0 && p.Contains('+'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (list.Count == 0)
        {
            return [];
        }

        try
        {
            var batch = await PostListAsync<BatchStickerLookupRequest, SnStickerBatchLookupItem>(
                    "/sphere/stickers/lookup/batch",
                    new BatchStickerLookupRequest { Placeholders = list },
                    cancellationToken)
                .ConfigureAwait(false);

            var resolvedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var results = new List<SnStickerBatchLookupItem>(list.Count);
            foreach (var item in batch)
            {
                var normalized = MessageTextScanner.NormalizeStickerIdentifier(item.Placeholder);
                if (item.Sticker is not null)
                {
                    if (normalized.Length > 0)
                    {
                        resolvedKeys.Add(normalized);
                    }

                    results.Add(item);
                }
            }

            // Fall back to bounded parallel lookup only for keys missing or null in batch response.
            var missing = list.Where(k => !resolvedKeys.Contains(k)).ToList();
            if (missing.Count > 0)
            {
                results.AddRange(await LookupStickersParallelAsync(missing, cancellationToken).ConfigureAwait(false));
            }

            return results;
        }
        catch (SolarApiException)
        {
            // Fall back to bounded parallel lookups when batch is unavailable.
            return await LookupStickersParallelAsync(list, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<List<SnStickerBatchLookupItem>> LookupStickersParallelAsync(
        IReadOnlyList<string> keys,
        CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return [];
        }

        using var throttle = new SemaphoreSlim(4, 4);
        var tasks = keys.Select(async key =>
        {
            await throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var sticker = await LookupStickerAsync(key, cancellationToken).ConfigureAwait(false);
                return sticker is not null
                    ? new SnStickerBatchLookupItem { Placeholder = key, Sticker = sticker }
                    : null;
            }
            finally
            {
                throttle.Release();
            }
        });

        var items = await Task.WhenAll(tasks).ConfigureAwait(false);
        return items.Where(static i => i is not null).Cast<SnStickerBatchLookupItem>().ToList();
    }

    public async Task<List<SnPostAward>> GetPostAwardsAsync(
        Guid postId,
        int offset = 0,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        return await GetListAsync<SnPostAward>(
            $"/sphere/posts/{postId:D}/awards?offset={offset}&take={take}",
            cancellationToken).ConfigureAwait(false);
    }

    public Task<PostAwardResponse> AwardPostAsync(Guid postId, PostAwardRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<PostAwardRequest, PostAwardResponse>($"/sphere/posts/{postId:D}/awards", request, cancellationToken);
    }

    public Task<PostSponsorResponse> SponsorPostAsync(Guid postId, PostSponsorRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<PostSponsorRequest, PostSponsorResponse>($"/sphere/posts/{postId:D}/sponsor", request, cancellationToken);
    }

    // —— Passport / Social ——

    public Task<SnAccount> GetAccountByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Account name is required.", nameof(name));
        }

        return GetAsync<SnAccount>($"/stargate/accounts/{Uri.EscapeDataString(name.Trim())}", cancellationToken);
    }

    public async Task<List<SnAccountBadge>> GetAccountBadgesAsync(string name, CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAccountBadge>(
            $"/passport/accounts/{Uri.EscapeDataString(name.Trim())}/badges",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnAccountBoardItem>> GetAccountBoardAsync(string name, CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAccountBoardItem>(
            $"/stargate/accounts/{Uri.EscapeDataString(name.Trim())}/board",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<PublicAccountConnectionResponse>> GetAccountConnectionsAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<PublicAccountConnectionResponse>(
            $"/stargate/accounts/{Uri.EscapeDataString(name.Trim())}/connections",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<SnAccountStatus?> GetAccountStatusAsync(string name, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SnAccountStatus>(
                $"/passport/accounts/{Uri.EscapeDataString(name.Trim())}/statuses",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<List<SnAccountBadge>> GetMyBadgesAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAccountBadge>("/passport/accounts/me/badges", cancellationToken).ConfigureAwait(false);
    }

    public Task ActivateMyBadgeAsync(Guid badgeId, CancellationToken cancellationToken = default)
        => PostAsync($"/passport/accounts/me/badges/{badgeId:D}/active", cancellationToken);

    public async Task<List<SnAccountBoardItem>> GetMyBoardAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAccountBoardItem>("/stargate/accounts/me/board", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnActionLog>> GetMyActionsAsync(int offset = 0, int take = 20, CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        return await GetListAsync<SnActionLog>(
            $"/passport/accounts/me/actions?offset={offset}&take={take}",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnExperienceRecord>> GetMyLevelingAsync(int offset = 0, int take = 20, CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        return await GetListAsync<SnExperienceRecord>(
            $"/passport/accounts/me/leveling?offset={offset}&take={take}",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnSocialCreditRecord>> GetMyCreditsHistoryAsync(
        int offset = 0,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        return await GetListAsync<SnSocialCreditRecord>(
            $"/passport/accounts/me/credits/history?offset={offset}&take={take}",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<ProgressionAchievementState>> GetMyAchievementsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<ProgressionAchievementState>("/passport/accounts/me/progression/achievements", cancellationToken).ConfigureAwait(false);
    }

    public async Task<ProgressionAchievementStats?> GetMyAchievementStatsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<ProgressionAchievementStats>(
                "/passport/accounts/me/progression/achievements/stats",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<List<ProgressionQuestState>> GetMyQuestsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<ProgressionQuestState>("/passport/accounts/me/progression/quests", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnProgressRewardGrant>> GetMyProgressGrantsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnProgressRewardGrant>("/passport/accounts/me/progression/grants", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnAccountRelationship>> GetRelationshipsAsync(
        int offset = 0,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 50 : take;
        offset = Math.Max(0, offset);
        return await GetListAsync<SnAccountRelationship>(
            $"/stargate/relationships?offset={offset}&take={take}",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnAccountRelationship>> GetRelationshipRequestsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAccountRelationship>("/stargate/relationships/requests", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<FriendOverviewItem>> GetFriendsOverviewAsync(CancellationToken cancellationToken = default, bool includeOffline = false)
    {
        var path = includeOffline ? "/stargate/friends/overview?includeOffline=true" : "/stargate/friends/overview";
        return await GetListAsync<FriendOverviewItem>(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnAccount>> GetCloseFriendsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAccount>("/stargate/relationships/close-friends", cancellationToken).ConfigureAwait(false);
    }

    public async Task<SnAccountRelationship?> GetRelationshipAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SnAccountRelationship>(
                $"/stargate/relationships/{accountId:D}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<InspectRelationshipResponse?> InspectRelationshipAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<InspectRelationshipResponse>(
                $"/stargate/relationships/inspect/{accountId:D}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task<SnAccountRelationship> SendFriendRequestAsync(Guid accountId, CancellationToken cancellationToken = default)
        => PostAsync<SnAccountRelationship>($"/stargate/relationships/{accountId:D}/friends", cancellationToken);

    public Task CancelFriendRequestAsync(Guid accountId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/stargate/relationships/{accountId:D}/friends", cancellationToken);

    public Task<SnAccountRelationship> AcceptFriendRequestAsync(Guid accountId, CancellationToken cancellationToken = default)
        => PostAsync<SnAccountRelationship>($"/stargate/relationships/{accountId:D}/friends/accept", cancellationToken);

    public Task<SnAccountRelationship> DeclineFriendRequestAsync(Guid accountId, CancellationToken cancellationToken = default)
        => PostAsync<SnAccountRelationship>($"/stargate/relationships/{accountId:D}/friends/decline", cancellationToken);

    public Task BlockAccountAsync(
        Guid accountId,
        RelationshipActionRequest? request = null,
        CancellationToken cancellationToken = default)
        => PostAsync(
            $"/stargate/relationships/{accountId:D}/block",
            request ?? new RelationshipActionRequest(),
            cancellationToken);

    public Task UnblockAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/stargate/relationships/{accountId:D}/block", cancellationToken);

    public Task MuteAccountAsync(
        Guid accountId,
        RelationshipActionRequest? request = null,
        CancellationToken cancellationToken = default)
        => PostAsync(
            $"/stargate/relationships/{accountId:D}/mute",
            request ?? new RelationshipActionRequest(),
            cancellationToken);

    public Task UnmuteAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/stargate/relationships/{accountId:D}/mute", cancellationToken);

    public Task SetCloseFriendAsync(Guid accountId, bool isCloseFriend, CancellationToken cancellationToken = default)
        => isCloseFriend
            ? PostAsync($"/stargate/relationships/{accountId:D}/close-friend", cancellationToken)
            : DeleteAsync($"/stargate/relationships/{accountId:D}/close-friend", cancellationToken);

    public Task SetRelationshipAliasAsync(Guid accountId, string? alias, CancellationToken cancellationToken = default)
        => PatchAsync(
            $"/stargate/relationships/{accountId:D}/alias",
            new AliasRequest { Alias = alias },
            cancellationToken);

    public Task RemoveRelationshipAsync(Guid accountId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/stargate/relationships/{accountId:D}", cancellationToken);

    public async Task<List<SnRealm>> GetMyRealmsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnRealm>("/passport/realms", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnRealm>> GetPublicRealmsAsync(CancellationToken cancellationToken = default, int offset = 0, int take = 10)
    {
        return await GetListAsync<SnRealm>($"/passport/realms/public?offset={offset}&take={take}", cancellationToken).ConfigureAwait(false);
    }

    public Task<SnRealm> GetRealmAsync(string slug, CancellationToken cancellationToken = default)
        => GetAsync<SnRealm>($"/passport/realms/{Uri.EscapeDataString(slug.Trim())}", cancellationToken);

    public Task<SnRealm> CreateRealmAsync(RealmRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<RealmRequest, SnRealm>("/passport/realms", request, cancellationToken);
    }

    public async Task<List<SnRealmMember>> GetRealmMembersAsync(string slug, CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnRealmMember>(
            $"/passport/realms/{Uri.EscapeDataString(slug.Trim())}/members",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnRealmMember>> GetRealmInvitesAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnRealmMember>("/passport/realms/invites", cancellationToken).ConfigureAwait(false);
    }

    public Task InviteToRealmAsync(string slug, RealmMemberRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync(
            $"/passport/realms/invites/{Uri.EscapeDataString(slug.Trim())}",
            request,
            cancellationToken);
    }

    public Task AcceptRealmInviteAsync(string slug, CancellationToken cancellationToken = default)
        => PostAsync($"/passport/realms/invites/{Uri.EscapeDataString(slug.Trim())}/accept", cancellationToken);

    public Task DeclineRealmInviteAsync(string slug, CancellationToken cancellationToken = default)
        => PostAsync($"/passport/realms/invites/{Uri.EscapeDataString(slug.Trim())}/decline", cancellationToken);

    public Task LeaveRealmAsync(string slug, CancellationToken cancellationToken = default)
        => DeleteAsync($"/passport/realms/{Uri.EscapeDataString(slug.Trim())}/members/me", cancellationToken);

    public Task JoinRealmAsync(string slug, CancellationToken cancellationToken = default)
        => PostAsync($"/passport/realms/{Uri.EscapeDataString(slug.Trim())}/members/me", cancellationToken);

    public async Task<List<SnRealmRolePermission>> GetRealmRolePermissionsAsync(
        string slug,
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnRealmRolePermission>(
            $"/passport/realms/{Uri.EscapeDataString(slug.Trim())}/permissions/roles",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<RealmQuotaResponse?> GetRealmQuotaAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<RealmQuotaResponse>("/passport/realms/quota", cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<DailyEventResponse?> GetMyCalendarDayAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var today = DateTimeOffset.Now;
            var path = $"/passport/accounts/me/calendar?year={today.Year}&month={today.Month}&includeNotableDays=true";
            var payload = await GetAsync<JsonElement>(path, cancellationToken).ConfigureAwait(false);
            if (payload.ValueKind == JsonValueKind.Object)
                return payload.Deserialize<DailyEventResponse>(JsonDefaults.Options);
            if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                return null;
            return JsonListParser.ParseList<DailyEventResponse>(payload)
                .FirstOrDefault(day => day.Date?.Date == today.Date);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (JsonException ex)
        {
            throw new SolarApiException("Failed to deserialize calendar response.", HttpStatusCode.OK, null, ex);
        }
    }

    public async Task<List<SnUserCalendarEvent>> GetMyCalendarEventsAsync(
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        CancellationToken cancellationToken = default)
    {
        var qs = new List<string>();
        if (from is not null)
        {
            qs.Add($"from={Uri.EscapeDataString(from.Value.ToString("O"))}");
        }

        if (to is not null)
        {
            qs.Add($"to={Uri.EscapeDataString(to.Value.ToString("O"))}");
        }

        var path = "/passport/accounts/me/calendar/events";
        if (qs.Count > 0)
        {
            path += "?" + string.Join("&", qs);
        }

        return await GetListAsync<SnUserCalendarEvent>(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<EventCountdownItem>> GetMyCalendarCountdownAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<EventCountdownItem>("/passport/accounts/me/calendar/countdown", cancellationToken).ConfigureAwait(false);
    }

    public Task<SnUserCalendarEvent> CreateCalendarEventAsync(
        CreateCalendarEventRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<CreateCalendarEventRequest, SnUserCalendarEvent>(
            "/passport/accounts/me/calendar/events",
            request,
            cancellationToken);
    }

    public Task DeleteCalendarEventAsync(Guid eventId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/passport/accounts/me/calendar/events/{eventId:D}", cancellationToken);

    public async Task<SnUserCalendarEvent?> GetCalendarEventByIdAsync(
        Guid eventId,
        CancellationToken cancellationToken = default)
    {
        if (eventId == Guid.Empty)
        {
            return null;
        }

        try
        {
            return await GetAsync<SnUserCalendarEvent>(
                $"/passport/accounts/unknown/calendar/events/{eventId:D}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException)
        {
            try
            {
                return await GetAsync<SnUserCalendarEvent>(
                    $"/passport/accounts/me/calendar/events/{eventId:D}",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (SolarApiException)
            {
                return null;
            }
        }
    }

    public async Task<List<PulsarCollection>> GetPulsarCollectionsAsync(
        int offset = 0,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 50 : take;
        offset = Math.Max(0, offset);
        try
        {
            return await GetListAsync<PulsarCollection>(
                $"/pulsar/collections?offset={offset}&take={take}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return [];
        }
    }

    public async Task<List<SnTicket>> GetMyTicketsAsync(CancellationToken cancellationToken = default, int offset = 0, int take = 20)
    {
        return await GetListAsync<SnTicket>($"/passport/tickets/me?offset={offset}&take={take}", cancellationToken).ConfigureAwait(false);
    }

    public Task<SnTicket> GetTicketAsync(Guid ticketId, CancellationToken cancellationToken = default)
        => GetAsync<SnTicket>($"/passport/tickets/{ticketId:D}", cancellationToken);

    public Task<SnTicket> CreateTicketAsync(CreateTicketRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<CreateTicketRequest, SnTicket>("/passport/tickets", request, cancellationToken);
    }

    public Task<SnTicketMessage> AddTicketMessageAsync(
        Guid ticketId,
        AddTicketMessageRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<AddTicketMessageRequest, SnTicketMessage>(
            $"/passport/tickets/{ticketId:D}/messages",
            request,
            cancellationToken);
    }

    public Task<int> GetTicketCountAsync(CancellationToken cancellationToken = default, Guid? creatorId = null)
    {
        var path = creatorId is { } id ? $"/passport/tickets/count?creatorId={id:D}" : "/passport/tickets/count";
        return GetAsync<int>(path, cancellationToken);
    }

    public async Task<List<SnLocationPin>> GetMyPinsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnLocationPin>("/passport/pins/me", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnLocationPin>> GetNearbyPinsAsync(CancellationToken cancellationToken = default, string? locationWkt = null)
    {
        var path = "/passport/pins/nearby";
        if (!string.IsNullOrWhiteSpace(locationWkt)) path += $"?locationWkt={Uri.EscapeDataString(locationWkt)}";
        return await GetListAsync<SnLocationPin>(path, cancellationToken).ConfigureAwait(false);
    }

    public Task<SnLocationPin> CreatePinAsync(CreatePinRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<CreatePinRequest, SnLocationPin>("/passport/pins", request, cancellationToken);
    }

    public Task DeletePinAsync(Guid pinId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/passport/pins/{pinId:D}", cancellationToken);

    public async Task<List<SnMeet>> GetMyMeetsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnMeet>("/passport/meets", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnMeet>> GetNearbyMeetsAsync(CancellationToken cancellationToken = default, string? locationWkt = null)
    {
        var path = "/passport/meets/nearby";
        if (!string.IsNullOrWhiteSpace(locationWkt)) path += $"?locationWkt={Uri.EscapeDataString(locationWkt)}";
        return await GetListAsync<SnMeet>(path, cancellationToken).ConfigureAwait(false);
    }

    public Task<SnMeet> CreateMeetAsync(CreateMeetRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<CreateMeetRequest, SnMeet>("/passport/meets", request, cancellationToken);
    }

    public Task JoinMeetAsync(Guid meetId, CancellationToken cancellationToken = default)
        => PostAsync($"/passport/meets/{meetId:D}/join", cancellationToken);

    public Task CompleteMeetAsync(Guid meetId, CancellationToken cancellationToken = default)
        => PostAsync($"/passport/meets/{meetId:D}/complete", cancellationToken);

    public Task DeleteMeetAsync(Guid meetId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/passport/meets/{meetId:D}", cancellationToken);

    public async Task<List<NfcTagResponse>> GetMyNfcTagsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<NfcTagResponse>("/passport/nfc/tags", cancellationToken).ConfigureAwait(false);
    }

    public async Task<NfcResolveResponse?> LookupNfcAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        try
        {
            return await GetAsync<NfcResolveResponse>(
                $"/passport/nfc/lookup?uid={Uri.EscapeDataString(query.Trim())}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // —— Passport extras: fortune / IP / notable-days / rewind / spells ——

    public async Task<List<FortuneSaying>> GetFortuneSayingsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<FortuneSaying>("/passport/fortune", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<FortuneSaying>> GetRandomFortuneAsync(
        string? language = "zh",
        CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrWhiteSpace(language)
            ? "/passport/fortune/random"
            : $"/passport/fortune/random?language={Uri.EscapeDataString(language.Trim())}";
        return await GetListAsync<FortuneSaying>(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IpCheckResponse?> GetIpCheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<IpCheckResponse>("/passport/ip-check", cancellationToken).ConfigureAwait(false);
        }
        // This endpoint is permission-protected in some deployments, while
        // /passport/ip-check/geo remains anonymous. Return null so the home
        // card can display the location-only result rather than a false error.
        catch (SolarApiException ex) when (
            ex.StatusCode is HttpStatusCode.NotFound
                or HttpStatusCode.Unauthorized
                or HttpStatusCode.Forbidden)
        {
            return null;
        }
    }

    public async Task<GeoIpResponse?> GetIpGeoAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<GeoIpResponse>("/passport/ip-check/geo", cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (
            ex.StatusCode is HttpStatusCode.NotFound
                or HttpStatusCode.Unauthorized
                or HttpStatusCode.Forbidden)
        {
            return null;
        }
    }

    public async Task<List<SnNotableDay>> GetNotableDaysAsync(
        int? year = null,
        string region = "CN",
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 50 : take;
        var y = year ?? DateTime.Now.Year;
        var path =
            $"/passport/notable-days?year={y}&region={Uri.EscapeDataString(region)}&take={take}";
        return await GetListAsync<SnNotableDay>(path, cancellationToken).ConfigureAwait(false);
    }

    public Task<SnNotableDay> CreateNotableDayAsync(
        NotableDayRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<NotableDayRequest, SnNotableDay>("/passport/notable-days", request, cancellationToken);
    }

    public Task DeleteNotableDayAsync(Guid id, CancellationToken cancellationToken = default)
        => DeleteAsync($"/passport/notable-days/{id:D}", cancellationToken);

    public async Task<SnRewindPoint?> GetMyRewindAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SnRewindPoint>("/passport/rewind/me", cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<SnRewindPoint?> GetRewindByCodeAsync(string code, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        try
        {
            return await GetAsync<SnRewindPoint>(
                $"/passport/rewind/{Uri.EscapeDataString(code.Trim())}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task<SnRewindPoint> PublishRewindPublicAsync(int year, CancellationToken cancellationToken = default)
        => PostAsync<SnRewindPoint>($"/passport/rewind/me/{year}/public", cancellationToken);

    public Task<SnRewindPoint> PublishRewindPrivateAsync(int year, CancellationToken cancellationToken = default)
        => PostAsync<SnRewindPoint>($"/passport/rewind/me/{year}/private", cancellationToken);

    public async Task<SnMagicSpell?> LookupSpellAsync(string spellWord, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(spellWord))
        {
            return null;
        }

        try
        {
            return await GetAsync<SnMagicSpell>(
                $"/stargate/spells/{Uri.EscapeDataString(spellWord.Trim())}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task ApplySpellAsync(
        string spellWord,
        MagicSpellApplyRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(spellWord);
        var body = request ?? new MagicSpellApplyRequest();
        return PostAsync(
            $"/stargate/spells/{Uri.EscapeDataString(spellWord.Trim())}/apply",
            body,
            cancellationToken);
    }

    public Task ResendSpellActivationAsync(CancellationToken cancellationToken = default)
        => PostAsync("/stargate/spells/activation/resend", cancellationToken);

    public Task ResendSpellAsync(Guid spellId, CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/spells/{spellId:D}/resend", cancellationToken);

    // —— Personality / 寻思 ——

    public async Task<List<ThoughtAgent>> GetThoughtAgentsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<ThoughtAgent>("/personality/agents", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<ThoughtConversation>> GetThoughtConversationsAsync(
        int offset = 0,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 20 : take;
        offset = Math.Max(0, offset);
        return await GetListAsync<ThoughtConversation>(
            $"/personality/conversations?offset={offset}&take={take}",
            cancellationToken).ConfigureAwait(false);
    }

    public Task<ThoughtConversation> CreateThoughtConversationAsync(
        CreateThoughtConversationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<CreateThoughtConversationRequest, ThoughtConversation>(
            "/personality/conversations",
            request,
            cancellationToken);
    }

    public async Task<List<ThoughtMessage>> GetThoughtMessagesAsync(
        string conversationId,
        int offset = 0,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        take = take <= 0 ? 50 : take;
        offset = Math.Max(0, offset);
        var list = await GetListAsync<ThoughtMessage>(
            $"/personality/conversations/{Uri.EscapeDataString(conversationId.Trim())}/messages?offset={offset}&take={take}",
            cancellationToken).ConfigureAwait(false);
        // Solian SDK reverses to chronological; ensure oldest → newest for UI.
        return list.OrderBy(m => m.Sequence).ThenBy(m => m.CreatedAt).ToList();
    }

    public Task<ThoughtMessage> AddThoughtMessageAsync(
        string conversationId,
        string content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        return PostAsync<AddThoughtMessageRequest, ThoughtMessage>(
            $"/personality/conversations/{Uri.EscapeDataString(conversationId.Trim())}/messages",
            new AddThoughtMessageRequest { Content = content },
            cancellationToken);
    }

    public async Task<ThoughtRunResult> RunThoughtAsync(
        string conversationId,
        ThoughtRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentNullException.ThrowIfNull(request);

        // Official Solian client uses SSE stream=true for assistant replies.
        request.Stream = true;
        var path = $"/personality/conversations/{Uri.EscapeDataString(conversationId.Trim())}/runs";

        using var response = await SendCoreAsync(
                HttpMethod.Post,
                path,
                JsonContent.Create(request, options: JsonDefaults.Options),
                allowRefresh: true,
                cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);

        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        var isJson = mediaType.Contains("json", StringComparison.OrdinalIgnoreCase);

        // Prefer SSE (Solian default). JSON only when Content-Type is clearly JSON.
        if (!isJson)
        {
            return await ReadThoughtSseAsync(response, conversationId, request.Model, cancellationToken)
                .ConfigureAwait(false);
        }

        // JSON body (stream=false style responses)
        try
        {
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json) && json.TrimStart().StartsWith('{'))
            {
                var parsed = JsonSerializer.Deserialize<ThoughtRunResponse>(json, JsonDefaults.Options);
                if (parsed is not null)
                {
                    return new ThoughtRunResult
                    {
                        Content = parsed.Content
                            ?? parsed.ResponseMessage?.Content
                            ?? string.Empty,
                        Model = parsed.Run?.Model ?? request.Model,
                        ConversationId = parsed.Thread?.Id ?? conversationId,
                        ConversationTitle = parsed.Thread?.Title,
                        UsedStream = false,
                    };
                }
            }
        }
        catch
        {
            // caller may reload messages
        }

        return new ThoughtRunResult
        {
            Content = string.Empty,
            Model = request.Model,
            ConversationId = conversationId,
            UsedStream = false,
        };
    }

    /// <summary>
    /// Parse Solian personality run SSE:
    /// event: message.delta / message.completed / run.failed / …
    /// </summary>
    private static async Task<ThoughtRunResult> ReadThoughtSseAsync(
        HttpResponseMessage response,
        string conversationId,
        string? fallbackModel,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var reader = new StreamReader(stream);

        var text = new System.Text.StringBuilder();
        string? eventName = null;
        string? model = null;
        string? title = null;
        string? convId = conversationId;
        var sawSse = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                eventName = null;
                continue;
            }

            if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
            {
                eventName = line["event:".Length..].Trim();
                sawSse = true;
                continue;
            }

            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            sawSse = true;
            var payload = line["data:".Length..].Trim();
            if (payload is "" or "[DONE]")
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement; if (root.ValueKind != JsonValueKind.Object) continue;
                var ev = eventName ?? string.Empty;

                if (ev is "message.delta" or "text.delta" or "content.delta")
                {
                    if (root.TryGetProperty("delta", out var delta))
                    {
                        text.Append(delta.GetString());
                    }
                    else if (root.TryGetProperty("content", out var c))
                    {
                        text.Append(c.GetString());
                    }
                    else if (root.TryGetProperty("text", out var t))
                    {
                        text.Append(t.GetString());
                    }
                }
                else if (ev is "message.completed" or "message.complete" or "run.completed")
                {
                    if (root.TryGetProperty("content", out var content))
                    {
                        var full = content.GetString();
                        if (!string.IsNullOrEmpty(full))
                        {
                            text.Clear();
                            text.Append(full);
                        }
                    }

                    if (root.TryGetProperty("model", out var m))
                    {
                        model = m.GetString();
                    }
                }
                else if (ev is "run.started")
                {
                    if (root.TryGetProperty("conversation_id", out var cid))
                    {
                        convId = cid.GetString() ?? convId;
                    }

                    if (root.TryGetProperty("model", out var m2))
                    {
                        model = m2.GetString() ?? model;
                    }
                }
                else if (ev is "run.failed" or "error")
                {
                    var err = root.TryGetProperty("error", out var e)
                        ? e.GetString()
                        : root.TryGetProperty("message", out var msg)
                            ? msg.GetString()
                            : "Run failed";
                    throw new SolarApiException(err ?? "Run failed", HttpStatusCode.BadGateway);
                }
                else if (string.IsNullOrEmpty(ev))
                {
                    // Some gateways omit event: and only send data JSON with type/content
                    if (root.TryGetProperty("type", out var typeEl))
                    {
                        var type = typeEl.GetString() ?? string.Empty;
                        if (type.Contains("delta", StringComparison.OrdinalIgnoreCase)
                            && root.TryGetProperty("delta", out var d2))
                        {
                            text.Append(d2.GetString());
                        }
                        else if (type.Contains("completed", StringComparison.OrdinalIgnoreCase)
                                 && root.TryGetProperty("content", out var c2))
                        {
                            var full = c2.GetString();
                            if (!string.IsNullOrEmpty(full))
                            {
                                text.Clear();
                                text.Append(full);
                            }
                        }
                    }
                    else if (root.TryGetProperty("content", out var onlyContent)
                             && text.Length == 0)
                    {
                        text.Append(onlyContent.GetString());
                    }
                }

                if (root.TryGetProperty("title", out var titleEl))
                {
                    title = titleEl.GetString() ?? title;
                }
            }
            catch (SolarApiException)
            {
                throw;
            }
            catch (JsonException)
            {
                // non-JSON data line — ignore
            }
        }

        return new ThoughtRunResult
        {
            Content = text.ToString(),
            Model = model ?? fallbackModel,
            ConversationId = convId,
            ConversationTitle = title,
            UsedStream = sawSse,
        };
    }

    // —— Padlock / Security ——

    public async Task<List<SnAuthClientWithSessions>> GetDevicesAsync(
        int offset = 0,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 50 : take;
        offset = Math.Max(0, offset);
        return await GetListAsync<SnAuthClientWithSessions>(
            $"/stargate/devices?offset={offset}&take={take}",
            cancellationToken).ConfigureAwait(false);
    }

    public Task DeleteDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/stargate/devices/{deviceId:D}", cancellationToken);

    public Task UpdateDeviceLabelAsync(Guid deviceId, string label, CancellationToken cancellationToken = default)
        => PatchAsync(
            $"/stargate/devices/{deviceId:D}/label",
            new DeviceLabelRequest { Label = label },
            cancellationToken);

    public Task UpdateCurrentDeviceLabelAsync(string label, CancellationToken cancellationToken = default)
        => PatchAsync(
            "/stargate/devices/current/label",
            new DeviceLabelRequest { Label = label },
            cancellationToken);

    public async Task<List<SnAuthSession>> GetSessionsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAuthSession>("/stargate/sessions", cancellationToken).ConfigureAwait(false);
    }

    public async Task<SnAuthSession?> GetCurrentSessionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SnAuthSession>("/stargate/sessions/current", cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task RevokeSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/stargate/sessions/{sessionId:D}", cancellationToken);

    public async Task<List<SnAuthSession>> GetSessionChildrenAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAuthSession>(
            $"/stargate/sessions/{sessionId:D}/children",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnAccountContact>> GetContactsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAccountContact>("/stargate/contacts", cancellationToken).ConfigureAwait(false);
    }

    public Task<SnAccountContact> CreateContactAsync(ContactRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<ContactRequest, SnAccountContact>("/stargate/contacts", request, cancellationToken);
    }

    public Task DeleteContactAsync(Guid contactId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/stargate/contacts/{contactId:D}", cancellationToken);

    public Task SetContactPrimaryAsync(Guid contactId, CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/contacts/{contactId:D}/primary", cancellationToken);

    public Task SetContactPublicAsync(Guid contactId, bool isPublic, CancellationToken cancellationToken = default)
        => PatchAsync(
            $"/stargate/contacts/{contactId:D}/public",
            new { is_public = isPublic },
            cancellationToken);

    public Task<SnAccountContact> VerifyContactAsync(Guid contactId, string code, CancellationToken cancellationToken = default)
        => PostAsync<ContactVerifyRequest, SnAccountContact>(
            $"/stargate/contacts/{contactId:D}/verify",
            new ContactVerifyRequest { Code = code },
            cancellationToken);

    public Task RequestContactVerificationAsync(Guid contactId, CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/contacts/{contactId:D}/verify", cancellationToken);

    public async Task<List<AuthorizedAppResponse>> GetAuthorizedAppsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<AuthorizedAppResponse>("/stargate/authorized-apps", cancellationToken).ConfigureAwait(false);
    }

    public Task RevokeAuthorizedAppAsync(Guid id, CancellationToken cancellationToken = default)
        => DeleteAsync($"/stargate/authorized-apps/{id:D}", cancellationToken);

    public async Task<List<SnApiKey>> GetApiKeysAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnApiKey>("/stargate/api-keys", cancellationToken).ConfigureAwait(false);
    }

    public Task<SnApiKey> CreateApiKeyAsync(CreateApiKeyRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<CreateApiKeyRequest, SnApiKey>("/stargate/api-keys", request, cancellationToken);
    }

    public Task DeleteApiKeyAsync(Guid id, CancellationToken cancellationToken = default)
        => DeleteAsync($"/stargate/api-keys/{id:D}", cancellationToken);

    public Task<SnApiKey> RotateApiKeyAsync(Guid id, CancellationToken cancellationToken = default)
        => PostAsync<SnApiKey>($"/stargate/api-keys/{id:D}/rotate", cancellationToken);

    public async Task<List<SnAccountConnection>> GetConnectionsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAccountConnection>("/stargate/connections", cancellationToken).ConfigureAwait(false);
    }

    public Task DeleteConnectionAsync(Guid id, CancellationToken cancellationToken = default)
        => DeleteAsync($"/stargate/connections/{id:D}", cancellationToken);

    public Task SetConnectionVisibilityAsync(Guid id, bool isPublic, CancellationToken cancellationToken = default)
        => PatchAsync(
            $"/stargate/connections/{id:D}/visibility",
            new ConnectionVisibilityRequest { IsPublic = isPublic },
            cancellationToken);

    public async Task<List<SnAccountAuthFactor>> GetAccountFactorsAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAccountAuthFactor>("/stargate/factors", cancellationToken).ConfigureAwait(false);
    }

    public Task EnableFactorAsync(Guid factorId, CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/factors/{factorId:D}/enable", cancellationToken);

    public Task DisableFactorAsync(Guid factorId, CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/factors/{factorId:D}/disable", cancellationToken);

    public Task DeleteFactorAsync(Guid factorId, CancellationToken cancellationToken = default)
        => DeleteAsync($"/stargate/factors/{factorId:D}", cancellationToken);

    public Task<QrGenerateResponse> GenerateQrLoginAsync(CancellationToken cancellationToken = default)
    {
        var body = new QrGenerateRequest
        {
            DeviceId = DeviceInfoHelper.GetDeviceId(),
            DeviceName = DeviceInfoHelper.GetDeviceName(),
            Platform = ClientPlatform.Windows,
        };
        return PostAsync<QrGenerateRequest, QrGenerateResponse>(QrLoginRoutes.Generate, body, cancellationToken);
    }

    public Task<QrStatusResponse> GetQrLoginStatusAsync(Guid qrChallengeId, CancellationToken cancellationToken = default)
        => GetAsync<QrStatusResponse>(QrLoginRoutes.Status(qrChallengeId), cancellationToken);

    public Task ScanQrLoginAsync(Guid qrChallengeId, CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/auth/qr/{qrChallengeId:D}/scan", cancellationToken);

    public Task ApproveQrLoginAsync(Guid qrChallengeId, CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/auth/qr/{qrChallengeId:D}/approve", cancellationToken);

    public Task DeclineQrLoginAsync(Guid qrChallengeId, CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/auth/qr/{qrChallengeId:D}/decline", cancellationToken);

    public async Task<List<SnAuthChallenge>> GetPendingChallengesAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAuthChallenge>("/stargate/auth/challenge/pending", cancellationToken).ConfigureAwait(false);
    }

    public Task ApproveChallengeAsync(Guid challengeId, CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/auth/challenge/{challengeId:D}/approve", cancellationToken);

    public Task DeclineChallengeAsync(Guid challengeId, CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/auth/challenge/{challengeId:D}/decline", cancellationToken);

    public Task<SnAuthChallenge> GetAuthChallengeAsync(Guid challengeId, CancellationToken cancellationToken = default)
        => GetAsync<SnAuthChallenge>($"/stargate/auth/challenge/{challengeId:D}", cancellationToken);

    public async Task<List<SnAccountAuthFactor>> GetChallengeFactorsAsync(
        Guid challengeId,
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAccountAuthFactor>(
            $"/stargate/auth/challenge/{challengeId:D}/factors",
            cancellationToken).ConfigureAwait(false);
    }

    public Task RequestChallengeFactorAsync(
        Guid challengeId,
        Guid factorId,
        CancellationToken cancellationToken = default)
        => PostAsync($"/stargate/auth/challenge/{challengeId:D}/factors/{factorId:D}", cancellationToken);

    public Task<SnAuthChallenge> SubmitChallengeFactorAsync(
        Guid challengeId,
        Guid factorId,
        string secret,
        CancellationToken cancellationToken = default)
    {
        var request = new PerformChallengeRequest
        {
            FactorId = factorId,
            Password = secret,
        };
        return PatchAsync<PerformChallengeRequest, SnAuthChallenge>(
            $"/stargate/auth/challenge/{challengeId:D}",
            request,
            cancellationToken);
    }

    public Task<CaptchaConfigResponse> GetCaptchaConfigAsync(CancellationToken cancellationToken = default)
        => GetAsync<CaptchaConfigResponse>("/stargate/auth/captcha", cancellationToken);

    public Task VerifyCaptchaTokenAsync(string token, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        return PostAsync(
            "/stargate/auth/captcha/verify",
            new CaptchaVerifyRequest { Token = token.Trim() },
            cancellationToken);
    }

    public Task<SnAccount> RegisterAccountAsync(AccountCreateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<AccountCreateRequest, SnAccount>("/stargate/accounts", request, cancellationToken);
    }

    public Task<TokenExchangeResponse> RecoverAccountAsync(RecoveryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<RecoveryRequest, TokenExchangeResponse>("/stargate/auth/recover", request, cancellationToken);
    }

    // —— Sphere surveys ——

    public async Task<List<SnSurvey>> GetMySurveysAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnSurvey>("/sphere/surveys/me", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SnSurvey>> GetSurveysAsync(int offset = 0, int take = 30, CancellationToken cancellationToken = default)
    {
        take = take <= 0 ? 30 : take;
        offset = Math.Max(0, offset);
        return await GetListAsync<SnSurvey>($"/sphere/surveys?offset={offset}&take={take}", cancellationToken).ConfigureAwait(false);
    }

    public Task<SnSurvey> GetSurveyAsync(Guid id, CancellationToken cancellationToken = default)
        => GetAsync<SnSurvey>($"/sphere/surveys/{id:D}", cancellationToken);

    public Task<SnSurvey> CreateSurveyAsync(SurveyRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<SurveyRequest, SnSurvey>("/sphere/surveys", request, cancellationToken);
    }

    public Task<SnSurvey> UpdateSurveyAsync(Guid id, SurveyRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PatchAsync<SurveyRequest, SnSurvey>($"/sphere/surveys/{id:D}", request, cancellationToken);
    }

    public Task DeleteSurveyAsync(Guid id, CancellationToken cancellationToken = default)
        => DeleteAsync($"/sphere/surveys/{id:D}", cancellationToken);

    public Task PublishSurveyAsync(Guid id, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/surveys/{id:D}/publish", cancellationToken);

    public Task ArchiveSurveyAsync(Guid id, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/surveys/{id:D}/archive", cancellationToken);

    public Task<SnSurvey> CloneSurveyAsync(Guid id, CancellationToken cancellationToken = default)
        => PostAsync<SnSurvey>($"/sphere/surveys/{id:D}/clone", cancellationToken);

    public Task AnswerSurveyAsync(Guid id, SurveyAnswerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync($"/sphere/surveys/{id:D}/answer", request, cancellationToken);
    }

    public Task SubscribeSurveyAsync(Guid id, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/surveys/{id:D}/subscribe", cancellationToken);

    public Task UnsubscribeSurveyAsync(Guid id, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/surveys/{id:D}/unsubscribe", cancellationToken);

    public async Task<List<SnSurveyAnswer>> GetSurveyFeedbackAsync(
        Guid id, int offset = 0, int take = 20, CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnSurveyAnswer>(
            $"/sphere/surveys/{id:D}/feedback?offset={Math.Max(0, offset)}&take={(take <= 0 ? 20 : take)}",
            cancellationToken).ConfigureAwait(false);
    }

    // —— Scrap / translate ——

    public Task<ScrapLinkResult> ScrapLinkAsync(string url, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        return PostAsync<ScrapLinkRequest, ScrapLinkResult>(
            "/sphere/scrap/link",
            new ScrapLinkRequest { Url = url.Trim() },
            cancellationToken);
    }

    public Task ClearScrapLinkCacheAsync(CancellationToken cancellationToken = default)
        => DeleteAsync("/sphere/scrap/link/cache", cancellationToken);

    public Task ClearAllScrapCacheAsync(CancellationToken cancellationToken = default)
        => DeleteAsync("/sphere/scrap/cache/all", cancellationToken);

    public async Task<TranslateResult> TranslateTextAsync(
        string text,
        string targetLang = "zh",
        string? sourceLang = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var body = new TranslateRequest
        {
            Text = text,
            Content = text,
            TargetLang = targetLang,
            To = targetLang,
            SourceLang = sourceLang,
        };
        try
        {
            return await PostAsync<TranslateRequest, TranslateResult>("/sphere/translate", body, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SolarApiException)
        {
            // Some deployments return plain string
            var json = await PostForStringAsync("/sphere/translate", body, cancellationToken).ConfigureAwait(false);
            return new TranslateResult { Text = json, Translated = json };
        }
    }

    // —— Quote authorizations ——

    public Task<QuoteAuthorizationItem> CreateQuoteAuthorizationAsync(
        CreateQuoteAuthorizationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<CreateQuoteAuthorizationRequest, QuoteAuthorizationItem>(
            "/sphere/quote-authorizations", request, cancellationToken);
    }

    public Task DeleteQuoteAuthorizationAsync(Guid id, CancellationToken cancellationToken = default)
        => DeleteAsync($"/sphere/quote-authorizations/{id:D}", cancellationToken);

    public async Task<QuoteAuthorizationItem?> GetQuoteAuthorizationAsync(Guid id, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<QuoteAuthorizationItem>($"/sphere/quote-authorizations/{id:D}", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SolarApiException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // —— Fediverse ——

    public async Task<List<SnFediverseActor>> SearchFediverseActorsAsync(
        string query, int take = 20, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        take = take <= 0 ? 20 : take;
        return await GetListAsync<SnFediverseActor>(
            $"/sphere/fediverse/actors/search?query={Uri.EscapeDataString(query.Trim())}&take={take}",
            cancellationToken).ConfigureAwait(false);
    }

    public Task<SnFediverseActor> GetFediverseActorAsync(Guid id, CancellationToken cancellationToken = default)
        => GetAsync<SnFediverseActor>($"/sphere/fediverse/actors/{id:D}", cancellationToken);

    public async Task<SnFediverseActor?> LookupFediverseActorAsync(
        string usernameAtInstance, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(usernameAtInstance);
        try
        {
            return await GetAsync<SnFediverseActor>(
                $"/sphere/fediverse/actors/{Uri.EscapeDataString(usernameAtInstance.Trim())}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException)
        {
            return null;
        }
    }

    public Task FollowFediverseActorAsync(Guid id, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/fediverse/actors/{id:D}/follow", cancellationToken);

    public Task UnfollowFediverseActorAsync(Guid id, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/fediverse/actors/{id:D}/unfollow", cancellationToken);

    public async Task<FediverseRelationship?> GetFediverseRelationshipAsync(
        Guid id, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<FediverseRelationship>(
                $"/sphere/fediverse/actors/{id:D}/relationship", cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public async Task<List<SnPost>> GetFediverseActorPostsAsync(
        Guid id, int offset = 0, int take = 20, CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnPost>(
            $"/sphere/fediverse/actors/{id:D}/posts?offset={Math.Max(0, offset)}&take={(take <= 0 ? 20 : take)}",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<FediverseModerationRule>> GetFediverseModerationRulesAsync(
        CancellationToken cancellationToken = default)
    {
        return await GetListAsync<FediverseModerationRule>("/sphere/fediverse/moderation/rules", cancellationToken).ConfigureAwait(false);
    }

    public Task ToggleFediverseModerationRuleAsync(Guid id, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/fediverse/moderation/rules/{id:D}/toggle", cancellationToken);

    public async Task<string> CheckFediverseDomainAsync(string domain, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        return await PostForStringAsync(
            "/sphere/fediverse/moderation/check-domain",
            new { domain = domain.Trim() },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> CheckFediverseActorModerationAsync(
        string actorUri, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorUri);
        return await PostForStringAsync(
            "/sphere/fediverse/moderation/check-actor",
            new { actor = actorUri.Trim(), uri = actorUri.Trim() },
            cancellationToken).ConfigureAwait(false);
    }

    public Task<string> GetActivityPubActorAsync(CancellationToken cancellationToken = default)
        => GetStringAsync("/sphere/activitypub/actor", cancellationToken);

    public Task<string> GetActivityPubSearchAsync(string query, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        return GetStringAsync(
            $"/sphere/activitypub/search?query={Uri.EscapeDataString(query.Trim())}",
            cancellationToken);
    }

    public Task<string> CheckActivityPubUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        return GetStringAsync(
            $"/sphere/activitypub/check/{Uri.EscapeDataString(username.Trim())}",
            cancellationToken);
    }

    // —— Automod / Ads / Admin ——

    public async Task<List<SnAutomodRule>> GetAutomodRulesAsync(CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnAutomodRule>("/sphere/automod/rules", cancellationToken).ConfigureAwait(false);
    }

    public Task<SnAutomodRule> CreateAutomodRuleAsync(AutomodRuleDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<AutomodRuleDto, SnAutomodRule>("/sphere/automod/rules", request, cancellationToken);
    }

    public Task DeleteAutomodRuleAsync(Guid id, CancellationToken cancellationToken = default)
        => DeleteAsync($"/sphere/automod/rules/{id:D}", cancellationToken);

    public Task<string> TestAutomodRuleAsync(Guid id, string sample, CancellationToken cancellationToken = default)
        => PostForStringAsync(
            $"/sphere/automod/rules/{id:D}/test",
            new { text = sample, content = sample, sample },
            cancellationToken);

    public async Task<List<PublicAdvertisingPostStats>> GetPublisherAdsAsync(
        string name, int offset = 0, int take = 20, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return await GetListAsync<PublicAdvertisingPostStats>(
            $"/sphere/ads/{Uri.EscapeDataString(name.Trim())}?offset={Math.Max(0, offset)}&take={(take <= 0 ? 20 : take)}",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<SphereAdminStats?> GetSphereAdminStatsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync<SphereAdminStats>("/sphere/admin/stats", cancellationToken).ConfigureAwait(false);
        }
        catch (SolarApiException)
        {
            return null;
        }
    }

    public Task AdminLockPostAsync(Guid postId, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/admin/posts/{postId:D}/lock", cancellationToken);

    public Task AdminShadowbanPostAsync(Guid postId, CancellationToken cancellationToken = default)
        => PostAsync($"/sphere/admin/posts/{postId:D}/shadowban", cancellationToken);

    public Task AdminSetPostVisibilityAsync(Guid postId, int visibility, CancellationToken cancellationToken = default)
        => PatchAsync($"/sphere/admin/posts/{postId:D}/visibility", new { visibility }, cancellationToken);

    public Task AdminShadowbanPublisherAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return PostAsync($"/sphere/admin/publishers/{Uri.EscapeDataString(name.Trim())}/shadowban", cancellationToken);
    }

    public Task AdminVerifyPublisherAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return PostAsync($"/sphere/admin/publishers/{Uri.EscapeDataString(name.Trim())}/verification", cancellationToken);
    }

    public async Task<List<SnPost>> AdminListPostsAsync(
        int offset = 0, int take = 20, CancellationToken cancellationToken = default)
    {
        return await GetListAsync<SnPost>(
            $"/sphere/admin/posts?offset={Math.Max(0, offset)}&take={(take <= 0 ? 20 : take)}",
            cancellationToken).ConfigureAwait(false);
    }

    // —— Transport ——

    private async Task<HttpResponseMessage> SendCoreAsync(
        HttpMethod method,
        string relativePath,
        HttpContent? content,
        bool allowRefresh,
        CancellationToken cancellationToken)
    {
        Func<HttpContent>? contentFactory = null;
        if (content is not null)
        {
            var contentBytes = await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var contentType = content.Headers.ContentType;
            var contentHeaders = content.Headers
                .Where(h => !string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                .Select(h => new KeyValuePair<string, IEnumerable<string>>(h.Key, h.Value))
                .ToList();
            content.Dispose();
            contentFactory = () => CreateBody(contentBytes, contentType, contentHeaders);
        }

        return await SendCoreAsync(method, relativePath, contentFactory, allowRefresh, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Same retry pipeline as the HttpContent overload, but the body is re-created per
    /// attempt — large uploads stream from a seekable source instead of being held
    /// whole in managed memory for the entire retry budget.
    /// </summary>
    private async Task<HttpResponseMessage> SendCoreAsync(
        HttpMethod method,
        string relativePath,
        Func<HttpContent>? contentFactory,
        bool allowRefresh,
        CancellationToken cancellationToken,
        long? expectedSession = null,
        IReadOnlyList<KeyValuePair<string, string>>? requestHeaders = null)
    {
        var sessionVersion = expectedSession ?? _session.Version;
        Exception? lastException = null;
        var didRefresh = false;
        // Without a verified idempotency key contract, mutation requests must never
        // be replayed after an ambiguous timeout, network failure or server error.
        var canRetry = method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Options;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _session.ThrowIfChanged(sessionVersion);

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = HttpClientTransportDefaults.CreateRequest(client, method, NormalizePath(relativePath));
            if (requestHeaders is not null)
            {
                foreach (var header in requestHeaders)
                {
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }
            if (contentFactory is not null)
            {
                request.Content = contentFactory();
            }

            if (allowRefresh)
            {
                await _session.Mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    _session.ThrowIfChanged(sessionVersion);
                    await AttachBearerAsync(request, cancellationToken).ConfigureAwait(false);
                }
                finally { _session.Mutex.Release(); }
            }
            else
            {
                await AttachBearerAsync(request, cancellationToken).ConfigureAwait(false);
            }
            await MlsRequestHeaders
                .AttachDeviceIdAsync(request, relativePath, _mlsDeviceIdProvider, cancellationToken)
                .ConfigureAwait(false);

            try
            {
                var response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (sessionVersion != _session.Version)
                {
                    response.Dispose();
                    _session.ThrowIfChanged(sessionVersion);
                }

                // 401 → join the shared refresh, then retry with the new token.
                if (response.StatusCode == HttpStatusCode.Unauthorized && allowRefresh && !didRefresh)
                {
                    response.Dispose();
                    var refreshed = await TryRefreshAccessTokenAsync(request.Headers.Authorization?.Parameter, sessionVersion, cancellationToken).ConfigureAwait(false);
                    if (refreshed)
                    {
                        didRefresh = true;
                        attempt--; // retry this logical attempt with new token
                        continue;
                    }

                    throw new SolarApiException("未授权，且刷新 token 失败。", HttpStatusCode.Unauthorized);
                }

                // 429 → wait Retry-After
                if (canRetry && response.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxAttempts)
                {
                    var delay = GetRetryAfterDelay(response) ?? TimeSpan.FromSeconds(attempt);
                    if (delay > TimeSpan.FromSeconds(30)) return response;
                    response.Dispose();
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // 5xx → retry
                if (canRetry && IsServerError(response.StatusCode) && attempt < MaxAttempts)
                {
                    response.Dispose();
                    await DelayBeforeRetryAsync(attempt, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return response;
            }
            catch (SolarApiException)
            {
                throw;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && sessionVersion == _session.Version && !_session.IsTransitioning)
            {
                lastException = new SolarApiException("Request timed out.");
                if (!canRetry || attempt >= MaxAttempts)
                {
                    break;
                }

                await DelayBeforeRetryAsync(attempt, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                lastException = new SolarApiException("Network error while calling Solar API.", inner: ex);
                if (!canRetry || attempt >= MaxAttempts)
                {
                    break;
                }

                await DelayBeforeRetryAsync(attempt, cancellationToken).ConfigureAwait(false);
            }
        }

        throw lastException ?? new SolarApiException("Request failed after retries.");
    }

    /// <summary>
    /// Refresh using vault refresh_token without re-entering 401 handling (allowRefresh=false).
    /// Does not log token values.
    /// </summary>
    public async Task<TokenExchangeResponse> RefreshAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        var version = _session.Version;
        var access = _overrideBearer ?? await _tokenStorage.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        return await RefreshAccessTokenCoreAsync(access, version, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryRefreshAccessTokenAsync(string? rejectedToken, long version, CancellationToken cancellationToken)
    {
        // Preserve network/5xx failures so AuthService does not mistake them for revoked credentials.
        await RefreshAccessTokenCoreAsync(rejectedToken, version, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<TokenExchangeResponse> RefreshAccessTokenCoreAsync(string? rejectedToken, long version, CancellationToken cancellationToken)
    {
        // Only refresh callers wait across network I/O. Normal requests and logout
        // need the session mutex only while reading or committing credentials.
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? refresh;
            await _session.Mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _session.ThrowIfChanged(version);
                var current = _overrideBearer ?? await _tokenStorage.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
                refresh = await _tokenStorage.GetRefreshTokenAsync(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(current) && current != rejectedToken)
                {
                    var expiry = await _tokenStorage.GetAccessTokenExpiresAtAsync(cancellationToken).ConfigureAwait(false);
                    return new TokenExchangeResponse
                    {
                        Token = current, RefreshToken = refresh,
                        ExpiresIn = expiry is { } at ? Math.Max(0, (int)(at - DateTimeOffset.UtcNow).TotalSeconds) : 0,
                    };
                }
            }
            finally { _session.Mutex.Release(); }
            if (string.IsNullOrWhiteSpace(refresh))
                throw new SolarApiException("没有可用的 refresh_token，请重新登录。", HttpStatusCode.Unauthorized);

            var body = new TokenExchangeRequest { GrantType = "refresh_token", RefreshToken = refresh };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            TokenExchangeResponse tokens;
            try
            {
                tokens = await ExchangeRefreshAsync("/stargate/auth/refresh", body, timeout.Token).ConfigureAwait(false);
            }
            catch (SolarApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                _session.ThrowIfChanged(version);
                tokens = await ExchangeRefreshAsync("/stargate/auth/token", body, timeout.Token).ConfigureAwait(false);
            }
            if (string.IsNullOrWhiteSpace(tokens.Token))
                throw new SolarApiException("令牌刷新返回了空的 access token。");
            await _session.Mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _session.ThrowIfChanged(version);
                DateTimeOffset? expiresAt = tokens.ExpiresIn > 0 ? DateTimeOffset.UtcNow.AddSeconds(tokens.ExpiresIn) : null;
                await _tokenStorage.SaveTokensAsync(tokens.Token, tokens.RefreshToken ?? refresh, expiresAt, cancellationToken).ConfigureAwait(false);
                _overrideBearer = tokens.Token;
                return tokens;
            }
            finally { _session.Mutex.Release(); }
        }
        finally { _refreshGate.Release(); }
    }
    private async Task<TokenExchangeResponse> ExchangeRefreshAsync(string path, TokenExchangeRequest body, CancellationToken cancellationToken)
    {
        using var response = await SendCoreAsync(HttpMethod.Post, path,
            CreateJsonContentFactory(body), allowRefresh: false, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        return await ReadResponseAsync<TokenExchangeResponse>(response, cancellationToken).ConfigureAwait(false);
    }

    private static Func<HttpContent> CreateJsonContentFactory<TRequest>(TRequest body)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, JsonDefaults.Options);
        return () => CreateBody(bytes, JsonMediaType, contentHeaders: null);
    }

    private async Task AttachBearerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = _overrideBearer ?? await _tokenStorage.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
    }

    private static ByteArrayContent CreateBody(
        byte[] contentBytes,
        MediaTypeHeaderValue? contentType,
        List<KeyValuePair<string, IEnumerable<string>>>? contentHeaders)
    {
        var body = new ByteArrayContent(contentBytes);
        if (contentType is not null)
        {
            body.Headers.ContentType = contentType;
        }

        if (contentHeaders is not null)
        {
            foreach (var header in contentHeaders)
            {
                body.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        return body;
    }

    private static async Task<TResponse> ReadResponseAsync<TResponse>(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (typeof(TResponse) == typeof(string))
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return (TResponse)(object)text;
        }

        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return default!;
        }

        try
        {
            var payload = await response.Content
                .ReadFromJsonAsync<TResponse>(JsonDefaults.Options, cancellationToken)
                .ConfigureAwait(false);

            if (payload is null)
            {
                throw new SolarApiException("API returned an empty JSON body.", response.StatusCode);
            }

            return payload;
        }
        catch (JsonException ex)
        {
            var body = await SafeReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
            throw new SolarApiException("Failed to deserialize API response.", response.StatusCode, body, ex);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await SafeReadBodyAsync(response, CancellationToken.None).ConfigureAwait(false);
        var target = response.RequestMessage is { } req
            ? $" [{req.Method.Method} {req.RequestUri?.AbsolutePath}]"
            : string.Empty;
        throw new SolarApiException(
            $"API request failed with {(int)response.StatusCode} ({response.StatusCode}).{target}",
            response.StatusCode,
            body);
    }

    private static async Task<string?> SafeReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsServerError(HttpStatusCode statusCode)
        => (int)statusCode >= 500
           || statusCode is HttpStatusCode.RequestTimeout
               or HttpStatusCode.BadGateway
               or HttpStatusCode.ServiceUnavailable
               or HttpStatusCode.GatewayTimeout;

    private static TimeSpan? GetRetryAfterDelay(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (response.Headers.RetryAfter?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        // Some servers send raw seconds without parsing into RetryAfter
        if (response.Headers.TryGetValues("Retry-After", out var values))
        {
            var raw = values.FirstOrDefault();
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            {
                return TimeSpan.FromSeconds(Math.Max(0, seconds));
            }
        }

        return null;
    }

    private static Task DelayBeforeRetryAsync(int attempt, CancellationToken cancellationToken)
    {
        var delayMs = 250 * attempt * attempt;
        return Task.Delay(delayMs, cancellationToken);
    }

    private static string NormalizePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("Path is required.", nameof(relativePath));
        }

        return relativePath.StartsWith('/') ? relativePath[1..] : relativePath;
    }
}
