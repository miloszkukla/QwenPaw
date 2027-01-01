using System.Runtime.CompilerServices;
using System.Threading.Channels;
using QwenPaw.Core;

namespace QwenPaw.Runtime;

public sealed record ToolApproval(string Id, string RunId, string ChatId, string AgentId,
    ToolCall Call, DateTimeOffset ExpiresAt, string? Warning = null)
{
    public bool LocalOnly { get; init; }
}

public sealed record RunSnapshot(RunInfo Info, long Revision = 0, int Messages = 0,
    ChatMessage? Partial = null, ToolApproval? Approval = null, string? Status = null)
{
    public ForegroundTool? Foreground { get; init; }
    public bool IsTerminal => Info.State is not (RunState.Running or RunState.WaitingForApproval);
}

/// <summary>One execution with any number of detachable, bounded observers.</summary>
public sealed class LiveRun
{
    private readonly object _gate = new();
    private readonly HashSet<Channel<RunSnapshot>> _observers = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<RunInfo> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<bool>? _decision;
    private RunSnapshot _snapshot;

    internal LiveRun(RunInfo info) => _snapshot = new(info);

    public RunSnapshot Snapshot { get { lock (_gate) return _snapshot; } }
    public bool IsProject { get; internal init; }
    internal FollowUp? FollowUp { get; init; }
    public bool SupportsFollowUp => FollowUp is { Available: true };
    public bool FollowUpUsesScroll => FollowUp is { UsesScroll: true };
    public bool CanContinueQueue => Snapshot.Info.State == RunState.Completed && FollowUp is { Ready: true };
    public Task<RunInfo> Completion => _completion.Task;
    internal CancellationToken Token => _stop.Token;

    public async IAsyncEnumerable<RunSnapshot> WatchAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Each update is a complete snapshot, so a slow reader can skip intermediate frames.
        var channel = Channel.CreateBounded<RunSnapshot>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        lock (_gate)
        {
            channel.Writer.TryWrite(_snapshot);
            if (_snapshot.IsTerminal) channel.Writer.TryComplete();
            else _observers.Add(channel);
        }
        try
        {
            await foreach (var frame in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return frame;
        }
        finally
        {
            lock (_gate) _observers.Remove(channel);
        }
    }

    internal void Update(Func<RunSnapshot, RunSnapshot> change)
    {
        lock (_gate)
        {
            if (_snapshot.IsTerminal) return;
            _snapshot = change(_snapshot) with { Revision = _snapshot.Revision + 1 };
            foreach (var observer in _observers)
            {
                observer.Writer.TryWrite(_snapshot);
                if (_snapshot.IsTerminal) observer.Writer.TryComplete();
            }
        }
    }

    internal bool Stop()
    {
        lock (_gate)
        {
            if (_snapshot.IsTerminal || _stop.IsCancellationRequested) return false;
            FollowUp?.Close();
            _ = _stop.CancelAsync();
            return true;
        }
    }

    internal async Task<bool> AskAsync(ToolApproval approval, Action<RunInfo> persist, CancellationToken token)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_decision is not null) throw new InvalidOperationException("Another decision is pending.");
            var info = _snapshot.Info with { State = RunState.WaitingForApproval };
            persist(info);
            _decision = decision;
            Update(s => s with { Info = info, Approval = approval, Status = "Waiting for approval" });
        }
        try
        {
            var remaining = approval.ExpiresAt - DateTimeOffset.UtcNow;
            bool accepted = remaining > TimeSpan.Zero && await decision.Task.WaitAsync(remaining, token).ConfigureAwait(false);
            if (!accepted) FollowUp?.Close();
            return accepted;
        }
        catch (TimeoutException)
        {
            FollowUp?.Close();
            return false;
        }
        finally
        {
            lock (_gate)
            {
                _decision = null;
                var info = _snapshot.Info with { State = RunState.Running };
                persist(info);
                Update(s => s with { Info = info, Approval = null, Status = null });
            }
        }
    }

    internal bool Resolve(string id, bool approved)
    {
        lock (_gate)
        {
            return !_stop.IsCancellationRequested && _snapshot.Approval is { } pending
                && pending.Id == id && pending.ExpiresAt > DateTimeOffset.UtcNow
                && _decision?.TrySetResult(approved) == true;
        }
    }

    internal void Finish(RunInfo info)
    {
        Update(s => s with { Info = info, Partial = null, Approval = null, Foreground = null, Status = null });
        _completion.TrySetResult(info);
        _stop.Dispose();
    }
}
