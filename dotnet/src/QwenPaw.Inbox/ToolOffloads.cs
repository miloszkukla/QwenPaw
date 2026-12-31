using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Inbox;

/// <summary>Transfer ownership of an already executing call. A handoff never replays a tool.</summary>
public sealed partial class ToolOffloads(string profile, InboxStore inbox, IPawStore store, TimeProvider? clock = null)
    : IToolOffload, IAsyncDisposable
{
    private sealed class Entry(ChatSpec chat, RunInfo run, TimeSpan timeout, CancellationToken lifetime)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string RunId => run.Id;
        public ChatSpec Chat => chat;
        public TimeSpan Timeout => timeout;
        public CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        public TaskCompletionSource Move { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Keep { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskRecord? Task { get; set; }
        public bool Active { get; set; } = true;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _active = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private bool _disposed;

    public bool Automatic(string agentId) => store.Setting("tool-offload:" + agentId) == "1";

    public void SetAutomatic(string agentId, bool enabled) =>
        store.SetSetting("tool-offload:" + agentId, enabled ? "1" : null);

    public bool Decide(string runId, string id, bool move)
    {
        lock (_gate)
        {
            if (_disposed || !_active.TryGetValue(id, out var item) || item.RunId != runId || !item.Active ||
                item.Stop.IsCancellationRequested || item.Move.Task.IsCompleted) return false;
            return (move ? item.Move : item.Keep).TrySetResult();
        }
    }

    public Task WaitAsync(string chatId, CancellationToken token)
    {
        lock (_gate)
            return Task.WhenAll(_active.Values.Where(e => e.Chat.Id == chatId && e.Task != null)
                .Select(e => e.Done.Task)).WaitAsync(token);
    }

    internal Task StopAsync(string taskId)
    {
        lock (_gate)
        {
            var entry = _active.Values.FirstOrDefault(e => e.Task?.TaskId == taskId);
            if (entry == null) return Task.CompletedTask;
            return Task.WhenAll(entry.Stop.CancelAsync(), entry.Done.Task);
        }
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
        Entry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            entry = new(chat, run, timeout, _stop.Token);
            _active.Add(entry.Id, entry);
        }
        var started = _clock.GetTimestamp();
        var half = timeout / 2;
        var current = new ForegroundTool(entry.Id, run.Id, call.Name, auto ? _clock.GetUtcNow() + half : null);
        Task<ChatMessage>? work = null;
        FileStream? lease = null;
        bool detached = false;
        using var timer = new CancellationTokenSource();
        var registration = token.Register(static state => ((CancellationTokenSource)state!).Cancel(), entry.Stop);
        try
        {
            changed(current);
            entry.Stop.Token.ThrowIfCancellationRequested();
            work = binding.Execute(call, entry.Stop.Token);
            if (auto)
            {
                var deadline = Task.Delay(half, _clock, timer.Token);
                await Task.WhenAny(work, entry.Move.Task, entry.Keep.Task, deadline).ConfigureAwait(false);
                if (entry.Keep.Task.IsCompleted) changed(current with { MoveAt = null });
            }
            if (!auto || entry.Keep.Task.IsCompleted)
                await Task.WhenAny(work, entry.Move.Task).ConfigureAwait(false);
            if (work.IsCompleted) return await work.ConfigureAwait(false);

            // Reserve one of the per-agent slots before journaling the transfer. Keep the
            // original cancellation registration for every path which stays in the foreground.
            bool canMove;
            lock (_gate)
            {
                canMove = (!entry.Keep.Task.IsCompleted || entry.Move.Task.IsCompleted) &&
                    _active.Values.Count(e => !e.Active && e.Chat.AgentId == chat.AgentId) < 8;
                entry.Active = false;
            }
            var remaining = timeout - _clock.GetElapsedTime(started);
            if (!canMove || remaining <= TimeSpan.Zero || work.IsCompleted)
            {
                changed(null);
                return await work.ConfigureAwait(false);
            }
            // The main turn still holds its own workspace lease. Checkpoint restore must
            // remain blocked until the same approved operation actually finishes.
            lease = WorkspaceLease.Acquire(profile, chat.AgentId);
            await registration.DisposeAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            entry.Stop.Token.ThrowIfCancellationRequested();
            var record = inbox.BeginTask(chat, chat, "Background tool · " + call.Name,
                timeoutSeconds: remaining.TotalSeconds, notifyUser: true,
                metadata: JsonSerializer.SerializeToElement(new { kind = "tool", name = call.Name, origin = run.Id }));
            lock (_gate) entry.Task = record;
            detached = true;
            _ = ObserveAsync(entry, work, lease, started);
            return new(Role.Tool, $"The approved {call.Name} call is running as background task {record.TaskId}. " +
                "It has not finished. Continue independent work. Use background_tool_result to check it. Do not repeat this call.",
                ToolCallId: call.Id, ToolName: call.Name);
        }
        finally
        {
            await timer.CancelAsync().ConfigureAwait(false);
            await registration.DisposeAsync().ConfigureAwait(false);
            if (!detached)
            {
                try
                {
                    if (work is { IsCompleted: false })
                    {
                        await entry.Stop.CancelAsync().ConfigureAwait(false);
                        await ((Task)work).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }
                }
                finally { Release(entry, lease); }
            }
            changed(null);
        }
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
        finally
        {
            try
            {
                if (!work.IsCompleted)
                {
                    await entry.Stop.CancelAsync().ConfigureAwait(false);
                    await ((Task)work).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
            finally { Release(entry, lease); }
        }
    }

    private void Release(Entry entry, FileStream? lease)
    {
        lease?.Dispose();
        lock (_gate) _active.Remove(entry.Id);
        entry.Stop.Dispose();
        entry.Done.TrySetResult();
    }

    public async ValueTask DisposeAsync()
    {
        Task[] running;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            running = _active.Values.Select(e => e.Done.Task).ToArray();
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(running).ConfigureAwait(false);
        _stop.Dispose();
    }
}
