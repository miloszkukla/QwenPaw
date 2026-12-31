using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Batch;

public static class ToolBatch
{
    public const string Name = "run_tool_batch";
    public const int MaxActions = 50;
    public const int MaxSteps = 500;
    private static readonly AsyncLocal<bool> Executing = new();

    public static ToolDefinition Definition { get; } = new(Name,
        "Run up to 50 sequential actions, each with tool_name and arguments, or load a workspace JSON file. " +
        "Use ${args.key}, ${steps.0.text} and ${vars.name}. Control steps are set_var(expr), label(name), " +
        "and goto(label, condition). Each real tool still needs its usual approval.",
        """
        {"type":"object","properties":{
          "actions":{"anyOf":[{"type":"array","minItems":1,"maxItems":50,"items":{"type":"object"}},{"type":"string"}]},
          "file_path":{"type":"string","description":"Workspace-relative .json file, instead of actions."},
          "args":{"anyOf":[{"type":"object"},{"type":"string"}]},
          "stop_on_error":{"type":"boolean","default":true},
          "last_only":{"type":"boolean","default":false},
          "maxstep":{"type":"integer","minimum":1,"maximum":500,"default":500}
        },"additionalProperties":false}
        """);

    public static async Task<ChatMessage> ExecuteAsync(ToolCall call, ExecuteTool dispatch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(dispatch);
        cancellationToken.ThrowIfCancellationRequested();
        ChatMessage Failed(string error) => new(Role.Tool, JsonSerializer.Serialize(new { ok = false, error }),
            ToolCallId: call.Id, ToolName: Name, IsError: true);

        if (call.Name != Name || string.IsNullOrWhiteSpace(call.Id)) return Failed("Invalid batch tool call.");
        if (Executing.Value) return Failed("Recursive run_tool_batch is not allowed.");
        Executing.Value = true;
        try
        {
            var plan = await BatchPlan.ReadAsync(call.Arguments, dispatch, cancellationToken).ConfigureAwait(false);
            return await new Execution(plan, dispatch).RunAsync(call.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (BatchError ex) { return Failed(ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            return Failed("Invalid batch JSON, field type or nesting depth.");
        }
        finally { Executing.Value = false; }
    }

    internal static async Task<ChatMessage> InvokeAsync(string tool, string arguments, ExecuteTool dispatch,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var child = new ToolCall("batch_" + Guid.NewGuid().ToString("N"), tool, arguments);
        ChatMessage? reply;
        try { reply = await dispatch(child, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            throw new BatchError("The host could not complete this tool call.");
        }
        token.ThrowIfCancellationRequested();
        if (reply == null || reply.Role != Role.Tool || reply.IsPartial || reply.Text == null ||
            reply.ToolCallId != null && reply.ToolCallId != child.Id ||
            reply.ToolName != null && reply.ToolName != child.Name)
            throw new BatchError("The host returned an incomplete or mismatched tool result.", fatal: true);
        if (reply.Text.Length > BatchPlan.MaxBytes || Encoding.UTF8.GetByteCount(reply.Text) > BatchPlan.MaxBytes)
            throw new BatchError("Tool response exceeds 256 KiB.", fatal: true);
        return reply;
    }
}
