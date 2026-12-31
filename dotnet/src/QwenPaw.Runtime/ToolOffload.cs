using QwenPaw.Core;

namespace QwenPaw.Runtime;

/// <summary>A move or keep decision can only affect this invocation of an already approved tool.</summary>
public sealed record ForegroundTool(string Id, string RunId, string Name, DateTimeOffset? MoveAt);

public interface IToolOffload
{
    Task<ChatMessage> InvokeAsync(ChatSpec chat, RunInfo run, ToolBinding binding, ToolCall call,
        Action<ForegroundTool?> changed, CancellationToken token);

    ToolBinding? ResultTool(ChatSpec chat, bool canOffload);
}
