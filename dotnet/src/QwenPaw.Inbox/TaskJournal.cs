using System.Globalization;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Inbox;

public sealed partial class InboxStore
{
    private FileStream? _lease;

    private string WorkerId()
    {
        if (_lease is null)
        {
            var name = $"inbox-worker-{Guid.NewGuid():N}.lock";
            _lease = new FileStream(Path.Combine(Root, name), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        }
        return Path.GetFileName(_lease.Name);
    }

    private bool WorkerAlive(string? worker)
    {
        if (worker is null || !worker.StartsWith("inbox-worker-", StringComparison.Ordinal) ||
            !worker.EndsWith(".lock", StringComparison.Ordinal) ||
            worker.Length != 50 || !Guid.TryParseExact(worker.AsSpan(13, 32), "N", out _))
            return false;
        if (_lease is not null && Path.GetFileName(_lease.Name) == worker)
            return true;
        var path = Path.Combine(Root, worker);
        try
        {
            if (new FileInfo(path).LinkTarget is not null)
                return true;
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (FileNotFoundException) { return false; }
        catch (IOException) { return true; }
        File.Delete(path);
        return false;
    }

    private static void ValidateMetadata(JsonElement? metadata)
    {
        if (metadata is not { } value) return;
        if (value.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(value.GetRawText()) > 16384)
            throw new ArgumentException("Task metadata must be a JSON object of at most 16 KiB.");
        int keys = 0;
        void Check(JsonElement part, int depth)
        {
            if (part.ValueKind == JsonValueKind.Object)
            {
                if (depth > 3) throw new ArgumentException("Task metadata is too deeply nested.");
                foreach (var property in part.EnumerateObject())
                {
                    if (++keys > 64) throw new ArgumentException("Too many task metadata fields.");
                    Check(property.Value, depth + 1);
                }
            }
            else if (part.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in part.EnumerateArray()) Check(item, depth);
            }
        }
        Check(value, 1);
    }

    public TaskRecord BeginTask(ChatSpec caller, ChatSpec target, string title,
        string? clientRequestId = null, string? parentTaskId = null, double timeoutSeconds = 3600,
        bool notifyUser = false, JsonElement? metadata = null) =>
        CreateTask(caller, target, title, clientRequestId, parentTaskId, timeoutSeconds, notifyUser, metadata).Record;

    internal (TaskRecord Record, bool Created) CreateTask(ChatSpec caller, ChatSpec target, string title,
        string? clientRequestId, string? parentTaskId, double timeoutSeconds, bool notifyUser, JsonElement? metadata)
    {
        if (!double.IsFinite(timeoutSeconds) || timeoutSeconds <= 0 || timeoutSeconds >= TimeSpan.MaxValue.TotalSeconds)
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds));
        clientRequestId = string.IsNullOrWhiteSpace(clientRequestId) ? null : clientRequestId.Trim();
        if (clientRequestId is { Length: > 200 } || clientRequestId?.Any(char.IsControl) == true)
            throw new ArgumentException("Invalid client request ID.");
        ValidateMetadata(metadata);
        return Write(db =>
        {
            if (clientRequestId is not null)
            {
                var prior = db.Query("""
                    SELECT data FROM tasks WHERE agent = $1 AND session = $2 AND client_id = $3
                    """, row => Decode<TaskRecord>(row.GetString(0)), caller.AgentId, caller.SessionId, clientRequestId)
                    .SingleOrDefault();
                if (prior is not null)
                {
                    if (prior.CallerUserId != caller.UserId || prior.CallerChannel != caller.Channel)
                        throw new UnauthorizedAccessException("Task belongs to another caller.");
                    return (prior, false);
                }
            }
            var parent = parentTaskId is null ? null : Owned(db, caller.AgentId, caller.SessionId, parentTaskId);
            if (parent is not null && (parent.CallerUserId != caller.UserId || parent.CallerChannel != caller.Channel))
                throw new UnauthorizedAccessException("Parent belongs to another caller.");
            if (parent is not null && parent.State != TaskState.Running)
                throw new InvalidOperationException("The parent task has finished.");
            var id = $"task-{Guid.NewGuid():N}";
            var task = new TaskRecord(id, caller.AgentId, caller.SessionId, caller.UserId, caller.Channel,
                target.AgentId, target.SessionId, target.Id, Clip(title.Trim(), 200), parent?.RootTaskId ?? id,
                Clock.GetUtcNow(), timeoutSeconds)
            {
                Metadata = metadata?.Clone(),
                ClientRequestId = clientRequestId,
                ParentTaskId = parent?.TaskId,
                Depth = parent is null ? 0 : parent.Depth + 1,
                NotifyUser = parent is null && notifyUser
            };
            db.Execute("INSERT INTO tasks(worker, data) VALUES($1, $2)", WorkerId(), Encode(task));
            db.Execute("""
                DELETE FROM tasks WHERE seq IN (
                    SELECT seq FROM tasks WHERE state <> 'Running' ORDER BY seq
                    LIMIT (SELECT MAX(0, COUNT(*) - 2000) FROM tasks)
                )
                """);
            return (task, true);
        });
    }

    internal TaskRecord Bind(TaskRecord task, string runId) => Write(db =>
    {
        var current = Owned(db, task.CallerAgentId, task.CallerSessionId, task.TaskId);
        if (current.State != TaskState.Running || current.RunId is not null) return current;
        var bound = current with { RunId = runId };
        db.Execute("UPDATE tasks SET data = $1 WHERE id = $2", Encode(bound), current.TaskId);
        return bound;
    });

    private static TaskRecord Owned(Database db, string agentId, string session, string taskId) =>
        db.Query("SELECT data FROM tasks WHERE agent = $1 AND session = $2 AND id = $3",
            row => Decode<TaskRecord>(row.GetString(0)), agentId, session, taskId).SingleOrDefault()
            ?? throw new KeyNotFoundException("Task not found.");

    public TaskRecord? GetTask(string agentId, string taskId, string? callerSessionId = null) => Read(db => db.Query("""
        SELECT data FROM tasks WHERE agent = $1 AND id = $2 AND ($3 IS NULL OR session = $3)
        """, row => Decode<TaskRecord>(row.GetString(0)), agentId, taskId, callerSessionId).SingleOrDefault());

    public TaskPage Tasks(string agentId, string? callerSessionId = null, TaskState? state = null,
        string? parentTaskId = null, string? rootTaskId = null, int limit = 50, string? cursor = null)
    {
        if (limit is < 0 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        var before = long.MaxValue;
        if (cursor is not null &&
            (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out before) || before <= 0))
            throw new ArgumentException("Invalid task cursor.");
        return Read(db =>
        {
            var page = db.Query("""
                SELECT seq, data FROM tasks WHERE agent = $1 AND ($2 IS NULL OR session = $2)
                  AND ($3 IS NULL OR state = $3) AND ($4 IS NULL OR parent = $4) AND ($5 IS NULL OR root = $5)
                  AND seq < $6 ORDER BY seq DESC LIMIT $7
                """, row => (Seq: row.GetInt64(0), Item: Decode<TaskRecord>(row.GetString(1))),
                agentId, callerSessionId, state?.ToString(), parentTaskId, rootTaskId, before, limit + 1).ToArray();
            var next = limit > 0 && page.Length > limit
                ? page[limit - 1].Seq.ToString(CultureInfo.InvariantCulture) : null;
            return new TaskPage(page.Take(limit).Select(pair => pair.Item).ToArray(), next);
        });
    }

    public async Task<TaskWait> WaitAsync(string agentId, string callerSessionId, IReadOnlyList<string> taskIds,
        bool any = false, double timeoutSeconds = 30, CancellationToken cancellationToken = default)
    {
        if (taskIds.Count is < 1 or > 100 || taskIds.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Specify 1 to 100 task IDs.");
        if (!double.IsFinite(timeoutSeconds) || timeoutSeconds is < 0 or > 60)
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds));
        var ids = taskIds.Distinct().ToArray();
        var start = Clock.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var records = Read(db => ids.Select(id => Owned(db, agentId, callerSessionId, id)).ToArray());
            var terminal = records.Count(r => r.State != TaskState.Running);
            if (any ? terminal > 0 : terminal == records.Length)
                return new TaskWait(records, false);
            var remaining = timeoutSeconds - Clock.GetElapsedTime(start).TotalSeconds;
            if (remaining <= 0)
                return new TaskWait(records, true);
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(remaining, 0.1)), Clock, cancellationToken).ConfigureAwait(false);
        }
    }
}
