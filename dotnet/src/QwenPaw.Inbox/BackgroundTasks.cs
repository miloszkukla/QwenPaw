using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Inbox;

/// <summary>Runs work on PawRuntime. Durable task state always wins over a late provider response.</summary>
public sealed class BackgroundTasks : IAsyncDisposable
{
    private sealed record Work(TaskRecord Record, LiveRun Live)
    {
        public Task Tracking { get; set; } = Task.CompletedTask;
    }

    private readonly PawStore _store;
    private readonly PawRuntime _runtime;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Work> _active = [];
    private bool _disposed;
    public InboxStore Inbox { get; }

    public BackgroundTasks(InboxStore inbox, PawStore store, PawRuntime runtime)
    {
        Inbox = inbox;
        _store = store;
        _runtime = runtime;
        inbox.ReconcileRunning(task => task.RunId is { } id && store.GetRun(id) is { } info &&
            info.ChatId == task.TargetChatId && info.State is RunState.Completed or RunState.Failed or RunState.Cancelled
                ? Result(info) : null);
        inbox.PurgeExpired();
    }

    public TaskRecord Submit(string callerChatId, string targetChatId, string prompt, Attachment[]? attachments = null,
        string? title = null, string? clientRequestId = null, string? parentTaskId = null,
        double timeoutSeconds = 3600, bool notifyUser = false, JsonElement? metadata = null, bool interactive = false,
        string[]? allowedTools = null, bool includeWorkspaceContext = true)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var caller = _store.GetChat(callerChatId) ?? throw new KeyNotFoundException("Caller chat not found.");
            var target = _store.GetChat(targetChatId) ?? throw new KeyNotFoundException("Target chat not found.");
            var (task, created) = Inbox.CreateTask(caller, target, title ?? prompt, clientRequestId, parentTaskId,
                timeoutSeconds, notifyUser, metadata);
            if (!created) return task;
            LiveRun? live = null;
            try
            {
                live = _runtime.Start(target.Id, prompt, attachments,
                    new RunOptions(Interactive: interactive, AllowDelegation: false, AllowedTools: allowedTools,
                        IncludeWorkspaceContext: includeWorkspaceContext));
                task = Inbox.Bind(task, live.Snapshot.Info.Id);
                if (task.State != TaskState.Running)
                {
                    _runtime.Stop(target.Id, live.Snapshot.Info.Id);
                    return task;
                }
                var work = new Work(task, live);
                _active.Add(task.TaskId, work);
                work.Tracking = Task.Run(() => TrackAsync(work));
                return task;
            }
            catch
            {
                if (live is not null) _runtime.Stop(target.Id, live.Snapshot.Info.Id);
                Inbox.Finish(task.CallerAgentId, task.CallerSessionId, task.TaskId,
                    new TaskResult(TaskState.Failed, Error: "Could not start background run."));
                throw;
            }
        }
    }

    public bool Decide(ToolApproval approval, bool approved)
    {
        var chat = _store.GetChat(approval.ChatId);
        if (chat?.AgentId != approval.AgentId || _runtime.Find(chat.Id)?.Snapshot.Approval != approval)
            return false;
        if (approval.LocalOnly) return _runtime.Decide(chat.Id, approval.RunId, approval.Id, approved);
        Inbox.RequestApproval(approval, chat.SessionId);
        return Inbox.ResolveDecision(chat.AgentId, approval.Id, approved ? DecisionState.Approved : DecisionState.Denied,
            () => _runtime.Decide(chat.Id, approval.RunId, approval.Id, approved));
    }

    private async Task TrackAsync(Work work)
    {
        var (task, live) = work;
        try
        {
            string? pending = null;
            while (!live.Completion.IsCompleted)
            {
                var progress = live.Snapshot;
                if (progress.Approval is { } approval && pending != approval.Id)
                {
                    Inbox.RequestApproval(approval, task.TargetSessionId);
                    pending = approval.Id;
                }
                var remaining = task.TimeoutSeconds - (Inbox.Clock.GetUtcNow() - task.CreatedAt).TotalSeconds;
                if (remaining <= 0)
                {
                    Inbox.Finish(task.CallerAgentId, task.CallerSessionId, task.TaskId,
                        new TaskResult(TaskState.TimedOut, Error: "Background task timed out."));
                    _runtime.Stop(task.TargetChatId, task.RunId!);
                    break;
                }
                // A second host may cancel a task owned by this process.
                if (Inbox.GetTask(task.CallerAgentId, task.TaskId)?.State != TaskState.Running)
                {
                    _runtime.Stop(task.TargetChatId, task.RunId!);
                    break;
                }
                var interval = TimeSpan.FromSeconds(Math.Min(remaining, 0.25));
                await Task.WhenAny(live.Completion, Task.Delay(interval, Inbox.Clock)).ConfigureAwait(false);
            }
            var info = await live.Completion.ConfigureAwait(false);
            var result = Result(info);
            var finished = Inbox.Finish(task.CallerAgentId, task.CallerSessionId, task.TaskId, result);
            if (finished.State is TaskState.Cancelled or TaskState.TimedOut && result.Messages is not null)
                Inbox.SaveTrace(task.CallerAgentId, info.Id, result.Messages,
                    JsonNamingPolicy.SnakeCaseLower.ConvertName(finished.State.ToString()), finished.Error);
        }
        catch (Exception)
        {
            _runtime.Stop(task.TargetChatId, task.RunId!);
            Inbox.Finish(task.CallerAgentId, task.CallerSessionId, task.TaskId,
                new TaskResult(TaskState.Failed, Error: "Could not record the background result."));
        }
        finally
        {
            lock (_gate) _active.Remove(task.TaskId);
        }
    }

    private TaskResult Result(RunInfo info)
    {
        var messages = new List<ChatMessage>();
        long after = 0;
        while (true)
        {
            var rows = _store.Messages(info.ChatId, info.Id, after: after, oldestFirst: true, limit: 64);
            messages.AddRange(rows.Select(row => row.Message));
            if (rows.Count < 64) break;
            after = rows[^1].Seq;
        }
        if (info.State != RunState.Completed)
            return info.State == RunState.Cancelled
                ? new TaskResult(TaskState.Cancelled, Error: "Task cancelled", Messages: messages)
                : new TaskResult(TaskState.Failed, Error: "Background run failed.", Messages: messages);

        var last = messages.LastOrDefault(m => m.Role == Role.Assistant && !m.IsPartial);
        var text = last is null ? "Task completed" : EvictionIndex.VisibleText(last);
        var result = JsonSerializer.SerializeToElement(new
        {
            @object = "response",
            id = info.Id,
            status = "completed",
            session_id = _store.GetChat(info.ChatId)?.SessionId,
            output = new[] { new { role = "assistant", content = new[] { new { type = "text", text } } } }
        });
        return new TaskResult(TaskState.Completed, text, result, Messages: messages);
    }

    public async Task<CancelResult> CancelAsync(string agentId, string callerSessionId, string taskId,
        CancelPolicy policy = CancelPolicy.RequestCancel, CancellationToken cancellationToken = default)
    {
        var result = Inbox.Cancel(agentId, callerSessionId, taskId, policy);
        var waiting = new List<Task>();
        if (_runtime.Offloads is ToolOffloads tools && result.Task.State == TaskState.Cancelled && ToolOffloads.IsTool(result.Task))
            waiting.Add(tools.StopAsync(taskId));
        lock (_gate)
        {
            foreach (var task in result.Descendants.Prepend(result.Task))
            {
                if (task.State != TaskState.Cancelled || !_active.TryGetValue(task.TaskId, out var work)) continue;
                _runtime.Stop(task.TargetChatId, work.Live.Snapshot.Info.Id);
                waiting.Add(work.Tracking);
            }
        }
        if (policy == CancelPolicy.Terminate)
            await Task.WhenAll(waiting).WaitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        Work[] active;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            active = _active.Values.ToArray();
        }
        foreach (var (task, live) in active)
        {
            Inbox.Cancel(task.CallerAgentId, task.CallerSessionId, task.TaskId, CancelPolicy.Abandon);
            _runtime.Stop(task.TargetChatId, live.Snapshot.Info.Id);
        }
        await Task.WhenAll(active.Select(work => work.Tracking)).ConfigureAwait(false);
    }
}
