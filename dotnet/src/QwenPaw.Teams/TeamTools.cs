using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Runtime;

namespace QwenPaw.Teams;

public sealed partial class TeamService
{
    private static readonly string[] WorkerFields = ["task", "fork", "timeout", "allowed_tools", "skills", "client_request_id"];

    private static object Property(string field) => field switch
    {
        "timeout" or "task_timeout" => new { type = "number" },
        "limit" or "offset" => new { type = "integer" },
        "fork" or "background" => new { type = "boolean" },
        "allowed_tools" or "skills" or "task_ids" => new { type = "array", items = new { type = "string" } },
        "batch" => new { type = "array", maxItems = MaxBatchSize, items = Schema(WorkerFields, ["task"]) },
        "metadata" => new { type = "object" },
        _ => new { type = "string" }
    };

    private static object Schema(string[] fields, string[] required) => new
    {
        type = "object",
        properties = fields.ToDictionary(f => f, Property),
        required,
        additionalProperties = false
    };

    private static readonly ToolDefinition[] Catalog =
    [
        Definition("chat_with_agent", "Ask a different local agent and wait for a reply. Reuse its session_id to continue.",
            true, ["to_agent", "text", "session_id", "timeout"], ["to_agent", "text"]),
        Definition("submit_to_agent", "Send work to a different local agent and return a task ID.",
            true, ["to_agent", "text", "session_id", "task_timeout", "metadata", "client_request_id"], ["to_agent", "text"]),
        Definition("spawn_subagent", "Use a fresh worker in this agent's workspace. Fork copies recent visible dialogue. " +
            "Pass task or a batch of 1–10 background workers. Empty allowed_tools disables tools.",
            true, [.. WorkerFields, "background", "batch"], []),
        Definition("check_agent_task", "Inspect progress or retrieve a completed result. Use offset to read more.",
            false, ["task_id", "offset", "limit"], ["task_id"]),
        Definition("list_agent_tasks", "List tasks belonging to this chat. Filter by state or parent.",
            false, ["state", "parent_task_id", "limit", "cursor"], []),
        Definition("wait_agent_tasks", "Wait for any or all specified tasks for up to 60 seconds.",
            false, ["task_ids", "mode", "timeout"], ["task_ids"]),
        Definition("cancel_agent_task", "Cancel a task. Cascade modes are request_cancel, terminate and abandon.",
            true, ["task_id", "cascade"], ["task_id"])
    ];

    private static ToolDefinition Definition(string name, string description, bool approval, string[] fields, string[] required)
        => new(name, description, JsonSerializer.Serialize(Schema(fields, required)), approval);

