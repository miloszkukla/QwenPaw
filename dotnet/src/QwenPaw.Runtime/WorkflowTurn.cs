using QwenPaw.Core;

namespace QwenPaw.Runtime;

public delegate Task<string> RunWorkflow(WorkflowTurn turn, CancellationToken token);

/// <summary>Supervise a workflow under the parent chat lease. Children own their transcript, approvals and usage.</summary>
public sealed class WorkflowTurn
{
    private readonly LiveRun _parent;
    private readonly Lock _gate = new();
    private readonly Dictionary<LiveRun, (ToolApproval? Approval, string Text)> _children = [];
    private ToolApproval? _presented;
    internal LiveRun Parent => _parent;
    public ChatSpec Chat { get; }
    public ProviderProfile Provider { get; }

    internal WorkflowTurn(LiveRun parent, ChatSpec chat, ProviderProfile provider)
    {
        _parent = parent;
        Chat = chat;
        Provider = provider;
    }

    public void Report(string message) => _parent.Update(frame => frame with { Status = frame.Approval == null ? message : frame.Status });

    // Keep an approval on screen until that child resolves it. Other children may finish or
    // request approval concurrently. Each keeps its own deadline, chat ID and run ID.
    private void Publish(LiveRun child, string? text, ToolApproval? approval)
    {
        lock (_gate)
        {
            if (text == null) _children.Remove(child);
            else _children[child] = (approval, text);
            var visible = _children.Values.FirstOrDefault(x => x.Approval != null && x.Approval == _presented);
            if (visible.Approval == null)
                visible = _children.Values.Where(x => x.Approval != null)
                    .OrderBy(x => x.Approval!.ExpiresAt).FirstOrDefault();
            if (visible.Approval == null) visible = _children.Values.LastOrDefault();
            _presented = visible.Approval;
            _parent.Update(state => state with { Approval = visible.Approval, Status = visible.Text });
        }
    }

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
                Publish(child, frame.Status == null ? label : $"{label} · {frame.Status}", frame.Approval);
            }
            var completed = await child.Completion.ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            return completed;
        }
        finally { Publish(child, null, null); }
    }
}
