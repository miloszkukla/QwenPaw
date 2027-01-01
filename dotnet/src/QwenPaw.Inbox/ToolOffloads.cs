using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Inbox;

/// <summary>Transfer ownership of an already executing call. A handoff never replays a tool.</summary>
public sealed partial class ToolOffloads(string profile, InboxStore inbox, IPawStore store, TimeProvider? clock = null)
    : IToolOffload, IAsyncDisposable
{
    private sealed class Entry(ChatSpec chat, RunInfo run, string name, TimeSpan timeout,
        bool automatic, long started, CancellationToken parent)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string RunId => run.Id;
        public ChatSpec Chat => chat;
        public TimeSpan Timeout => timeout;
        public string Name => name;
        public bool Automatic => automatic;
        public long Started => started;
        public CancellationToken Parent => parent;
        public CancellationTokenSource Stop { get; } = new();
        public Task? Cancellation { get; private set; }
        public void RequestStop() => Cancellation ??= Stop.CancelAsync();
        public Task<ChatMessage>? Work { get; set; }
        public TaskCompletionSource Move { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Keep { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskRecord? Task { get; set; }
        public Task? Publishing { get; set; }
        public ToolCallStatus Status { get; set; } = ToolCallStatus.Running;
        public bool Finishing { get; set; }
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _active = [];
    private Task? _shutdown;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public bool Automatic(string agentId) => store.Setting("tool-offload:" + agentId) == "1";

    public void SetAutomatic(string agentId, bool enabled) =>
        store.SetSetting("tool-offload:" + agentId, enabled ? "1" : null);

    public bool Decide(string runId, string id, bool move)
    {
        lock (_gate)
            return _active.TryGetValue(id, out var item) && item.RunId == runId &&
                DecideLocked(item, move ? ToolCallAction.Move : ToolCallAction.Keep);
    }

    public Task WaitAsync(string chatId, CancellationToken token)
    {
        lock (_gate)
            return Task.WhenAll(_active.Values.Where(e => e.Chat.Id == chatId && (e.Task != null || e.Publishing != null))
                .Select(e => e.Done.Task)).WaitAsync(token);
    }

    internal Task StopAsync(string taskId)
    {
        // A second host can see the committed row just before BeginTask returns to us.
        // Match an in-flight publication again without holding the coordinator lock across SQLite.
        lock (_gate)
        {
            var entry = _active.Values.FirstOrDefault(e => e.Task?.TaskId == taskId);
            if (entry != null) return StopLocked(entry);
            return Task.WhenAll(_active.Values.Where(e => e.Publishing != null)
                .Select(e => StopPublishedAsync(e, taskId, e.Publishing!)));
        }
    }

    private static Task StopLocked(Entry entry)
    {
        if (!entry.Finishing) entry.RequestStop();
        return entry.Done.Task;
    }

    private async Task StopPublishedAsync(Entry entry, string taskId, Task publication)
    {
        await publication.ConfigureAwait(false);
        Task done;
        lock (_gate)
        {
            if (entry.Task?.TaskId != taskId) return;
            done = StopLocked(entry);
        }
        await done.ConfigureAwait(false);
    }

    private static TimeSpan Window(ToolBinding binding, ToolCall call)
    {
        var duration = binding.OffloadTimeout ?? throw new InvalidOperationException("This tool stays in the foreground.");
        if (call.Name != "execute_shell_command") return duration;
        try
        {
            using var args = JsonDocument.Parse(call.Arguments);
            if (args.RootElement.ValueKind == JsonValueKind.Object &&
                args.RootElement.TryGetProperty("timeout", out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetDouble(out var seconds) && seconds is > 0 and <= 120)
                return TimeSpan.FromSeconds(seconds);
        }
        catch (JsonException) { } // The workspace validates the complete argument payload.
        return duration;
    }

    public async Task<ChatMessage> InvokeAsync(ChatSpec chat, RunInfo run, ToolBinding binding, ToolCall call,
        Action<ForegroundTool?> changed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var timeout = Window(binding, call);
        bool auto = Automatic(chat.AgentId);
        var started = _clock.GetTimestamp();
        var half = timeout / 2;
        var name = Identifier(binding.Definition.Name) ? binding.Definition.Name : "tool";
        DateTimeOffset? moveAt = auto ? _clock.GetUtcNow() + half : null;
        Entry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            entry = new(chat, run, name, timeout, auto, started, token);
            _active.Add(entry.Id, entry);
        }
        var current = new ForegroundTool(entry.Id, run.Id, name, moveAt);
        Task<ChatMessage>? work = null;
        FileStream? lease = null;
        bool detached = false;
        using var timer = new CancellationTokenSource();
        var registration = token.Register(() => { lock (_gate) entry.RequestStop(); });
        try
        {
            var deadline = auto ? Task.Delay(half, _clock, timer.Token) : null;
            changed(current);
            entry.Stop.Token.ThrowIfCancellationRequested();
            work = binding.Execute(call, entry.Stop.Token);
            lock (_gate) entry.Work = work;
            if (deadline != null)
            {
                await Task.WhenAny(work, entry.Move.Task, entry.Keep.Task, deadline).ConfigureAwait(false);
                bool kept;
                lock (_gate)
                {
                    if (deadline.IsCompleted && entry.Status == ToolCallStatus.Running &&
                        !DecideLocked(entry, ToolCallAction.Move)) DecideLocked(entry, ToolCallAction.Keep);
                    kept = entry.Status == ToolCallStatus.Kept;
                }
                if (kept) changed(current with { MoveAt = null });
            }
            await Task.WhenAny(work, entry.Move.Task).ConfigureAwait(false);
            if (work.IsCompleted) return await work.ConfigureAwait(false);

            var remaining = timeout - _clock.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                lock (_gate) entry.Status = ToolCallStatus.Kept;
                changed(current with { MoveAt = null });
                return await work.ConfigureAwait(false);
            }
            // The main turn still holds its own workspace lease. Checkpoint restore must
            // remain blocked until the same approved operation actually finishes.
            lease = WorkspaceLease.Acquire(profile, chat.AgentId);
            await registration.DisposeAsync().ConfigureAwait(false);
            var record = Publish(entry, remaining);
            if (record == null) return await work.ConfigureAwait(false);
            detached = true;
            _ = ObserveAsync(entry, work, lease, started);
            return new(Role.Tool, $"The approved {name} call is running as background task {record.TaskId}. " +
                "It has not finished. Continue independent work. Use background_tool_result to check it. Do not repeat this call.",
                ToolCallId: call.Id, ToolName: call.Name);
        }
        catch (OperationCanceledException) when (OwnerCancelled(entry))
        {
            return new(Role.Tool, "The owner cancelled this tool call. Some actions may already have taken effect. " +
                "Do not repeat this call.", ToolCallId: call.Id, ToolName: call.Name, IsError: true);
        }
        finally
        {
            await timer.CancelAsync().ConfigureAwait(false);
            await registration.DisposeAsync().ConfigureAwait(false);
            if (!detached) await ReleaseAsync(entry, lease).ConfigureAwait(false);
            changed(null);
        }
    }

    private TaskRecord? Publish(Entry entry, TimeSpan remaining)
    {
        TaskCompletionSource published = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            entry.Parent.ThrowIfCancellationRequested();
            entry.Stop.Token.ThrowIfCancellationRequested();
            if (entry.Work!.IsCompleted) return null;
            entry.Publishing = published.Task;
        }
        TaskRecord? record = null;
        try
        {
            return record = inbox.BeginTask(entry.Chat, entry.Chat, "Background tool · " + entry.Name,
                timeoutSeconds: remaining.TotalSeconds, notifyUser: true,
                metadata: JsonSerializer.SerializeToElement(new { kind = "tool", name = entry.Name, origin = entry.RunId }));
        }
        finally
        {
            lock (_gate)
            {
                entry.Task = record;
                entry.Publishing = null;
                published.TrySetResult();
            }
        }
    }

    private bool OwnerCancelled(Entry entry)
    {
        lock (_gate)
            return entry.Status == ToolCallStatus.Cancelling && !entry.Parent.IsCancellationRequested && _shutdown == null;
    }

    private async Task ObserveAsync(Entry entry, Task<ChatMessage> work, FileStream lease, long started)
    {
        var job = entry.Task!;
        void Finish(TaskResult result) => inbox.Finish(job.CallerAgentId, job.CallerSessionId, job.TaskId, result);
        try
        {
            using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(250), _clock);
            while (!work.IsCompleted)
            {
                var tick = poll.WaitForNextTickAsync(entry.Stop.Token).AsTask();
                if (await Task.WhenAny(work, tick).ConfigureAwait(false) == work) break;
                await tick.ConfigureAwait(false);
                if (inbox.GetTask(job.CallerAgentId, job.TaskId)?.State != TaskState.Running) return;
                if (_clock.GetElapsedTime(started) >= entry.Timeout)
                {
                    Finish(new(TaskState.TimedOut, Error: "Background tool timed out."));
                    return;
                }
            }
            var value = await work.ConfigureAwait(false);
            entry.Stop.Token.ThrowIfCancellationRequested();
            string summary = value.IsError ? "Background tool reported an error." : "Tool finished. Open Tasks to view the result.";
            Finish(new(value.IsError ? TaskState.Failed : TaskState.Completed, summary,
                JsonSerializer.SerializeToElement(new { text = value.Text, error = value.IsError }),
                Error: value.IsError ? summary : null));
        }
        catch (OperationCanceledException)
        {
            Finish(entry.Stop.IsCancellationRequested
                ? new(TaskState.Cancelled, Error: "Background tool stopped.")
                : new(TaskState.TimedOut, Error: "Background tool timed out."));
        }
        catch (Exception)
        {
            // A connector exception may contain a bearer URL or information from another process.
            Finish(new(TaskState.Failed, Error: "Background tool failed."));
        }
        finally { await ReleaseAsync(entry, lease).ConfigureAwait(false); }
    }

    private async Task ReleaseAsync(Entry entry, FileStream? lease)
    {
        Task? cancellation;
        lock (_gate)
        {
            entry.Finishing = true;
            if (entry.Work is { IsCompleted: false }) entry.RequestStop();
            cancellation = entry.Cancellation;
        }
        // Connector callbacks can throw. Still join the tool before releasing workspace protection.
        if (cancellation != null) await cancellation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (entry.Work is { } work)
            await ((Task)work).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try { lease?.Dispose(); }
        finally
        {
            lock (_gate)
            {
                _active.Remove(entry.Id);
                entry.Stop.Dispose();
                entry.Done.TrySetResult();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_shutdown != null) return new(_shutdown);
            _shutdown = Task.WhenAll(_active.Values.Select(e => e.Done.Task));
            foreach (var entry in _active.Values)
                if (!entry.Finishing && entry.Work?.IsCompleted != true) entry.RequestStop();
            return new(_shutdown);
        }
    }
}
