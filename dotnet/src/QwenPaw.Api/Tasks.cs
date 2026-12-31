using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using QwenPaw.Inbox;

namespace QwenPaw.Api;

public sealed partial class PawApi
{
    private void MapTasks(RouteGroupBuilder group, BackgroundTasks tasks)
    {
        var routes = group.MapGroup("/console/chat");
        var journal = tasks.Inbox;
        routes.MapPost("/task", (HttpContext context, JsonElement body) => Submit(context, body, tasks));
        routes.MapGet("/task/{id}", (HttpContext context, string id, string? caller_session_id) =>
            TaskView(OwnedTask(context, journal, id, caller_session_id), detail: true));
        routes.MapGet("/task/{id}/artifacts/{name}",
            (HttpContext context, string id, string name, string caller_session_id) =>
                Results.File(journal.ReadArtifact(Agent(context).Id, caller_session_id, id, name),
                    "application/json", "result.json"));
        routes.MapGet("/task/{id}/events", (HttpContext context, string id, string caller_session_id) =>
            TaskEvents(context, journal, OwnedTask(context, journal, id, caller_session_id)));
        routes.MapGet("/tasks", (HttpContext context, string caller_session_id, string? state, string? parent_task_id,
            string? root_task_id, int? limit, string? cursor) =>
        {
            var filter = state is null ? (TaskState?)null : Enum.GetValues<TaskState>().Cast<TaskState?>()
                .SingleOrDefault(item => JsonNamingPolicy.SnakeCaseLower.ConvertName(item.ToString()!) == state)
                ?? throw new Fault(400, "Invalid task state.");
            var page = journal.Tasks(Agent(context).Id, caller_session_id, filter, parent_task_id, root_task_id,
                limit ?? 50, cursor);
            return new { tasks = page.Tasks.Select(task => TaskView(task)), page.NextCursor };
        });
        routes.MapPost("/tasks/wait", async (HttpContext context, JsonElement body) =>
        {
            var session = Required(body, "caller_session_id");
            var mode = Field(body, "mode") ?? "all";
            if (mode is not ("any" or "all")) throw new Fault(400, "Wait for any or all tasks.");
            var result = await journal.WaitAsync(Agent(context).Id, session, Strings(body, "task_ids", 100),
                mode == "any", Seconds(body, 30), context.RequestAborted);
            return new
            {
                mode,
                satisfied = !result.TimedOut,
                result.TimedOut,
                tasks = result.Tasks.Select(task => TaskView(task))
            };
        });
        routes.MapPost("/task/{id}/cancel", async (HttpContext context, string id, string caller_session_id,
            string? cascade) =>
        {
            var policy = cascade switch
            {
                null or "request_cancel" => CancelPolicy.RequestCancel,
                "abandon" => CancelPolicy.Abandon,
                "terminate" => CancelPolicy.Terminate,
                _ => throw new Fault(400, "Invalid cancellation policy.")
            };
            var result = await tasks.CancelAsync(Agent(context).Id, caller_session_id, id, policy, context.RequestAborted);
            return new
            {
                task_id = id,
                result.Task.State,
                result.Cancelled,
                cascade = policy,
                descendants = result.Descendants.Select(task => new { task.TaskId, task.State })
            };
        });
    }

    private static double Seconds(JsonElement body, int fallback)
    {
        if (!body.TryGetProperty("timeout", out var value) || value.ValueKind == JsonValueKind.Null)
            return fallback;
        var raw = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            double.IsFinite(seconds) ? seconds : throw new Fault(400, "Invalid timeout.");
    }

    private object Submit(HttpContext context, JsonElement body, BackgroundTasks tasks)
    {
        var agent = Agent(context);
        var input = ReadInput(body);
        var timeout = Math.Truncate(Seconds(body, 3600));
        if (timeout <= 0 || timeout >= TimeSpan.MaxValue.TotalSeconds)
            throw new Fault(400, "Use a positive timeout in seconds.");
        if (Field(body, "caller_agent_id") is { } owner && owner != agent.Id)
            throw new Fault(403, "Use the selected agent.");
        var session = Field(body, "session_id");
        var user = Field(body, "user_id");
        var channel = Field(body, "channel");
        var target = (Field(body, "expected_chat_id") ?? Field(body, "chat_id")) is { } id
            ? Chat(context, id) : ResolveChat(agent.Id, session ?? "default", user ?? "default", channel ?? "console");
        if (session is not null && session != target.SessionId || user is not null && user != target.UserId ||
            channel is not null && channel != target.Channel)
            throw new Fault(404, "Chat not found.");
        var callerSession = Field(body, "caller_session_id") ?? target.SessionId;
        var caller = callerSession == target.SessionId ? target :
            _store.FindChat(agent.Id, callerSession, target.UserId, target.Channel)
            ?? throw new Fault(404, "Caller chat not found.");
        JsonElement? metadata = body.TryGetProperty("metadata", out var value) && value.ValueKind != JsonValueKind.Null
            ? value : null;
        var parent = Field(body, "parent_task_id", 200);
        var task = tasks.Submit(caller.Id, target.Id, input.Text, input.Attachments, Field(body, "title"),
            Field(body, "client_request_id", 200), parent, timeout, notifyUser: parent is null,
            metadata: metadata, interactive: parent is null);
        return new { task.TaskId, timeout = task.TimeoutSeconds };
    }

    private TaskRecord OwnedTask(HttpContext context, InboxStore inbox, string id, string? session) =>
        inbox.GetTask(Agent(context).Id, id, session) ?? throw new Fault(404, "Task not found.");

    private static object TaskView(TaskRecord task, bool detail = false) => new
    {
        task.TaskId,
        task.ClientRequestId,
        task.ParentTaskId,
        task.RootTaskId,
        task.Depth,
        task.Title,
        task.Metadata,
        task.State,
        task.ResultSummary,
        error = task.Error is null ? null : new { message = task.Error },
        artifacts = task.Artifacts.Select(item => new { item.Name, item.Size, created_at = Timestamp(item.CreatedAt) }),
        timeout_s = task.TimeoutSeconds,
        created_at = Timestamp(task.CreatedAt),
        started_at = Timestamp(task.CreatedAt),
        finished_at = task.FinishedAt is { } finished ? Timestamp(finished) : (double?)null,
        cancel_requested_at = task.CancelRequestedAt is { } cancel ? Timestamp(cancel) : (double?)null,
        notified_at = task.NotifiedAt is { } notified ? Timestamp(notified) : (double?)null,
        status = detail ? (task.State == TaskState.Running ? "running" : "finished") : null,
        result = detail ? task.Result : null
    };

    private static async Task TaskEvents(HttpContext context, InboxStore inbox, TaskRecord task)
    {
        var response = context.Response;
        var token = context.RequestAborted;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers["X-Accel-Buffering"] = "no";
        async Task Emit(string name, object value)
        {
            await response.WriteAsync($"event: {name}\ndata: {JsonSerializer.Serialize(value, Wire)}\n\n", token);
            await response.Body.FlushAsync(token);
        }
        await Emit("state", TaskView(task));
        while (task.State == TaskState.Running)
        {
            var result = await inbox.WaitAsync(task.CallerAgentId, task.CallerSessionId, [task.TaskId],
                timeoutSeconds: 15, cancellationToken: token);
            task = result.Tasks.Single();
            if (result.TimedOut)
            {
                await response.WriteAsync(": ping\n\n", token);
                await response.Body.FlushAsync(token);
            }
            else
                await Emit("state", TaskView(task));
        }
        await Emit("end", new { task.TaskId, task.State });
    }
}
