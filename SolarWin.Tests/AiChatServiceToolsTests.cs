using System.Net;
using System.Text;
using System.Text.Json;
using SolarWin.Helpers;
using SolarWin.Services;

namespace SolarWin.Tests;

/// <summary>Tools wire format: what we send (tools / tool_calls / tool role) and what we read back.</summary>
public sealed class AiChatServiceToolsTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));
            return respond(request);
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static AiChatRequest Request(
        IReadOnlyList<AiToolDefinition>? tools,
        IReadOnlyList<AiChatTurn>? messages = null) => new()
    {
        ApiUrl = "https://example.test/v1",
        ApiKey = "key",
        Model = "model",
        Messages = messages ?? [new AiChatTurn { Role = "user", Content = "上周聊了什么？" }],
        Tools = tools,
    };

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Sse(params string[] payloads)
    {
        var body = string.Concat(payloads.Select(payload => "data: " + payload + "\n\n"));
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
        };
    }

    private static Task NoDelta(AiChatDelta _) => Task.CompletedTask;

    [Fact]
    public async Task ToolsAreSentAsOpenAiFunctionDefinitions()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"choices":[{"message":{"content":"ok"}}]}"""));
        var service = new AiChatService(new StubFactory(handler));

        var result = await service.StreamCompleteAsync(Request(AiLocalChatToolCatalog.All), NoDelta);

        Assert.True(result.Ok);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var tools = body.RootElement.GetProperty("tools");
        Assert.Equal(3, tools.GetArrayLength());
        Assert.Equal("function", tools[0].GetProperty("type").GetString());
        var function = tools[0].GetProperty("function");
        Assert.Equal(AiLocalChatToolCatalog.ListConversations, function.GetProperty("name").GetString());
        Assert.Equal("object", function.GetProperty("parameters").GetProperty("type").GetString());
    }

    [Fact]
    public async Task RequestsWithoutToolsSendNoToolsField()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"choices":[{"message":{"content":"ok"}}]}"""));
        var service = new AiChatService(new StubFactory(handler));

        await service.StreamCompleteAsync(Request(null), NoDelta);

        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.False(body.RootElement.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task AssistantToolCallsAndToolResultsAreSerialized()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"choices":[{"message":{"content":"ok"}}]}"""));
        var service = new AiChatService(new StubFactory(handler));
        var messages = new List<AiChatTurn>
        {
            new() { Role = "user", Content = "上周聊了什么？" },
            new()
            {
                Role = "assistant",
                Content = string.Empty,
                ToolCalls = [new AiToolCall("call_1", "search_messages", """{"query":"露营"}""")],
            },
            new() { Role = "tool", Content = "命中 3 条", ToolCallId = "call_1" },
        };

        await service.StreamCompleteAsync(Request(AiLocalChatToolCatalog.All, messages), NoDelta);

        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var sent = body.RootElement.GetProperty("messages");
        Assert.Equal(3, sent.GetArrayLength());

        var call = sent[1].GetProperty("tool_calls")[0];
        Assert.Equal("call_1", call.GetProperty("id").GetString());
        Assert.Equal("function", call.GetProperty("type").GetString());
        Assert.Equal("search_messages", call.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("""{"query":"露营"}""", call.GetProperty("function").GetProperty("arguments").GetString());

        var toolTurn = sent[2];
        Assert.Equal("tool", toolTurn.GetProperty("role").GetString());
        Assert.Equal("call_1", toolTurn.GetProperty("tool_call_id").GetString());
        Assert.Equal("命中 3 条", toolTurn.GetProperty("content").GetString());
    }

    [Fact]
    public async Task NonStreamToolCallsAreParsed()
    {
        var handler = new StubHandler(_ => Json(
            HttpStatusCode.OK,
            """{"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"search_messages","arguments":"{\"query\":\"露营\"}"}}]}}]}"""));
        var service = new AiChatService(new StubFactory(handler));

        var result = await service.StreamCompleteAsync(Request(AiLocalChatToolCatalog.All), NoDelta);

        Assert.True(result.Ok);
        var call = Assert.Single(result.ToolCalls);
        Assert.Equal("call_1", call.Id);
        Assert.Equal("search_messages", call.Name);
        Assert.Equal("""{"query":"露营"}""", call.ArgumentsJson);
    }

    [Fact]
    public async Task StreamToolCallFragmentsAreAccumulated()
    {
        var handler = new StubHandler(_ => Sse(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"search_messages","arguments":"{\"query\":"}}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"露营\"}"}}]}}]}""",
            """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""",
            "[DONE]"));
        var service = new AiChatService(new StubFactory(handler));
        var deltas = new List<AiChatDelta>();

        var result = await service.StreamCompleteAsync(
            Request(AiLocalChatToolCatalog.All),
            delta =>
            {
                deltas.Add(delta);
                return Task.CompletedTask;
            });

        Assert.True(result.Ok);
        var call = Assert.Single(result.ToolCalls);
        Assert.Equal("call_1", call.Id);
        Assert.Equal("search_messages", call.Name);
        Assert.Equal("""{"query":"露营"}""", call.ArgumentsJson);
        Assert.Empty(deltas);
    }

    [Fact]
    public async Task ToolRejectionIsReportedAsToolsUnsupported()
    {
        var handler = new StubHandler(_ => Json(
            HttpStatusCode.BadRequest,
            """{"error":{"message":"Unrecognized request argument supplied: tools","type":"invalid_request_error"}}"""));
        var service = new AiChatService(new StubFactory(handler));

        var result = await service.StreamCompleteAsync(Request(AiLocalChatToolCatalog.All), NoDelta);

        Assert.False(result.Ok);
        Assert.True(result.ToolsUnsupported);
    }

    [Fact]
    public async Task UnrelatedBadRequestIsNotTreatedAsToolsUnsupported()
    {
        var handler = new StubHandler(_ => Json(
            HttpStatusCode.BadRequest,
            """{"error":{"message":"The model does not exist","type":"invalid_request_error"}}"""));
        var service = new AiChatService(new StubFactory(handler));

        var result = await service.StreamCompleteAsync(Request(AiLocalChatToolCatalog.All), NoDelta);

        Assert.False(result.Ok);
        Assert.False(result.ToolsUnsupported);
    }

    [Fact]
    public async Task TrimmedHistoryNeverStartsWithAToolTurn()
    {
        var messages = new List<AiChatTurn>
        {
            new()
            {
                Role = "assistant",
                Content = string.Empty,
                ToolCalls =
                [
                    new AiToolCall("call_1", "list_conversations", "{}"),
                    new AiToolCall("call_2", "search_messages", """{"query":"露营"}"""),
                ],
            },
            new() { Role = "tool", Content = "命中 2 条", ToolCallId = "call_1" },
            new() { Role = "tool", Content = "命中 3 条", ToolCallId = "call_2" },
        };
        for (var i = 0; i < 38; i++)
        {
            messages.Add(new AiChatTurn { Role = i % 2 == 0 ? "user" : "assistant", Content = $"消息{i}" });
        }

        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"choices":[{"message":{"content":"ok"}}]}"""));
        var service = new AiChatService(new StubFactory(handler));

        var result = await service.StreamCompleteAsync(Request(null, messages), NoDelta);

        Assert.True(result.Ok);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var sent = body.RootElement.GetProperty("messages");

        // 41 total turns -> TakeLast(40) drops the leading assistant tool-call turn,
        // and orphan stripping removes both leading tool turns, leaving exactly the 38 user/assistant turns.
        Assert.Equal(38, sent.GetArrayLength());
        Assert.Equal("user", sent[0].GetProperty("role").GetString());
        Assert.Equal("消息0", sent[0].GetProperty("content").GetString());
        Assert.Equal("assistant", sent[37].GetProperty("role").GetString());
        Assert.Equal("消息37", sent[37].GetProperty("content").GetString());
        Assert.All(
            sent.EnumerateArray(),
            turn => Assert.NotEqual("tool", turn.GetProperty("role").GetString()));
    }

    [Fact]
    public async Task ToolCallsSurviveTheNonStreamFallback()
    {
        var attempts = 0;
        var handler = new StubHandler(_ =>
        {
            attempts++;
            return attempts == 1
                ? Json(
                    HttpStatusCode.InternalServerError,
                    """{"error":{"message":"streaming disabled on this gateway"}}""")
                : Json(
                    HttpStatusCode.OK,
                    """{"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"list_conversations","arguments":"{}"}}]}}]}""");
        });
        var service = new AiChatService(new StubFactory(handler));

        var result = await service.StreamCompleteAsync(Request(AiLocalChatToolCatalog.All), NoDelta);

        Assert.True(result.Ok);
        Assert.False(result.UsedStreaming);
        var call = Assert.Single(result.ToolCalls);
        Assert.Equal("list_conversations", call.Name);
    }
}
