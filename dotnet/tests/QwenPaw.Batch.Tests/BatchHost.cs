using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Batch.Tests;

internal sealed class BatchHost
{
    internal static CancellationToken Token => TestContext.Current.CancellationToken;
    internal List<ToolCall> Calls { get; } = [];
    internal ExecuteTool Dispatch { get; set; } = (call, _) => Task.FromResult(new ChatMessage(Role.Tool, call.Arguments,
        ToolCallId: call.Id, ToolName: call.Name));

    internal Task<ChatMessage> RunAsync(string json, CancellationToken token = default) =>
        ToolBatch.ExecuteAsync(new("outer", ToolBatch.Name, json), InvokeAsync, token);

    internal async Task<JsonElement> RunJsonAsync(string json)
    {
        var result = await RunAsync(json, Token);
        Assert.Equal(Role.Tool, result.Role);
        Assert.Equal("outer", result.ToolCallId);
        Assert.Equal(ToolBatch.Name, result.ToolName);
        var body = JsonElement.Parse(result.Text);
        Assert.Equal(result.IsError, !body.GetProperty("ok").GetBoolean());
        return body;
    }

    private Task<ChatMessage> InvokeAsync(ToolCall call, CancellationToken token)
    {
        Calls.Add(call);
        return Dispatch(call, token);
    }
}
