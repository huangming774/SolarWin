using SolarWin.Data;
using SolarWin.Data.Entities;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class AiLocalChatToolsTests
{
    private static readonly Guid WorkId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid FamilyId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid SelfId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 21, 10, 0, 0, TimeSpan.FromHours(8));

    private sealed class FakeRooms : IRoomLocalStore
    {
        public List<ChatRoomEntity> Rooms { get; } = [];

        public int Calls { get; private set; }

        public Task<IReadOnlyList<ChatRoomEntity>> GetRoomsOrderedAsync(
            CancellationToken cancellationToken = default,
            Guid? expectedAccountId = null)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<ChatRoomEntity>>(Rooms);
        }

        public Task<IReadOnlyList<ChatRoomSummaryProjection>> GetRoomSummariesOrderedAsync(
            CancellationToken cancellationToken = default,
            Guid? expectedAccountId = null)
        {
            Calls++;
            IReadOnlyList<ChatRoomSummaryProjection> projected = Rooms
                .Select(room => new ChatRoomSummaryProjection(room.RoomId, room.Name, room.Type, room.LastActivity))
                .ToList();
            return Task.FromResult(projected);
        }

        public Task<IReadOnlyList<ChatRoomReadBoundaryProjection>> GetRoomReadBoundariesAsync(
            CancellationToken cancellationToken = default,
            Guid? expectedAccountId = null)
        {
            Calls++;
            IReadOnlyList<ChatRoomReadBoundaryProjection> projected = Rooms
                .Select(room => new ChatRoomReadBoundaryProjection(room.RoomId, room.LastActivity, room.LastMessageAt, room.LastMessageSequence))
                .ToList();
            return Task.FromResult(projected);
        }

        public Task<ChatRoomEntity?> GetRoomAsync(Guid roomId, CancellationToken cancellationToken = default)
            => Task.FromResult(Rooms.FirstOrDefault(room => room.RoomId == roomId));

        public Task<bool> TryImportLegacyJsonAsync(Guid accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private sealed class FakeMessages : IChatLocalStore
    {
        public Dictionary<Guid, List<SnChatMessage>> ByRoom { get; } = [];

        public List<(Guid RoomId, int Take)> Calls { get; } = [];

        public Task<IReadOnlyList<SnChatMessage>> GetNewestMessagesAsync(
            Guid roomId,
            int take,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((roomId, take));
            var rows = ByRoom.TryGetValue(roomId, out var list) ? list.TakeLast(take).ToList() : [];
            return Task.FromResult<IReadOnlyList<SnChatMessage>>(rows);
        }

        public Task<IReadOnlyList<SnChatMessage>> GetOlderMessagesAsync(
            Guid roomId,
            MessageKeysetCursor? olderThan,
            int take,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<SnChatMessage>> GetNewerMessagesAsync(
            Guid roomId,
            MessageKeysetCursor? newerThan,
            int take,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<SnChatMessage?> FindMessageAsync(
            Guid roomId,
            Guid messageId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class FakeSearch : IChatSearchService
    {
        public ChatSearchRequest? LastRequest { get; private set; }

        public List<ChatSearchRow> Rows { get; } = [];

        public Task<ChatSearchPage> SearchAsync(ChatSearchRequest request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            var results = Rows
                .Select(row => new ChatSearchResult(
                    row,
                    ChatSearchService.BuildSnippet(row.Content, request.Query),
                    request.Query))
                .ToList();

            return Task.FromResult(new ChatSearchPage(
                results,
                results.Count,
                ChatSearchSource.Fts,
                request.Query,
                request.Filter?.RoomId));
        }
    }

    private static FakeRooms Rooms()
    {
        var rooms = new FakeRooms();
        rooms.Rooms.Add(new ChatRoomEntity
        {
            RoomId = WorkId,
            Name = "工作群",
            Type = (int)ChatRoomType.Group,
            LastActivity = BaseTime,
        });
        rooms.Rooms.Add(new ChatRoomEntity
        {
            RoomId = FamilyId,
            Name = "家人",
            Type = (int)ChatRoomType.Direct,
            LastActivity = BaseTime.AddDays(-1),
        });

        return rooms;
    }

    private static SnChatMessage Msg(
        string? content,
        SnChatMember? sender = null,
        bool encrypted = false,
        int offsetMinutes = 0) => new()
    {
        Id = Guid.NewGuid(),
        Type = "text",
        Content = content,
        Sender = sender,
        SenderId = sender?.Id ?? Guid.Empty,
        IsEncrypted = encrypted,
        CreatedAt = BaseTime.AddMinutes(offsetMinutes),
    };

    private static AiLocalChatTools Tools(
        FakeRooms rooms,
        FakeMessages messages,
        FakeSearch search,
        bool allowed = true,
        Guid? selfId = null)
        => new(rooms, messages, search, () => allowed, () => selfId);

    [Fact]
    public async Task ClosedGateRefusesWithoutTouchingLocalData()
    {
        var rooms = Rooms();
        var messages = new FakeMessages();
        var search = new FakeSearch();

        var result = await Tools(rooms, messages, search, allowed: false).ExecuteAsync(
            new AiToolCall("call_1", AiLocalChatToolCatalog.ListConversations, "{}"));

        Assert.True(result.IsError);
        Assert.Contains("已关闭", result.Content);
        Assert.Equal(0, rooms.Calls);
        Assert.Empty(messages.Calls);
        Assert.Null(search.LastRequest);
    }

    [Fact]
    public async Task ListConversationsReturnsNamesIdsAndLastActivity()
    {
        var rooms = Rooms();
        var tools = Tools(rooms, new FakeMessages(), new FakeSearch());

        var result = await tools.ExecuteAsync(
            new AiToolCall("call_1", AiLocalChatToolCatalog.ListConversations, "{}"));

        Assert.False(result.IsError);
        Assert.Equal(2, result.ItemCount);
        Assert.Contains("工作群", result.Content);
        Assert.Contains("家人", result.Content);
        Assert.Contains(WorkId.ToString(), result.Content);
        Assert.Contains(rooms.Rooms[0].LastActivity.ToLocalTime().ToString("MM-dd HH:mm"), result.Content);
    }

    [Fact]
    public async Task RecentMessagesResolveRoomByNameAndClampCount()
    {
        var messages = new FakeMessages();
        messages.ByRoom[WorkId] = [Msg("第一条", offsetMinutes: 1), Msg("第二条", offsetMinutes: 2)];
        var tools = Tools(Rooms(), messages, new FakeSearch());

        var result = await tools.ExecuteAsync(new AiToolCall(
            "call_1",
            AiLocalChatToolCatalog.GetRecentMessages,
            """{"room":"工作群","count":5000}"""));

        Assert.False(result.IsError);
        Assert.Equal(2, result.ItemCount);
        Assert.Contains("第一条", result.Content);
        Assert.Contains("第二条", result.Content);
        var call = Assert.Single(messages.Calls);
        Assert.Equal(WorkId, call.RoomId);
        Assert.Equal(AiLocalChatTools.MaxRecentMessages, call.Take);
    }

    [Fact]
    public async Task RecentMessagesSkipUndecryptedContent()
    {
        var messages = new FakeMessages();
        messages.ByRoom[WorkId] =
        [
            Msg("明文", offsetMinutes: 1),
            Msg(null, encrypted: true, offsetMinutes: 2),
        ];
        var tools = Tools(Rooms(), messages, new FakeSearch());

        var result = await tools.ExecuteAsync(new AiToolCall(
            "call_1", AiLocalChatToolCatalog.GetRecentMessages, """{"room":"工作群"}"""));

        Assert.False(result.IsError);
        Assert.Equal(1, result.ItemCount);
        Assert.Contains("明文", result.Content);
    }

    [Fact]
    public async Task OwnMessagesAreLabelledAsMe()
    {
        var messages = new FakeMessages();
        messages.ByRoom[WorkId] =
        [
            Msg("我发的", sender: new SnChatMember { AccountId = SelfId, Nick = "我的昵称" }, offsetMinutes: 1),
            Msg("对方发的", sender: new SnChatMember { Nick = "张三" }, offsetMinutes: 2),
        ];
        var tools = Tools(Rooms(), messages, new FakeSearch(), selfId: SelfId);

        var result = await tools.ExecuteAsync(new AiToolCall(
            "call_1", AiLocalChatToolCatalog.GetRecentMessages, """{"room":"工作群"}"""));

        Assert.Contains("我: 我发的", result.Content);
        Assert.Contains("张三: 对方发的", result.Content);
    }

    [Fact]
    public async Task UnknownRoomIsRejectedWithoutQueryingMessages()
    {
        var messages = new FakeMessages();
        var tools = Tools(Rooms(), messages, new FakeSearch());

        var result = await tools.ExecuteAsync(new AiToolCall(
            "call_1", AiLocalChatToolCatalog.GetRecentMessages, """{"room":"不存在的会话"}"""));

        Assert.True(result.IsError);
        Assert.Contains("工作群", result.Content);
        Assert.Empty(messages.Calls);
    }

    [Fact]
    public async Task MissingRoomArgumentIsRejected()
    {
        var messages = new FakeMessages();
        var tools = Tools(Rooms(), messages, new FakeSearch());

        var result = await tools.ExecuteAsync(new AiToolCall(
            "call_1", AiLocalChatToolCatalog.GetRecentMessages, "{}"));

        Assert.True(result.IsError);
        Assert.Empty(messages.Calls);
    }

    [Fact]
    public async Task SearchUsesTheQueryAndClampsTheResultCount()
    {
        var search = new FakeSearch();
        search.Rows.Add(new ChatSearchRow(
            Guid.NewGuid(),
            WorkId,
            1,
            BaseTime,
            Guid.NewGuid(),
            "张三",
            "工作群",
            "周末露营真好玩"));
        var tools = Tools(Rooms(), new FakeMessages(), search);

        var result = await tools.ExecuteAsync(new AiToolCall(
            "call_1",
            AiLocalChatToolCatalog.SearchMessages,
            """{"query":"露营","count":5000}"""));

        Assert.False(result.IsError);
        Assert.Equal(1, result.ItemCount);
        Assert.Contains("露营", result.Content);
        Assert.Contains("张三", result.Content);
        Assert.Contains("工作群", result.Content);
        Assert.Equal("露营", search.LastRequest!.Query);
        Assert.Equal(AiLocalChatTools.MaxSearchResults, search.LastRequest.Filter!.Take);
        Assert.Null(search.LastRequest.Filter.RoomId);
    }

    [Fact]
    public async Task SearchCanBeLimitedToOneConversation()
    {
        var search = new FakeSearch();
        var tools = Tools(Rooms(), new FakeMessages(), search);

        await tools.ExecuteAsync(new AiToolCall(
            "call_1",
            AiLocalChatToolCatalog.SearchMessages,
            """{"query":"露营","room":"工作群"}"""));

        Assert.Equal(WorkId, search.LastRequest!.Filter!.RoomId);
    }

    [Fact]
    public async Task SearchRequiresAQuery()
    {
        var search = new FakeSearch();
        var tools = Tools(Rooms(), new FakeMessages(), search);

        var result = await tools.ExecuteAsync(new AiToolCall(
            "call_1", AiLocalChatToolCatalog.SearchMessages, """{"query":"   "}"""));

        Assert.True(result.IsError);
        Assert.Null(search.LastRequest);
    }

    [Fact]
    public async Task UnknownToolIsRejected()
    {
        var tools = Tools(Rooms(), new FakeMessages(), new FakeSearch());

        var result = await tools.ExecuteAsync(new AiToolCall("call_1", "delete_everything", "{}"));

        Assert.True(result.IsError);
        Assert.Contains("未知工具", result.Content);
    }

    [Fact]
    public async Task MalformedArgumentsAreRejected()
    {
        var rooms = Rooms();
        var tools = Tools(rooms, new FakeMessages(), new FakeSearch());

        var result = await tools.ExecuteAsync(new AiToolCall(
            "call_1", AiLocalChatToolCatalog.ListConversations, "[1,2]"));

        Assert.True(result.IsError);
        Assert.Equal(0, rooms.Calls);
    }

    [Fact]
    public async Task ToolOutputIsCapped()
    {
        var messages = new FakeMessages();
        messages.ByRoom[WorkId] = Enumerable.Range(0, 100)
            .Select(i => Msg(new string('字', 500), offsetMinutes: i))
            .ToList();
        var tools = Tools(Rooms(), messages, new FakeSearch());

        var result = await tools.ExecuteAsync(new AiToolCall(
            "call_1",
            AiLocalChatToolCatalog.GetRecentMessages,
            """{"room":"工作群","count":100}"""));

        Assert.False(result.IsError);
        Assert.True(result.ItemCount > 0);
        Assert.True(result.Content.Length <= AiLocalChatTools.MaxToolChars);
    }
}
