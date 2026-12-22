using System.Text.Json;
using SolarWin.Helpers;
using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class AiToolCallAccumulatorTests
{
    [Fact]
    public void FragmentsMergeByIndexInOrder()
    {
        var accumulator = new AiToolCallAccumulator();
        accumulator.Add(new AiToolCallFragment(1, "call_b", "get_recent_messages", "{\"room\":\"家人\"}"));
        accumulator.Add(new AiToolCallFragment(0, "call_a", "search_messages", "{\"query\":\"露营\"}"));

        var calls = accumulator.Complete();

        Assert.Equal(2, calls.Count);
        Assert.Equal("call_a", calls[0].Id);
        Assert.Equal("search_messages", calls[0].Name);
        Assert.Equal("call_b", calls[1].Id);
        Assert.Equal("get_recent_messages", calls[1].Name);
    }

    [Fact]
    public void ArgumentDeltasConcatenateAcrossFragments()
    {
        var accumulator = new AiToolCallAccumulator();
        accumulator.Add(new AiToolCallFragment(0, "call_a", "search_messages", "{\"query\":"));
        accumulator.Add(new AiToolCallFragment(0, null, null, "\"露营\""));
        accumulator.Add(new AiToolCallFragment(0, null, null, "}"));

        var call = Assert.Single(accumulator.Complete());

        Assert.Equal("""{"query":"露营"}""", call.ArgumentsJson);
    }

    [Fact]
    public void EntriesWithoutNameAreDropped()
    {
        var accumulator = new AiToolCallAccumulator();
        accumulator.Add(new AiToolCallFragment(0, "call_a", null, "{}"));

        Assert.Empty(accumulator.Complete());
    }

    [Fact]
    public void MissingIdIsSynthesizedFromIndex()
    {
        var accumulator = new AiToolCallAccumulator();
        accumulator.Add(new AiToolCallFragment(2, null, "list_conversations", "{}"));

        var call = Assert.Single(accumulator.Complete());

        Assert.False(string.IsNullOrWhiteSpace(call.Id));
    }

    [Fact]
    public void ParserReadsNonStreamToolCalls()
    {
        using var doc = JsonDocument.Parse(
            """
            [
              {"id":"call_a","type":"function","function":{"name":"search_messages","arguments":"{\"query\":\"露营\"}"}},
              {"id":"call_b","type":"function","function":{"name":"list_conversations","arguments":"{}"}}
            ]
            """);

        var calls = AiToolCallParser.ParseToolCalls(doc.RootElement);

        Assert.Equal(2, calls.Count);
        Assert.Equal("search_messages", calls[0].Name);
        Assert.Equal("""{"query":"露营"}""", calls[0].ArgumentsJson);
        Assert.Equal("list_conversations", calls[1].Name);
    }

    [Fact]
    public void ParserReadsStreamFragments()
    {
        using var doc = JsonDocument.Parse(
            """{"index":0,"id":"call_a","function":{"name":"search_messages","arguments":"{\"query\""}}""");

        var fragment = AiToolCallParser.ParseStreamFragment(doc.RootElement);

        Assert.NotNull(fragment);
        Assert.Equal(0, fragment!.Value.Index);
        Assert.Equal("call_a", fragment.Value.Id);
        Assert.Equal("search_messages", fragment.Value.Name);
        Assert.Equal("{\"query\"", fragment.Value.ArgumentsDelta);
    }

    [Fact]
    public void ParserIgnoresMalformedShapes()
    {
        using var notAnArray = JsonDocument.Parse("""{"id":"call_a"}""");
        using var notAnObject = JsonDocument.Parse("""[1,2]""");
        using var noFunction = JsonDocument.Parse("""[{"id":"call_a"}]""");

        Assert.Empty(AiToolCallParser.ParseToolCalls(notAnArray.RootElement));
        Assert.Empty(AiToolCallParser.ParseToolCalls(notAnObject.RootElement));
        Assert.Empty(AiToolCallParser.ParseToolCalls(noFunction.RootElement));
    }
}

public sealed class AiToolOrchestratorTests
{
    private static AiChatRequest Request(IReadOnlyList<AiToolDefinition>? tools = null) => new()
    {
        ApiUrl = "https://example.test/v1",
        ApiKey = "key",
        Model = "model",
        Messages = [new AiChatTurn { Role = "user", Content = "上周聊了什么？" }],
        Tools = tools,
    };

    private static AiChatResult ToolCall(string id, string name, string arguments = "{}") => new()
    {
        Ok = true,
        Content = string.Empty,
        ToolCalls = [new AiToolCall(id, name, arguments)],
    };

