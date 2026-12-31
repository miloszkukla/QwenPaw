using QwenPaw.Core;

namespace QwenPaw.Runtime;

public delegate Task<string> RunWorkflow(WorkflowTurn turn, CancellationToken token);

/// <summary>Supervise a workflow under the parent chat lease. Children own their transcript, approvals and usage.</summary>
public sealed class WorkflowTurn
{
    private readonly LiveRun _parent;
    internal LiveRun Parent => _parent;
    public ChatSpec Chat { get; }
    public ProviderProfile Provider { get; }

    internal WorkflowTurn(LiveRun parent, ChatSpec chat, ProviderProfile provider)
    {
        _parent = parent;
        Chat = chat;
        Provider = provider;
    }

    public void Report(string message) => _parent.Update(frame => frame with { Status = message });

    public async Task<RunInfo> TrackAsync(LiveRun child, string label, CancellationToken token)
    {
        if (child == _parent) throw new ArgumentException("A workflow cannot supervise itself.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_parent.Token, token);
        using var registration = lifetime.Token.Register(() => child.Stop());
        try
        {
            await foreach (var frame in child.WatchAsync().ConfigureAwait(false))
            {
                if (frame.IsTerminal) break;
                // Keep the child run ID and deadline intact. Decisions target that exact live request.
                _parent.Update(state => state with
                {
                    Approval = frame.Approval,
                    Status = frame.Status == null ? label : $"{label} · {frame.Status}"
                });
            }
            var completed = await child.Completion.ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            return completed;
        }
        finally { _parent.Update(state => state with { Approval = null, Status = null }); }
    }
}
