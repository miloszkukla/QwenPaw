using QwenPaw.Core;

namespace QwenPaw.Runtime.Tests;

public sealed partial class FollowUpTests
{
    private static async Task<ToolApproval> ApprovalAsync(LiveRun run)
    {
        await foreach (var frame in run.WatchAsync(Token))
            if (frame.Approval != null) return frame.Approval;
        throw new InvalidOperationException("Expected a pending approval.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusalBlocksTheQueueEvenAfterASuccessfulFinalAnswer(bool allow)
    {
        _loop.Invoke = "write_file";
        var first = _runtime.Start(_chat.Id, "first");
        var approval = await ApprovalAsync(first);
        Assert.True(first.SupportsFollowUp);
        Assert.False(first.CanContinueQueue);
        Assert.True(_runtime.Decide(_chat.Id, approval.RunId, approval.Id, allow));
        Assert.Equal(RunState.Completed, (await first.Completion.WaitAsync(Token)).State);
        Assert.Equal(allow ? 1 : 0, _workspace.Invocations);
        Assert.Equal(allow, first.CanContinueQueue);
        if (!allow) Rejected(first);
    }

    [Fact]
    public async Task ExpiredApprovalDisablesQueuedTurnsEvenWhenTheLoopContinues()
    {
        _loop.Invoke = "write_file";
        await using var runtime = new PawRuntime(_root.FullName, _store, _loop, _ => _workspace)
        {
            ApprovalTimeout = TimeSpan.Zero
        };
        var first = runtime.Start(_chat.Id, "first");
        Assert.Equal(RunState.Completed, (await first.Completion.WaitAsync(Token)).State);
        Assert.False(first.CanContinueQueue);
        Assert.Equal(0, _workspace.Invocations);
        Rejected(first, runtime);
    }

    [Theory]
    [InlineData("read_file", false, true)]
    [InlineData("read_file", true, false)]
    [InlineData("unknown", false, false)]
    public async Task FailedAndDeniedToolsBlockTheQueueButBuiltinSuccessIsEligible(string tool, bool error, bool eligible)
    {
        _loop.Invoke = tool;
        _workspace.Error = error;
        var first = await Completed();
        Assert.Equal(eligible, first.CanContinueQueue);
        if (!eligible) Rejected(first);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingOwnerDecisionsAndDelegationCannotFlowIntoTheNextRun(bool delegates)
    {
        _loop.Invoke = "external";
        var binding = External() with { Delegates = delegates, StopToolsOnSuccess = !delegates };
        await using var runtime = new PawRuntime(_root.FullName, _store, _loop, _ => _workspace,
            (_, _) => Task.FromResult<IReadOnlyList<ToolBinding>>([binding]));
        var first = runtime.Start(_chat.Id, "first");
        Assert.Equal(RunState.Completed, (await first.Completion.WaitAsync(Token)).State);
        Assert.False(first.CanContinueQueue);
        Rejected(first, runtime);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyACompletedForegroundToolAllowsTheQueueToProceed(bool detached)
    {
        _loop.Invoke = "execute_shell_command";
        var offloads = new Offload(detached);
        await using var runtime = new PawRuntime(_root.FullName, _store, _loop, _ => _workspace) { Offloads = offloads };
        var first = runtime.Start(_chat.Id, "first");
        var approval = await ApprovalAsync(first);
        Assert.True(runtime.Decide(_chat.Id, approval.RunId, approval.Id, true));
        Assert.Equal(RunState.Completed, (await first.Completion.WaitAsync(Token)).State);
        Assert.Equal(1, offloads.Calls);
        Assert.Equal(1, _workspace.Invocations);
        Assert.Equal(!detached, first.CanContinueQueue);
        if (detached) Rejected(first, runtime);
    }

    [Theory]
    [InlineData("read_file")]
    [InlineData("execute_shell_command")]
    [InlineData("delegate_to_agent")]
    [InlineData("external")]
    [InlineData("background_tool_result")]
    [InlineData("recall_history_sql")]
    public async Task AQueuedModelCannotInvokeUnadvertisedToolsEvenIfItGuessesTheirNames(string name)
    {
        var first = await Completed();
        Assert.True(first.CanContinueQueue);
        _loop.Invoke = name;
        var next = _runtime.StartFollowUp(first, "queued");
        Assert.Equal(RunState.Completed, (await next.Completion.WaitAsync(Token)).State);
        Assert.True(Assert.Single(_store.History(_chat.Id), m => m.Role == Role.Tool).IsError);
        Assert.Equal(0, _workspace.Invocations);
        Assert.Equal(1, _extensions);
        Assert.False(next.CanContinueQueue);
    }

    private sealed class Offload(bool detached) : IToolOffload
    {
        public int Calls;
        public async Task<ChatMessage> InvokeAsync(ChatSpec chat, RunInfo run, ToolBinding binding, ToolCall call,
            Action<ForegroundTool?> changed, CancellationToken token)
        {
            Calls++;
            changed(new("test", run.Id, binding.Definition.Name, null));
            var response = await binding.Execute(call, token);
            changed(null);
            // Simulate a handoff where the detached operation wins the race with its receipt.
            return detached ? new(Role.Tool, "background task") : response;
        }
        public ToolBinding? ResultTool(ChatSpec chat, bool canOffload) => null;
    }
}