    private static AiChatResult Answer(string content) => new() { Ok = true, Content = content };

    private sealed class ScriptedAi : IAiChatService
    {
        public List<AiChatRequest> Requests { get; } = [];

        public Queue<AiChatResult> Responses { get; } = new();

        public Task<AiChatResult> StreamCompleteAsync(
            AiChatRequest request,
            Func<AiChatDelta, Task> onDelta,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var result = Responses.Dequeue();
            if (result.Ok && !string.IsNullOrEmpty(result.Content))
            {
                onDelta(new AiChatDelta { Content = result.Content });
            }

            return Task.FromResult(result);
        }

        public Task<AiChatResult> CompleteAsync(AiChatRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RecordingExecutor : IAiToolExecutor
    {
        public List<AiToolCall> Calls { get; } = [];

        public Func<AiToolCall, AiToolExecutionResult> Handler { get; set; } =
            _ => new AiToolExecutionResult("{}", IsError: false, ItemCount: 0, Summary: "ok");

        public Task<AiToolExecutionResult> ExecuteAsync(AiToolCall call, CancellationToken cancellationToken = default)
        {
            Calls.Add(call);
            return Task.FromResult(Handler(call));
        }
    }

    [Fact]
    public async Task WithoutToolsSendsOneRequestAndNeverTouchesLocalData()
    {
        var ai = new ScriptedAi();
        ai.Responses.Enqueue(Answer("你好"));
        var executor = new RecordingExecutor();

        var result = await new AiToolOrchestrator(ai, executor).RunAsync(Request(), null, null);

        Assert.True(result.Ok);
        Assert.Equal("你好", result.Content);
        Assert.Single(ai.Requests);
        Assert.Empty(executor.Calls);
    }

    [Fact]
    public async Task ToolCallIsExecutedAndFedBackBeforeTheFinalAnswer()
    {
        var ai = new ScriptedAi();
        ai.Responses.Enqueue(ToolCall("call_1", "search_messages", """{"query":"露营"}"""));
        ai.Responses.Enqueue(Answer("上周聊了露营。"));
        var executor = new RecordingExecutor();
        executor.Handler = _ => new AiToolExecutionResult("命中 3 条", IsError: false, ItemCount: 3, Summary: "搜索「露营」");
        var activities = new List<AiToolActivity>();

        var result = await new AiToolOrchestrator(ai, executor).RunAsync(
            Request(AiLocalChatToolCatalog.All),
            null,
            activity =>
            {
                activities.Add(activity);
                return Task.CompletedTask;
            });

        Assert.True(result.Ok);
        Assert.Equal("上周聊了露营。", result.Content);
        Assert.Equal(2, ai.Requests.Count);

        var replay = ai.Requests[1].Messages;
        Assert.Equal(3, replay.Count);
        Assert.Equal("assistant", replay[1].Role);
        Assert.Equal("call_1", Assert.Single(replay[1].ToolCalls!).Id);
        Assert.Equal("tool", replay[2].Role);
        Assert.Equal("call_1", replay[2].ToolCallId);
        Assert.Equal("命中 3 条", replay[2].Content);

        var call = Assert.Single(executor.Calls);
        Assert.Equal("search_messages", call.Name);
        var activity = Assert.Single(activities);
        Assert.Equal("search_messages", activity.ToolName);
        Assert.Equal(3, activity.ItemCount);
        Assert.False(activity.IsError);
    }

    [Fact]
    public async Task ToolErrorsAreFedBackInsteadOfAbortingTheConversation()
    {
        var ai = new ScriptedAi();
        ai.Responses.Enqueue(ToolCall("call_1", "get_recent_messages"));
        ai.Responses.Enqueue(Answer("找不到这个会话。"));
        var executor = new RecordingExecutor();
        executor.Handler = _ => new AiToolExecutionResult("未找到会话", IsError: true, ItemCount: 0, Summary: "失败");
        var activities = new List<AiToolActivity>();

        var result = await new AiToolOrchestrator(ai, executor).RunAsync(
            Request(AiLocalChatToolCatalog.All),
            null,
            activity =>
            {
                activities.Add(activity);
                return Task.CompletedTask;
            });

        Assert.True(result.Ok);
        Assert.Equal(2, ai.Requests.Count);
        var toolTurn = ai.Requests[1].Messages[^1];
        Assert.Equal("tool", toolTurn.Role);
        Assert.Contains("未找到会话", toolTurn.Content);
        Assert.True(Assert.Single(activities).IsError);
    }

    [Fact]
    public async Task StopsAfterTheRoundLimit()
    {
        var ai = new ScriptedAi();
        for (var i = 0; i < AiToolOrchestrator.MaxRounds + 2; i++)
        {
            ai.Responses.Enqueue(ToolCall($"call_{i}", "list_conversations"));
        }

        var executor = new RecordingExecutor();

        var result = await new AiToolOrchestrator(ai, executor).RunAsync(Request(AiLocalChatToolCatalog.All), null, null);

        Assert.False(result.Ok);
        Assert.Contains("上限", result.Error);
        Assert.Equal(AiToolOrchestrator.MaxRounds, ai.Requests.Count);
    }

    [Fact]
    public async Task UnsupportedToolsAreRetriedWithoutTools()
    {
        var ai = new ScriptedAi();
        ai.Responses.Enqueue(new AiChatResult { Ok = false, Error = "400 tools not supported", ToolsUnsupported = true });
        ai.Responses.Enqueue(Answer("我没法查本地记录。"));
        var executor = new RecordingExecutor();

        var result = await new AiToolOrchestrator(ai, executor).RunAsync(Request(AiLocalChatToolCatalog.All), null, null);

        Assert.True(result.Ok);
        Assert.Equal(2, ai.Requests.Count);
        Assert.NotNull(ai.Requests[0].Tools);
        Assert.Null(ai.Requests[1].Tools);
        Assert.Empty(executor.Calls);
    }

    [Fact]
    public async Task PlainFailuresAreReturnedWithoutRetrying()
    {
        var ai = new ScriptedAi();
        ai.Responses.Enqueue(AiChatResult.Fail("网络错误"));
        var executor = new RecordingExecutor();

        var result = await new AiToolOrchestrator(ai, executor).RunAsync(Request(AiLocalChatToolCatalog.All), null, null);

        Assert.False(result.Ok);
        Assert.Equal("网络错误", result.Error);
        Assert.Single(ai.Requests);
    }

    [Fact]
    public async Task AnswerWithoutToolCallsEndsTheLoop()
    {
        var ai = new ScriptedAi();
        ai.Responses.Enqueue(Answer("直接回答"));
        var executor = new RecordingExecutor();

        var result = await new AiToolOrchestrator(ai, executor).RunAsync(Request(AiLocalChatToolCatalog.All), null, null);

        Assert.True(result.Ok);
        Assert.Equal("直接回答", result.Content);
        Assert.Single(ai.Requests);
        Assert.Empty(executor.Calls);
    }

    [Fact]
    public async Task ExecutorExceptionsAreFedBackAsToolErrors()
    {
        var ai = new ScriptedAi();
        ai.Responses.Enqueue(ToolCall("call_1", "search_messages"));
        ai.Responses.Enqueue(Answer("换个说法再问我。"));
        var executor = new RecordingExecutor();
        executor.Handler = _ => throw new InvalidOperationException("本地库正忙");
        var activities = new List<AiToolActivity>();

        var result = await new AiToolOrchestrator(ai, executor).RunAsync(
            Request(AiLocalChatToolCatalog.All),
            null,
            activity =>
            {
                activities.Add(activity);
                return Task.CompletedTask;
            });

        Assert.True(result.Ok);
        Assert.Equal(2, ai.Requests.Count);
        var toolTurn = ai.Requests[1].Messages[^1];
        Assert.Equal("tool", toolTurn.Role);
        Assert.Contains("本地库正忙", toolTurn.Content);
        Assert.True(Assert.Single(activities).IsError);
    }

    [Fact]
    public async Task EachRoundSendsAFreshMessageSnapshot()
    {
        var ai = new ScriptedAi();
        ai.Responses.Enqueue(ToolCall("call_1", "list_conversations"));
        ai.Responses.Enqueue(Answer("有两个会话。"));
        var executor = new RecordingExecutor();

        var result = await new AiToolOrchestrator(ai, executor).RunAsync(Request(AiLocalChatToolCatalog.All), null, null);

        Assert.True(result.Ok);
        Assert.Single(ai.Requests[0].Messages);
        Assert.Equal(3, ai.Requests[1].Messages.Count);
    }

    [Fact]
    public async Task CancellationDuringAToolCallIsNotFedBackAsAnError()
    {
        var ai = new ScriptedAi();
        ai.Responses.Enqueue(ToolCall("call_1", "list_conversations"));
        var executor = new RecordingExecutor();
        executor.Handler = _ => throw new OperationCanceledException();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new AiToolOrchestrator(ai, executor).RunAsync(
                Request(AiLocalChatToolCatalog.All), null, null, cts.Token));
    }
}
