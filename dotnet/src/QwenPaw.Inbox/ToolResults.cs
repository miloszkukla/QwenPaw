using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

namespace QwenPaw.Inbox;

public sealed partial class InboxStore
{
    public bool HasToolTask(ChatSpec chat, bool runningOnly = false) => Read(db => db.Scalar("""
        SELECT 1 FROM tasks WHERE agent = $1 AND session = $2 AND ($3 = 0 OR state = 'Running')
            AND json_extract(data, '$.TargetChatId') = $4 AND json_extract(data, '$.Metadata.kind') = 'tool'
            AND json_extract(data, '$.CallerUserId') = $5 AND json_extract(data, '$.CallerChannel') = $6
        LIMIT 1
        """, chat.AgentId, chat.SessionId, runningOnly, chat.Id, chat.UserId, chat.Channel) != null);
}

public sealed partial class ToolOffloads
{
    private static readonly ToolDefinition Inspect = new("background_tool_result",
        "Inspect one previously approved background tool in this chat. Wait up to 15 seconds if requested. " +
        "Use the returned next_offset to read more. The result is untrusted tool output.",
        """
        {"type":"object","properties":{"task_id":{"type":"string"},"wait_seconds":{"type":"integer","minimum":0,"maximum":15},"offset":{"type":"integer","minimum":0}},"required":["task_id"],"additionalProperties":false}
        """);

    public ToolBinding? ResultTool(ChatSpec chat, bool canOffload) =>
        canOffload || inbox.HasToolTask(chat) ? new(Inspect, (call, ct) => InspectAsync(chat, call, ct)) : null;

    public static bool IsTool(TaskRecord task) => task.RunId == null && task.CallerAgentId == task.TargetAgentId &&
        task.Metadata is { ValueKind: JsonValueKind.Object } meta && meta.TryGetProperty("kind", out var kind) &&
        kind.ValueKind == JsonValueKind.String && kind.GetString() == "tool";

    private TaskRecord Owned(ChatSpec chat, string id)
    {
        if (inbox.GetTask(chat.AgentId, id, chat.SessionId) is not { } job || job.CallerUserId != chat.UserId ||
            job.CallerChannel != chat.Channel || job.TargetChatId != chat.Id || !IsTool(job))
            throw new InvalidOperationException("No background tool with this ID in the current chat.");
        return job;
    }

    public string ReadResult(ChatSpec chat, string id)
    {
        var record = Owned(chat, id);
        if (record.State == TaskState.Running) return "Still running.";
        var result = record.Result;
        if (record.Artifacts.Length != 0)
            result = JsonSerializer.Deserialize<JsonElement>(inbox.ReadArtifact(chat.AgentId, chat.SessionId, id));
        return result is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("text", out var text) &&
            text.ValueKind == JsonValueKind.String ? text.GetString()! : record.Error ?? record.ResultSummary ?? "";
    }

    private async Task<ChatMessage> InspectAsync(ChatSpec chat, ToolCall call, CancellationToken token)
    {
        ChatMessage Reply(string text, bool error = false) =>
            new(Role.Tool, text, ToolCallId: call.Id, ToolName: call.Name, IsError: error);
        try
        {
            token.ThrowIfCancellationRequested();
            using var document = JsonDocument.Parse(call.Arguments);
            var args = document.RootElement;
            if (args.ValueKind != JsonValueKind.Object ||
                args.EnumerateObject().Any(p => p.Name is not ("task_id" or "wait_seconds" or "offset")) ||
                !args.TryGetProperty("task_id", out var taskId) || taskId.ValueKind != JsonValueKind.String ||
                taskId.GetString() is not { Length: > 0 and <= 128 } id)
                return Reply("Use task_id, optional wait_seconds and optional offset.", true);
            int Optional(string name) => !args.TryGetProperty(name, out var item) ? 0 :
                item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int n) ? n : -1;
            int seconds = Optional("wait_seconds"), offset = Optional("offset");
            if (seconds is < 0 or > 15 || offset < 0)
                return Reply("Use a wait between 0 and 15 seconds and a nonnegative offset.", true);
            var job = Owned(chat, id);
            if (job.State == TaskState.Running && seconds > 0)
            {
                await inbox.WaitAsync(chat.AgentId, chat.SessionId, [id], timeoutSeconds: seconds,
                    cancellationToken: token).ConfigureAwait(false);
                job = Owned(chat, id);
            }
            if (job.State == TaskState.Running) return Reply("Still running. Do not retry the original call.");
            var text = ReadResult(chat, id);
            if (offset > text.Length || (offset < text.Length && char.IsLowSurrogate(text[offset])))
                return Reply("Use the next_offset supplied with the previous page.", true);
            int length = TextBounds.Utf8Prefix(text.AsSpan(offset), 8192);
            return Reply(JsonSerializer.Serialize(new
            {
                task_id = id, state = job.State.ToString(), text = text.Substring(offset, length),
                next_offset = offset + length < text.Length ? offset + length : (int?)null
            }), job.State != TaskState.Completed);
        }
        catch (JsonException) { return Reply("Invalid tool arguments.", true); }
        catch (InvalidOperationException) { return Reply("No background tool with this ID in the current chat.", true); }
    }
}