    /// <summary>Bind only to interactive top-level chats. PawRuntime enforces approval before invoking these callbacks.</summary>
    public IReadOnlyList<ToolBinding> Bind(ChatSpec caller)
    {
        if (IsChild(caller) || caller.Archived) return [];
        var owner = Owner(caller);
        return Catalog.Select(definition =>
        {
            using var schema = JsonDocument.Parse(definition.Schema);
            var fields = schema.RootElement.GetProperty("properties").EnumerateObject().Select(f => f.Name).ToArray();
            return new ToolBinding(definition, async (call, token) =>
            {
                ChatMessage Error(string message) => new(Role.Tool, message, ToolCallId: call.Id,
                    ToolName: definition.Name, IsError: true);
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (call.Name != definition.Name || Owner(Caller(caller.Id)) != owner)
                        return Error("The tool or caller changed.");
                    var args = new ToolArguments(call.Arguments, fields);
                    var answer = await ExecuteAsync(caller.Id, call.Name, args, token).ConfigureAwait(false);
                    return answer with { ToolCallId = call.Id, ToolName = call.Name };
                }
                catch (JsonException) { return Error("Invalid JSON tool arguments."); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Error("This workspace or conversation is unavailable.");
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                                           KeyNotFoundException or TimeoutException)
                {
                    return Error(ex.Message);
                }
            });
        }).ToArray();
    }

    private async Task<ChatMessage> ExecuteAsync(string caller, string name, ToolArguments args, CancellationToken token)
    {
        switch (name)
        {
            case "chat_with_agent":
                return Answer(await ChatAsync(caller, new(args.Required("to_agent"), args.Required("text"),
                    args.Optional("session_id"), args.Number("timeout")), token).ConfigureAwait(false));
            case "submit_to_agent":
                return Text(Header(Submit(caller, new(args.Required("to_agent"), args.Required("text"),
                    args.Optional("session_id"), args.Number("task_timeout"), args.Optional("client_request_id"),
                    args.Get("metadata")))));
            case "spawn_subagent":
                if (args.Array("batch") is { } batch)
                {
                    if (!string.IsNullOrWhiteSpace(args.Optional("task")))
                        throw new ArgumentException("Use an empty task with batch.");
                    var work = batch.Select(item => new ToolArguments(item, WorkerFields).Worker()).ToArray();
                    var results = await SpawnBatchAsync(caller, work, token).ConfigureAwait(false);
                    var lines = results.Select(r => $"[{r.Index + 1}/{results.Count}] " +
                        (r.Task == null ? $"ERROR: {r.Error}" : Header(r.Task)));
                    return Text(string.Join("\n\n", lines), results.All(r => r.Task == null));
                }
                var worker = args.Worker();
                return args.Flag("background") ? Text(Header(Spawn(caller, worker))) :
                    Answer(await RunSubagentAsync(caller, worker, token).ConfigureAwait(false));
            case "check_agent_task":
                var id = args.Required("task_id");
                var reply = Retrieve(caller, id);
                if (reply.Task.State != TaskState.Running)
                    return Answer(reply, args.Integer("offset", 0), args.Integer("limit", 16000));
                var progress = Progress(caller, id);
                return Text($"{Header(reply.Task)}\n{progress.CompletedTools} tools completed\n{progress.Status}\n{progress.Preview}".TrimEnd());
            case "list_agent_tasks":
                var page = List(caller, State(args.Optional("state")), args.Optional("parent_task_id"),
                    args.Integer("limit", 20), args.Optional("cursor"));
                var cursor = page.NextCursor == null ? "" : $"\n[NEXT_CURSOR: {page.NextCursor}]";
                return Text(Summaries(page.Tasks) + cursor);
            case "wait_agent_tasks":
                var mode = args.Optional("mode") ?? "all";
                if (mode is not ("all" or "any")) throw new ArgumentException("Use all or any for mode.");
                var wait = await WaitAsync(caller, args.Names("task_ids") ?? [], mode == "any",
                    args.Number("timeout") ?? 30, token).ConfigureAwait(false);
                return Text((wait.TimedOut ? "Wait timed out. Tasks continue.\n" : "") + Summaries(wait.Tasks));
            case "cancel_agent_task":
                var policy = args.Optional("cascade") switch
                {
                    null or "request_cancel" => CancelPolicy.RequestCancel,
                    "terminate" => CancelPolicy.Terminate,
                    "abandon" => CancelPolicy.Abandon,
                    _ => throw new ArgumentException("Invalid cancellation policy.")
                };
                var cancelled = await CancelAsync(caller, args.Required("task_id"), policy, token).ConfigureAwait(false);
                return Text(Header(cancelled.Task) + $"\nCancelled descendants: {cancelled.Descendants.Count}");
            default:
                throw new ArgumentException("Unknown team tool.");
        }
    }

    private static TaskState? State(string? value) => value switch
    {
        null or "" => null,
        "running" => TaskState.Running,
        "completed" => TaskState.Completed,
        "failed" => TaskState.Failed,
        "timed_out" => TaskState.TimedOut,
        "cancelled" => TaskState.Cancelled,
        _ => throw new ArgumentException("Invalid task state.")
    };

    private static string Header(TaskRecord task)
    {
        var state = JsonNamingPolicy.SnakeCaseLower.ConvertName(task.State.ToString());
        var header = $"[TASK_ID: {task.TaskId}]\n[SESSION: {task.TargetSessionId}]\n[STATUS: {state}]";
        if (task.Metadata is { } stamp && stamp.TryGetProperty("metadata", out var extra) &&
            extra.ValueKind == JsonValueKind.Object)
            header += $"\n[METADATA: {QwenPaw.Scroll.TextBounds.Clip(extra.GetRawText(), 1000)}]";
        return header;
    }

    private static string Summaries(IReadOnlyList<TaskRecord> tasks) => tasks.Count == 0 ? "No tasks." :
        string.Join("\n\n", tasks.Select(task => $"{Header(task)}\n{task.Title}\n{task.ResultSummary ?? task.Error}".TrimEnd()));

    private static ChatMessage Answer(TeamReply result, int offset = 0, int limit = 16000)
    {
        var body = result.Text ?? result.Task.Error ?? "";
        if (limit is < 2 or > 32000 || offset > body.Length ||
            offset < body.Length && char.IsLowSurrogate(body[offset]))
            throw new ArgumentException("Invalid result offset or limit.");
        var length = Math.Min(limit, body.Length - offset);
        if (length > 0 && char.IsHighSurrogate(body[offset + length - 1])) length--;
        var end = offset + length;
        var next = end < body.Length ? $"\n[NEXT_OFFSET: {end}]" : "";
        return Text(Header(result.Task) + "\n" + body[offset..end] + next, result.Task.State != TaskState.Completed);
    }

    private static ChatMessage Text(string body, bool error = false) => new(Role.Tool, body, IsError: error);
}
