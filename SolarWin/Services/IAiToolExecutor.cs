using SolarWin.Helpers;

namespace SolarWin.Services;

/// <summary>One read-only local tool result, already formatted as the text handed back to the model.</summary>
public sealed record AiToolExecutionResult(string Content, bool IsError, int ItemCount, string Summary);

/// <summary>One line of tool activity shown in the conversation (e.g. "已检索：搜索「露营」→ 3 条").</summary>
public sealed record AiToolActivity(string ToolName, string Summary, int ItemCount, bool IsError);

/// <summary>Runs the local tools the model asks for. Implementations are read-only by contract.</summary>
public interface IAiToolExecutor
{
    Task<AiToolExecutionResult> ExecuteAsync(AiToolCall call, CancellationToken cancellationToken = default);
}
