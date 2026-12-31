using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Loops;
using QwenPaw.Runtime;

namespace QwenPaw.Host.Tests;

public sealed class LoopWorkflowTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-workflows-");
    private readonly Stages _stages = new();
    private readonly PawHost _host;
    private readonly ChatSpec _chat;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public LoopWorkflowTests()
    {
        _host = new(_root.FullName, _stages);
        _chat = _host.CreateChat("default");
    }

    [Fact]
    public async Task GoalRetriesWithIndependentFeedbackAndLeavesAnAuditableTranscript()
    {
        _stages.Revise = true;
        await RunAsync("/goal Check this result --max-iterations 3");
        var state = _host.Loops.Status(_chat.Id)!;
        Assert.Equal(LoopPhase.Completed, state.Phase);
        Assert.Equal(2, state.Iterations);
        Assert.Equal(48, state.TokensUsed);
        Assert.Equal(4, _stages.Requests.Count);
        Assert.Contains("candidate-output", _stages.Prompt(1));
        Assert.Contains("missing count", _stages.Prompt(2));
        Assert.Contains("Observed the expected count", _host.Store.History(_chat.Id).Last().Text);
        var children = _host.Store.Chats("default", true).Where(c => c.ParentChatId == _chat.Id).ToArray();
        Assert.Equal(4, children.Length);
        Assert.Equal(4, children.Select(c => c.SessionId).Distinct().Count());
        Assert.All(children, c => Assert.True(c.Archived && c.GroupId == state.Id));
        Assert.Contains(state.Id, await _host.ChatCommandAsync(_chat, "/goal status", Token));
        Assert.Equal("No loop history for this chat.", await _host.ChatCommandAsync(_chat, "/mission list", Token));
    }

    [Fact]
    public async Task ReviewedMissionIsRevisionBoundAndItsVerifierMustInspectTheSubmissionSeparately()
    {
        await RunAsync("/mission Make a report --verify \"Check headings\"");
        var plan = _host.Loops.Status(_chat.Id)!;
        Assert.Equal(LoopPhase.AwaitingConfirmation, plan.Phase);
        Assert.Empty(Assert.Single(_stages.Requests).Tools);
        var stale = _host.StartTurn(_chat.Id, $"/mission confirm {plan.Id} --revision {plan.Revision + 1}");
        Assert.Equal(RunState.Failed, (await stale.Completion.WaitAsync(Token)).State);
        Assert.Single(_stages.Requests);
        await RunAsync($"/mission confirm {plan.Id} --revision {plan.Revision}");
        Assert.Equal(LoopPhase.Completed, _host.Loops.Status(_chat.Id)!.Phase);
        Assert.Equal(3, _stages.Requests.Count);
        Assert.DoesNotContain("Check headings", _stages.Prompt(1));
        Assert.Contains("Check headings", _stages.Prompt(2));
        Assert.DoesNotContain("candidate-output", _stages.Prompt(2));
        Assert.Contains("\"complete\":true", _stages.Prompt(2));
        Assert.Contains(_stages.Requests[2].Tools, t => t.Name == "read_submission");
        Assert.DoesNotContain(_stages.Requests[1].Tools, t => t.Name == "read_submission");
        Assert.Contains(_stages.Requests[1].Tools, t => t.Name == "write_file");
        Assert.DoesNotContain(_stages.Requests[2].Tools, t => t.Name == "write_file");
        Assert.All(_stages.Requests, request =>
        {
            Assert.Equal(_chat.AgentId, request.AgentId);
            Assert.DoesNotContain(request.Tools, t => t.Name is "recall_history" or "delegate_to_agent");
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkerApprovalTargetsOneChildAndExcludesConcurrentParentTurns(bool allow)
    {
        _stages.Write = true;
        var parent = _host.StartTurn(_chat.Id, "/goal Create a report");
        ToolApproval? decision = null;
        await foreach (var frame in parent.WatchAsync(Token))
        {
            if (frame.Approval is not { } approval || decision != null) continue;
            decision = approval;
            Assert.NotEqual(parent.Snapshot.Info.Id, approval.RunId);
            Assert.NotEqual(_chat.Id, approval.ChatId);
            Assert.Throws<ChatBusyException>(() => _host.Runtime.Start(_chat.Id, "conflict"));
            Assert.True(_host.Tasks.Decide(approval, allow));
            Assert.False(_host.Tasks.Decide(approval, true));
        }
        Assert.NotNull(decision);
        Assert.Equal(allow, !_stages.ToolError);
        Assert.Equal(allow, File.Exists(Path.Combine(_host.Workspace("default").Root, "report.md")));
        Assert.Equal(1, _host.Loops.Status(_chat.Id)!.ToolCalls);
        Assert.Contains("\"write_file\":1", _stages.Prompt(1));
        Assert.DoesNotContain("report.md", _stages.Prompt(1));
        Assert.Empty(_host.Runtime.Active);
    }

    [Fact]
    public async Task ParentCancellationStopsTheWorkerAndRetainsPendingVerification()
    {
        _stages.Wait = true;
        var run = _host.StartTurn(_chat.Id, "/goal Inspect everything");
        await _stages.Started.Task.WaitAsync(Token);
        Assert.True(_host.Runtime.Stop(_chat.Id, run.Snapshot.Info.Id));
        Assert.Equal(RunState.Cancelled, (await run.Completion.WaitAsync(Token)).State);
        Assert.Empty(_host.Runtime.Active);
        var session = _host.Loops.Status(_chat.Id)!;
        Assert.Equal(LoopPhase.Paused, session.Phase);
        Assert.True(session.PendingVerification);
        _stages.Wait = false;
        await RunAsync("/goal resume " + session.Id);
        Assert.Equal(2, _stages.Requests.Count);
        Assert.StartsWith("Independently verify", _stages.Prompt(1));
    }

    [Fact]
    public async Task GoalProposalRequiresOptInAndApprovalAndWaitsForExplicitStart()
    {
        await RunAsync("first");
        Assert.DoesNotContain(_stages.Requests[0].Tools, t => t.Name == "create_goal");
        new LoopOptions(CreateGoal: true).Save(_host.Store, "default");
        var run = _host.StartTurn(_chat.Id, "propose a goal");
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (frame.Approval is not { } approval) continue;
            Assert.Equal("create_goal", approval.Call.Name);
            Assert.True(_host.Tasks.Decide(approval, true));
        }
        Assert.Equal(RunState.Completed, (await run.Completion).State);
        Assert.Equal(LoopPhase.Ready, _host.Loops.Status(_chat.Id)!.Phase);
        Assert.Equal(2, _stages.Requests.Count);
        Assert.Contains("/goal run goal-", _host.Store.History(_chat.Id).Single(m => m.Role == Role.Tool).Text);
    }

    [Fact]
    public void RestrictedChatsAndToolAllowlistsCannotStartAWorkflow()
    {
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(_chat.Id, "/goal Test",
            options: RunOptions.ScrollOnly()));
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(_chat.Id, "/goal Test",
            options: new(EnableTools: false)));
        var external = ChatSpec.Create("default", channel: "external");
        _host.Store.SaveChat(external);
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(external.Id, "/mission Test"));
        Assert.Empty(_stages.Requests);
    }

    private async Task RunAsync(string input)
    {
        var run = _host.StartTurn(_chat.Id, input);
        var result = await run.Completion.WaitAsync(Token);
        Assert.True(result.State == RunState.Completed, result.Error);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _root.Delete(true);
    }

    private sealed class Stages : IAgentLoop
    {
        public readonly List<TurnRequest> Requests = [];
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Wait, Write, Revise, ToolError;
        public string Prompt(int index) => Requests[index].History.Last(m => m.Role == Role.User).Text;

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var prompt = Prompt(Requests.Count - 1);
            Started.TrySetResult();
            if (Wait) await Task.Delay(Timeout.Infinite, cancellationToken);
            string reply;
            if (prompt.StartsWith("Plan this mission"))
                reply = """{"userStories":[{"id":"US-001","title":"Write a report","acceptanceCriteria":["File created"]}]}""";
            else if (prompt.Contains("Independently verify"))
                reply = Revise && Requests.Count == 2 ? """{"verdict":"FAIL","feedback":"missing count"}""" :
                    """{"verdict":"PASS","feedback":"Observed the expected count and format."}""";
            else
            {
                if (prompt == "propose a goal")
                {
                    var create = new ToolCall("new-id", "create_goal", """{"objective":"Review documents."}""");
                    yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [create]));
                    yield return new(TurnEventKind.Message, Message: await execute(create, cancellationToken));
                }
                if (Write)
                {
                    var call = new ToolCall("write-id", "write_file", """{"file_path":"report.md","content":"checked"}""");
                    yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [call]));
                    var result = await execute(call, cancellationToken);
                    ToolError = result.IsError;
                    yield return new(TurnEventKind.Message, Message: result);
                }
                reply = "candidate-output";
            }
            yield return new(TurnEventKind.Usage, Usage: new(10, 2));
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, reply));
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
