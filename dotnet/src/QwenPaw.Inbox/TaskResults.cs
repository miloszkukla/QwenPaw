using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Inbox;

public sealed record TaskResult(TaskState State, string? Summary = null, JsonElement? Result = null,
    string? Error = null, IReadOnlyList<ChatMessage>? Messages = null);

public sealed partial class InboxStore
{
    private const int InlineBytes = 32 * 1024;

    public TaskRecord Finish(string agentId, string callerSessionId, string taskId, TaskResult result) =>
        Write(db => Finish(db, Owned(db, agentId, callerSessionId, taskId), result));

    private TaskRecord Finish(Database db, TaskRecord current, TaskResult outcome)
    {
        if (current.State != TaskState.Running)
        {
            // Cancellation can race with a worker persisting its last approval prompt.
            CloseDecisions(db, current.TargetAgentId, current.RunId);
            return current;
        }
        if (!Enum.IsDefined(outcome.State) || outcome.State == TaskState.Running)
            throw new ArgumentOutOfRangeException(nameof(outcome));
        var now = Clock.GetUtcNow();
        var summary = outcome.Summary ?? outcome.Error ?? $"Task {outcome.State.ToString().ToLowerInvariant()}";
        var error = outcome.Error is null ? null : Clip(outcome.Error, 2000);
        var result = outcome.Result?.Clone() ?? JsonSerializer.SerializeToElement(new
        {
            status = outcome.State == TaskState.Completed ? "completed" : "failed",
            error = error is null ? null : new { message = error }
        });
        var content = JsonSerializer.SerializeToUtf8Bytes(result);
        var artifacts = Array.Empty<TaskArtifact>();
        if (content.Length > InlineBytes)
        {
            // Fixed logical filename, owned by a foreign key. Never open a client-supplied path.
            db.Execute("INSERT INTO artifacts(task_id, content) VALUES($1, $2)", current.TaskId, content);
            artifacts = [new TaskArtifact("result.json", content.Length, now)];
            result = JsonSerializer.SerializeToElement(new
            {
                status = outcome.State == TaskState.Completed ? "completed" : "failed",
                session_id = current.TargetSessionId,
                error = error is null ? null : new { message = error }
            });
        }
        var task = current with
        {
            State = outcome.State,
            Result = result,
            ResultSummary = Clip(summary, 280),
            Artifacts = artifacts,
            Error = error,
            FinishedAt = now,
            CancelRequestedAt = outcome.State == TaskState.Cancelled ? now : null,
            NotifiedAt = current.NotifyUser ? now : null
        };
        var status = JsonNamingPolicy.SnakeCaseLower.ConvertName(task.State.ToString());
        if (task.RunId is not null)
        {
            CloseDecisions(db, task.TargetAgentId, task.RunId);
            if (outcome.Messages is not null)
                SaveTrace(db, task.CallerAgentId, task.RunId, outcome.Messages, status, error, null);
        }
        if (task.NotifyUser)
        {
            Publish(db, new InboxMessage(task.CallerAgentId, "task", task.TaskId, "task_" + status, status,
                task.Title, task.ResultSummary, task.State == TaskState.Completed ? "info" : "warning",
                task.RunId, task.CallerSessionId, JsonSerializer.SerializeToElement(new
                {
                    task_id = task.TaskId,
                    run_id = task.RunId,
                    session_id = task.CallerSessionId
                })));
        }
        db.Execute("UPDATE tasks SET data = $1, worker = NULL WHERE id = $2", Encode(task), task.TaskId);
        return task;
    }

    public byte[] ReadArtifact(string agentId, string callerSessionId, string taskId, string name = "result.json")
    {
        if (name != "result.json") throw new KeyNotFoundException("Artifact not found.");
        return Read(db => db.Scalar("""
            SELECT a.content FROM artifacts AS a JOIN tasks AS t ON t.id = a.task_id
            WHERE t.agent = $1 AND t.session = $2 AND t.id = $3
            """, agentId, callerSessionId, taskId) as byte[] ?? throw new KeyNotFoundException("Artifact not found."));
    }

    public CancelResult Cancel(string agentId, string callerSessionId, string taskId,
        CancelPolicy policy = CancelPolicy.RequestCancel) => Write(db =>
    {
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        var original = Owned(db, agentId, callerSessionId, taskId);
        var task = Finish(db, original, new TaskResult(TaskState.Cancelled, Error: "Task cancelled"));
        var descendants = new List<TaskRecord>();
        if (policy != CancelPolicy.Abandon)
        {
            // Traverse finished intermediate nodes too. A child may legitimately
            // outlive a parent that was previously cancelled with Abandon.
            var children = db.Query("""
                WITH RECURSIVE tree(id) AS (
                    SELECT $1 UNION SELECT tasks.id FROM tasks JOIN tree ON tasks.parent = tree.id
                    WHERE tasks.agent = $2 AND tasks.session = $3
                )
                SELECT data FROM tasks WHERE id IN (SELECT id FROM tree) AND id <> $1 AND state = 'Running'
                """, row => Decode<TaskRecord>(row.GetString(0)), taskId, agentId, callerSessionId).ToArray();
            foreach (var child in children)
                descendants.Add(Finish(db, child, new TaskResult(TaskState.Cancelled, Error: "Parent task cancelled")));
        }
        return new CancelResult(task, original.State == TaskState.Running, descendants);
    });

    public int ReconcileRunning(Func<TaskRecord, TaskResult?>? recover = null)
    {
        var orphans = Read(db => db.Query("SELECT worker, data FROM tasks WHERE state = 'Running'",
            row => (Worker: row.IsDBNull(0) ? null : row.GetString(0), Data: row.GetString(1)))
            .Where(item => !WorkerAlive(item.Worker)).Select(item => Decode<TaskRecord>(item.Data)).ToArray());
        var changed = 0;
        foreach (var orphan in orphans)
        {
            var result = recover?.Invoke(orphan) ?? new TaskResult(TaskState.Failed, Error: "Process restarted");
            if (Write(db =>
            {
                var current = Owned(db, orphan.CallerAgentId, orphan.CallerSessionId, orphan.TaskId);
                if (current.State != TaskState.Running) return false;
                Finish(db, current, result);
                return true;
            })) changed++;
        }
        return changed;
    }

    public int PurgeExpired(TimeSpan? retention = null)
    {
        var keep = retention ?? TimeSpan.FromDays(7);
        if (keep < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retention));
        var cutoff = Clock.GetUtcNow() - keep;
        return Write(db =>
        {
            var expired = db.Query("SELECT data FROM tasks WHERE state <> 'Running'",
                row => Decode<TaskRecord>(row.GetString(0))).Where(t => t.FinishedAt < cutoff).ToArray();
            foreach (var task in expired)
            {
                db.Execute("DELETE FROM tasks WHERE id = $1", task.TaskId);
                DeleteUnusedTrace(db, task.CallerAgentId, task.RunId);
            }
            return expired.Length;
        });
    }
}
