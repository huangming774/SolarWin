using SolarWin.Helpers;

namespace SolarWin.Services;

/// <summary>
/// Drives the tool-calling loop on top of <see cref="IAiChatService"/>:
/// send → (model asks for tools → run them read-only → feed the results back) → final answer.
/// At most <see cref="MaxRounds"/> requests are sent, and an endpoint that rejects the
/// tools field is retried once without tools so plain chat keeps working.
/// </summary>
public sealed class AiToolOrchestrator
{
    public const int MaxRounds = 3;

    private static readonly Func<AiChatDelta, Task> NoDelta = _ => Task.CompletedTask;

    private readonly IAiChatService _chat;
    private readonly IAiToolExecutor _executor;

    public AiToolOrchestrator(IAiChatService chat, IAiToolExecutor executor)
    {
        _chat = chat;
        _executor = executor;
    }

    public async Task<AiChatResult> RunAsync(
        AiChatRequest request,
        Func<AiChatDelta, Task>? onDelta = null,
        Func<AiToolActivity, Task>? onActivity = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var messages = request.Messages.ToList();
        IReadOnlyList<AiToolDefinition>? tools = request.Tools is { Count: > 0 } ? request.Tools : null;
        var deltaSink = onDelta ?? NoDelta;

        for (var round = 0; round < MaxRounds; round++)
        {
            var result = await _chat
                .StreamCompleteAsync(Snapshot(request, messages, tools), deltaSink, cancellationToken)
                .ConfigureAwait(false);

            if (!result.Ok)
            {
                if (!result.ToolsUnsupported || tools is null)
                {
                    return result;
                }

                // The endpoint cannot do tools: retry this same turn once without them.
                tools = null;
                result = await _chat
                    .StreamCompleteAsync(Snapshot(request, messages, tools), deltaSink, cancellationToken)
                    .ConfigureAwait(false);
                return result.Ok ? MarkToolsUnsupported(result) : result;
            }

            if (result.ToolCalls.Count == 0)
            {
                return result;
            }

            if (round == MaxRounds - 1)
            {
                // No request budget left to send the results back.
                break;
            }

            messages.Add(new AiChatTurn
            {
                Role = "assistant",
                Content = result.Content ?? string.Empty,
                ToolCalls = result.ToolCalls,
            });

            foreach (var call in result.ToolCalls)
            {
                var execution = await ExecuteAsync(call, cancellationToken).ConfigureAwait(false);
                messages.Add(new AiChatTurn
                {
                    Role = "tool",
                    Content = execution.Content,
                    ToolCallId = call.Id,
                });

                if (onActivity is not null)
                {
                    await onActivity(new AiToolActivity(
                        call.Name,
                        execution.Summary,
                        execution.ItemCount,
                        execution.IsError)).ConfigureAwait(false);
                }
            }
        }

        return AiChatResult.Fail(
            $"已达到工具调用轮数上限（{MaxRounds} 轮），仍未得到最终回答，请把问题拆小后重试。");
    }

    private async Task<AiToolExecutionResult> ExecuteAsync(AiToolCall call, CancellationToken cancellationToken)
    {
        try
        {
            return await _executor.ExecuteAsync(call, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A failing tool must not kill the conversation: the model gets the error and can recover.
            return new AiToolExecutionResult(
                $"工具执行失败：{ex.Message}",
                IsError: true,
                ItemCount: 0,
                Summary: "执行失败");
        }
    }

    /// <summary>Copies the request so every round sends its own message snapshot (no shared mutable list).</summary>
    private static AiChatRequest Snapshot(
        AiChatRequest request,
        IReadOnlyList<AiChatTurn> messages,
        IReadOnlyList<AiToolDefinition>? tools) => new()
    {
        ApiUrl = request.ApiUrl,
        ApiKey = request.ApiKey,
        Model = request.Model,
        Messages = messages.ToArray(),
        Tools = tools,
        ReasoningEffort = request.ReasoningEffort,
        Use1MContext = request.Use1MContext,
        Stream = request.Stream,
    };

    private static AiChatResult MarkToolsUnsupported(AiChatResult result) => new()
    {
        Ok = result.Ok,
        Content = result.Content,
        ReasoningContent = result.ReasoningContent,
        Error = result.Error,
        UsedStreaming = result.UsedStreaming,
        ToolCalls = result.ToolCalls,
        ToolsUnsupported = true,
    };
}
