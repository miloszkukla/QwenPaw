using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Modes;
using QwenPaw.Runtime;

namespace QwenPaw.Host.Tests;

public sealed class WorkflowModeTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-modes-host-");
    private readonly Workers _loop = new();
    private PawHost _host;
    private readonly ChatSpec _chat;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public WorkflowModeTests()
    {
        _host = new(_root.FullName, _loop);
        _host.EnableModes("default", true);
        _chat = _host.CreateChat("default");
    }

    private async Task<ModeSession> Run(string command)
    {
        var info = await _host.StartTurn(_chat.Id, command).Completion.WaitAsync(TimeSpan.FromSeconds(60), Token);
        Assert.True(info.State == RunState.Completed, info.Error);
        return _host.Workflows.Status(_chat.Id)!;
    }

    [Fact]
    public void WorkflowGrantsNeverExpandAnExistingToolPolicyOrCrossAConversationBoundary()
    {
        const string input = "/ultrawork Compare the two test cases";
        _host.EnableModes("default", false);
        Assert.False(_host.ModesEnabled("default"));
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(_chat.Id, input));
        _host.EnableModes("default", true);
        var remote = ChatSpec.Create("default", channel: "mobile", source: "mobile");
        _host.Store.SaveChat(remote);
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(remote.Id, input));
        foreach (var options in new RunOptions[] { new(AllowDelegation: false), new(EnableTools: false),
            new(IncludeWorkspace: false), new(AllowedTools: []), RunOptions.ScrollOnly() })
            Assert.Throws<InvalidOperationException>(() => _host.StartTurn(_chat.Id, input, options: options));
        Assert.Throws<ArgumentException>(() => _host.StartTurn(_chat.Id, input + " password=sensitive"));
        Assert.Null(_host.Workflows.Status(_chat.Id));
        Assert.Empty(_loop.Requests);
    }

    [Theory]
    [InlineData("/team 3:executor Compare the plans", WorkflowMode.Team, 4, 9)]
    [InlineData("/ultrawork Compare the plans", WorkflowMode.Ultrawork, 1, 3)]
    [InlineData("/autopilot --skip-qa Compare the plans", WorkflowMode.Autopilot, 5, 11)]
    [InlineData("/autopilot --skip-qa --skip-validation Compare the plans", WorkflowMode.Autopilot, 4, 8)]
    public async Task ParallelReadersAndOneEditorProduceAnAuditableResult(string input, WorkflowMode mode, int phases, int workers)
    {
        _loop.Overlap = true;
        var result = await Run(input);
        Assert.Equal(mode, result.Mode);
        Assert.Equal(ModeStatus.Completed, result.Status);
        Assert.Equal(phases, result.Iterations);
        Assert.Equal(workers, _loop.Requests.Count);
        Assert.True(_loop.Overlapped.Task.IsCompletedSuccessfully);
        Assert.Equal(workers, result.Attempts.Sum(a => a.ChildIds.Length));
        var inspections = _loop.Requests.Where(r => Workers.Prompt(r).Contains("Read-only inspection")).ToArray();
        Assert.Equal(2, inspections.Length);
        Assert.All(inspections, item => Assert.DoesNotContain(item.Tools,
            t => t.Name is "execute_shell_command" or "write_file" or "read_skill"));
        var lead = Assert.Single(_loop.Requests, r => Workers.Prompt(r).Contains("Integrate the inspections"));
        Assert.Contains("independent finding", Workers.Prompt(lead));
        Assert.Contains(lead.Tools, t => t.Name == "write_file");
        Assert.All(_loop.Requests, r => Assert.DoesNotContain(r.Tools,
            t => t.Name is "delegate_to_agent" or "run_tool_batch" or "recall_history" or "chrome_tab"));
        Assert.Contains("combined result", _host.Store.History(_chat.Id).Last().Text);
        var children = _host.Store.Chats("default", true).Where(c => c.ParentChatId == _chat.Id).ToArray();
        Assert.Equal(workers, children.Length);
        Assert.All(children, c => Assert.True(c.Archived && c.GroupId == result.Id && c.Channel == "workflow"));
        Assert.Empty(_host.Runtime.Active);
    }

    [Fact]
    public async Task RalphRequiresExplicitPlanReviewThenContinuesAfterRestart()
    {
        var plan = await Run("/ralph --no-deslop Check one report");
        Assert.Equal(ModeStatus.Ready, plan.Status);
        Assert.Equal(ModePhase.Story, plan.Phase);
        Assert.Single(_loop.Requests);
        Assert.False(Assert.Single(plan.Stories).Passed);
        Assert.Contains("A checked report", PawHost.ModeSummary(plan));
        await _host.DisposeAsync();
        _host = new(_root.FullName, _loop);
        Assert.Throws<InvalidOperationException>(() => _host.StartMode(_chat.Id, "/ralph resume",
            ModeCommand.Parse("/ralph resume")!, new(), plan with { Revision = plan.Revision - 1 }));
        var result = await Run("/ralph resume");
        Assert.Equal(ModeStatus.Completed, result.Status);
        Assert.True(Assert.Single(result.Stories).Passed);
        Assert.Equal(4, _loop.Requests.Count);
        Assert.Contains(result.Id, await _host.ChatCommandAsync(_chat, "/ralph status", Token));
        Assert.Throws<InvalidOperationException>(() => _host.ModeControl(_chat, ModeCommand.Parse("/team status")!));
        _host.ResetMode(_chat.Id, result.Id, result.Revision);
        Assert.Null(_host.Workflows.Status(_chat.Id));
        Assert.Equal(4, _host.Store.History(_chat.Id).Count);
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("""{"verdict":"PASS","evidence":"ok","approved":true}""")]
    [InlineData("""{"verdict":"PASS","evidence":"password=sensitive"}""")]
    [InlineData("""{"verdict":"PASS","verdict":"FAILED","evidence":"ok"}""")]
    public async Task BadReportsCannotGrantPermissionOrAdvance(string text)
    {
        _loop.Report = text;
        var result = await Run("/ultrawork Review the data");
        Assert.Equal(ModeStatus.Paused, result.Status);
        Assert.DoesNotContain("sensitive", result.LastEvidence ?? "");
        Assert.Equal(2, _loop.Requests.Count);
    }

    [Fact]
    public async Task ApprovalOnTheParentDecidesAnEditOnlyOnce()
    {
        _loop.Edit = true;
        var run = _host.StartTurn(_chat.Id, "/ultrawork Write a short report");
        var reviewed = new HashSet<string>();
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (frame.Approval is not { } approval || !reviewed.Add(approval.Id)) continue;
            Assert.NotEqual(_chat.Id, approval.ChatId);
            Assert.Equal("write_file", approval.Call.Name);
            Assert.True(_host.Tasks.Decide(approval, true));
            Assert.False(_host.Tasks.Decide(approval, true));
        }
        Assert.Single(reviewed);
        Assert.Equal(ModeStatus.Completed, _host.Workflows.Status(_chat.Id)!.Status);
        Assert.Equal("approved", File.ReadAllText(Path.Combine(_host.Workspace("default").Root, "review.md")));
    }

    [Fact]
    public async Task ConcurrentChildrenCannotHideOrReplaceAnUnansweredApproval()
    {
        _loop.Edit = true;
        var children = new[] { _host.CreateChat("default"), _host.CreateChat("default") };
        var parent = _host.Runtime.StartWorkflow(_chat.Id, "Review two separate operations", new(), async (turn, ct) =>
        {
            await Task.WhenAll(children.Select(c =>
                turn.TrackAsync(_host.Runtime.Start(c.Id, "Integrate the inspections"), c.Id, ct)));
            return "Reviewed";
        });
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var ids = new HashSet<string>();
        await foreach (var frame in parent.WatchAsync(limit.Token))
        {
            if (frame.Approval is not { } approval || !ids.Add(approval.ChatId)) continue;
            if (ids.Count == 1)
            {
                while (children.Any(c => _host.Runtime.Find(c.Id)?.Snapshot.Approval == null))
                    await Task.Delay(10, limit.Token);
                Assert.Equal(approval.Id, parent.Snapshot.Approval?.Id);
            }
            Assert.True(_host.Tasks.Decide(approval, false));
        }
        Assert.True(ids.SetEquals(children.Select(c => c.Id)));
        Assert.False(File.Exists(Path.Combine(_host.Workspace("default").Root, "review.md")));
    }

    [Fact]
    public async Task QaNeverAcceptsAModelClaimWithoutAnApprovedCommand()
    {
        var stopped = await Run("/ultraqa --tests");
        Assert.Equal(ModeStatus.Paused, stopped.Status);
        Assert.Empty(_loop.Requests);
        _host.SaveAgent(_host.CurrentAgent with { ShellEnabled = true });
        var result = await Run("/ultraqa resume");
        Assert.Equal(ModeStatus.Paused, result.Status);
        Assert.Contains("exit status", result.LastEvidence);
    }

    [Theory]
    [InlineData("echo verified", true)]
    [InlineData("echo unrelated", false)]
    public async Task CustomCheckPinsTheExactShellCommandAndNeedsAnOwnerDecision(string actual, bool expected)
    {
        _host.SaveAgent(_host.CurrentAgent with { ShellEnabled = true });
        _loop.Command = actual;
        var run = _host.StartTurn(_chat.Id, "/ultraqa --custom \"echo verified\"");
        var decisions = new HashSet<string>();
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (frame.Approval is not { } approval || !decisions.Add(approval.Id)) continue;
            Assert.Equal("execute_shell_command", approval.Call.Name);
            Assert.Contains("echo verified", approval.Call.Arguments);
            Assert.True(_host.Tasks.Decide(approval, true));
        }
        Assert.Equal(expected ? 1 : 0, decisions.Count);
        Assert.Equal(expected ? ModeStatus.Completed : ModeStatus.Paused, _host.Workflows.Status(_chat.Id)!.Status);
    }

    [Fact]
    public async Task InterruptedWorkersAreReconciledWithoutRepeatingTheirRequests()
    {
        _loop.Wait = true;
        var run = _host.StartTurn(_chat.Id, "/team Write an independent report");
        await _loop.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.True(_host.Runtime.Stop(_chat.Id, run.Snapshot.Info.Id));
        Assert.Equal(RunState.Cancelled, (await run.Completion.WaitAsync(Token)).State);
        var interrupted = _host.Workflows.Status(_chat.Id)!;
        Assert.Equal(ModeStatus.NeedsReconciliation, interrupted.Status);
        var child = Assert.Single(interrupted.Pending!.ChildIds);
        Assert.Equal(RunState.Cancelled, Assert.Single(_host.Store.Runs(child)).State);
        await _host.DisposeAsync();
        _host = new(_root.FullName, _loop);
        _loop.Wait = false;
        var result = await Run("/team resume");
        Assert.Equal(ModeStatus.Paused, result.Status);
        Assert.Null(result.Pending);
        Assert.Contains("interrupted", result.LastEvidence);
        Assert.Single(_loop.Requests);
        Assert.Empty(_host.Runtime.Active);
    }

    [Fact]
    public async Task ChatRemovalAndClearDiscardTheWorkflowJournal()
    {
        await Run("/ultrawork Inspect a report");
        _host.Store.ReplaceHistory(_chat.Id, []);
        Assert.Null(_host.Workflows.Status(_chat.Id));
        await Run("/ultrawork Inspect another report");
        _host.Store.DeleteChat(_chat.Id);
        Assert.Null(_host.Store.Setting("modes:" + _chat.Id));
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _root.Delete(true);
    }

    private sealed class Workers : IAgentLoop
    {
        public ConcurrentQueue<TurnRequest> Requests { get; } = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Overlapped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Wait, Edit, Overlap;
        public string? Command, Report;
        private int _inspections;

        public static string Prompt(TurnRequest request) => request.History.Last(m => m.Role == Role.User).Text;
        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken token)
        {
            Requests.Enqueue(request);
            Started.TrySetResult();
            if (Wait) await Task.Delay(Timeout.Infinite, token);
            var prompt = Prompt(request);
            bool inspection = prompt.Contains("Read-only inspection", StringComparison.Ordinal);
            if (inspection && Overlap)
            {
                if (Interlocked.Increment(ref _inspections) == 2) Overlapped.TrySetResult();
                await Overlapped.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            }
            if (Edit && prompt.Contains("Integrate the inspections", StringComparison.Ordinal))
            {
                var call = new ToolCall("edit", "write_file", """{"file_path":"review.md","content":"approved"}""");
                yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [call]));
                yield return new(TurnEventKind.Message, Message: await execute(call, token));
            }
            if (Command != null)
            {
                var call = new ToolCall("check", "execute_shell_command",
                    System.Text.Json.JsonSerializer.Serialize(new { command = Command }));
                yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [call]));
                yield return new(TurnEventKind.Message, Message: await execute(call, token));
            }
            var reply = prompt.StartsWith("Plan this mission", StringComparison.Ordinal)
                ? """{"userStories":[{"id":"one","title":"A checked report","acceptanceCriteria":["Includes the total"]}]}"""
                : Report ?? (inspection ? """{"verdict":"PASS","evidence":"independent finding"}""" :
                    """{"verdict":"PASS","evidence":"combined result"}""");
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, reply));
        }
    }
}
