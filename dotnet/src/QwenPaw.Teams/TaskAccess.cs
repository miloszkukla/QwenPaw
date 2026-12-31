using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Scroll;

namespace QwenPaw.Teams;

public sealed partial class TeamService
{
    private static KeyNotFoundException Missing() => new("No matching task for this conversation.");

    private static bool Owned(ChatSpec caller, TaskRecord task) =>
        task.CallerAgentId == caller.AgentId && task.CallerSessionId == caller.SessionId &&
        task.CallerUserId == caller.UserId && task.CallerChannel == caller.Channel &&
        task.Metadata is { ValueKind: JsonValueKind.Object } meta &&
        meta.TryGetProperty("team_owner", out var owner) && owner.ValueKind == JsonValueKind.String &&
        owner.GetString() == Owner(caller) && meta.TryGetProperty("team_kind", out var kind) &&
        kind.ValueKind == JsonValueKind.String && kind.GetString() is AgentSource or WorkerSource;

    private IEnumerable<TaskRecord> Records(ChatSpec caller, TaskState? state = null)
    {
        string? cursor = null;
        do
        {
            var page = Inbox.Tasks(caller.AgentId, caller.SessionId, state, cursor: cursor, limit: 200);
            foreach (var task in page.Tasks) yield return task;
            cursor = page.NextCursor;
        } while (cursor != null);
    }

    private TaskRecord Require(ChatSpec caller, string taskId)
    {
        var task = Inbox.GetTask(caller.AgentId, taskId, caller.SessionId);
        return task != null && Owned(caller, task) ? task : throw Missing();
    }

    public TaskRecord Get(string callerChatId, string taskId) => Require(Caller(callerChatId), taskId);

    public TaskPage List(string callerChatId, TaskState? state = null, string? parentTaskId = null, int limit = 20,
        string? cursor = null)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var caller = Caller(callerChatId);
        if (parentTaskId != null) Require(caller, parentTaskId);
        var tasks = new List<TaskRecord>();
        do
        {
            var page = Inbox.Tasks(caller.AgentId, caller.SessionId, state, parentTaskId,
                limit: limit - tasks.Count, cursor: cursor);
            tasks.AddRange(page.Tasks.Where(t => Owned(caller, t)));
            cursor = page.NextCursor;
        } while (cursor != null && tasks.Count < limit);
        return new(tasks, cursor);
    }

    public TeamProgress Progress(string callerChatId, string taskId)
    {
        var task = Get(callerChatId, taskId);
        var snapshot = _runtime.Find(task.TargetChatId)?.Snapshot;
        if (task.State != TaskState.Running || snapshot?.Info.Id != task.RunId) snapshot = null;
        var rows = task.RunId == null ? [] : _store.Messages(task.TargetChatId, task.RunId, limit: 1000);
        var response = snapshot?.Partial ?? rows.LastOrDefault(r => r.Message.Role == Role.Assistant)?.Message;
        var preview = task.State != TaskState.Running ? task.ResultSummary :
            response == null ? null : TextBounds.Clip(EvictionIndex.VisibleText(response), 512);
        return new(task.TaskId, task.State, snapshot?.Status, preview,
            rows.Count(r => r.Message.Role == Role.Tool), task.CreatedAt, task.CreatedAt.AddSeconds(task.TimeoutSeconds));
    }

    public TeamReply Retrieve(string callerChatId, string taskId)
    {
        var task = Get(callerChatId, taskId);
        if (task.State != TaskState.Completed) return new(task, null);
        if (task.Artifacts.Length != 0)
        {
            var bytes = Inbox.ReadArtifact(task.CallerAgentId, task.CallerSessionId, task.TaskId);
            using var result = JsonDocument.Parse(bytes);
            return new(task, ResponseText(result.RootElement) ?? task.ResultSummary);
        }
        return new(task, ResponseText(task.Result) ?? task.ResultSummary);
    }

    private static string? ResponseText(JsonElement? response)
    {
        if (response is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array) return null;
        var text = new List<string>();
        foreach (var message in output.EnumerateArray())
        {
            if (!message.TryGetProperty("role", out var role) || role.GetString() != "assistant" ||
                !message.TryGetProperty("content", out var blocks)) continue;
            foreach (var block in blocks.EnumerateArray())
                if (block.TryGetProperty("text", out var item) && item.GetString() is { } content)
                    text.Add(content);
        }
        return text.Count == 0 ? null : string.Join('\n', text);
    }

    public Task<TaskWait> WaitAsync(string callerChatId, IReadOnlyList<string> taskIds, bool any = false,
        double timeoutSeconds = 30, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (taskIds.Count is < 1 or > 100) throw new ArgumentException("Specify 1 to 100 task IDs.");
        var caller = Caller(callerChatId);
        var ids = taskIds.ToArray();
        foreach (var id in ids) Require(caller, id);
        return Inbox.WaitAsync(caller.AgentId, caller.SessionId, ids, any, timeoutSeconds, cancellationToken);
    }

    public Task<CancelResult> CancelAsync(string callerChatId, string taskId,
        CancelPolicy policy = CancelPolicy.RequestCancel, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var task = Get(callerChatId, taskId);
        return _tasks.CancelAsync(task.CallerAgentId, task.CallerSessionId, task.TaskId, policy, cancellationToken);
    }

    private async Task<TeamReply> ForegroundAsync(string callerChatId, TaskRecord task, CancellationToken token)
    {
        try
        {
            while (true)
            {
                var result = await Inbox.WaitAsync(task.CallerAgentId, task.CallerSessionId, [task.TaskId],
                    timeoutSeconds: 30, cancellationToken: token).ConfigureAwait(false);
                if (!result.TimedOut) return Retrieve(callerChatId, task.TaskId);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The caller may have already been deleted. Use the initially authorized immutable task identity.
            await _tasks.CancelAsync(task.CallerAgentId, task.CallerSessionId, task.TaskId,
                CancelPolicy.Terminate, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}
