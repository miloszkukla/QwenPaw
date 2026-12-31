using System.Runtime.CompilerServices;
using QwenPaw.Advisor;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

namespace QwenPaw.Host.Tests;

public sealed class AdvisorTests : IAsyncDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-advisor-host-");
    private readonly Transport _loop = new();
    private readonly PawHost _host;
    private readonly ChatSpec _chat;
    private static readonly AdvisorOptions Options = new(true, MaxConsults: 1,
        AdvisorProviderId: "codex", WorkerProviderId: "ollama", AdvisorThinking: "inherit");

    public AdvisorTests()
    {
        _host = new(_root.FullName, _loop);
        _chat = _host.CreateChat("default", providerId: "dashscope");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivatePlanningAndConsultationUseTheSelectedModelsAndPersistUsage(bool scroll)
    {
        _host.SaveAdvice("default", Options);
        (ScrollOptions.Load(_host.Store, "default") with { Enabled = scroll }).Save(_host.Store, "default");
        _loop.Consult = true;
        await _host.Workspace("default").WriteTextAsync("ADVISOR.md", "SAPPHIRE guide", Token);
        var run = await _host.StartTurn(_chat.Id, "/advisor Find the invoice.").Completion.WaitAsync(Token);
        Assert.True(run.State == RunState.Completed, run.Error);
        Assert.Equal("ollama", run.ProviderId);
        Assert.Equal("dashscope", _host.Chat(_chat.Id).ProviderId);
        Assert.Equal(["advisor-plan", "advisor-consult", "worker"], run.UsageSlices!.Select(s => s.Purpose));
        Assert.Equal(["codex", "codex", "ollama"], run.UsageSlices!.Select(s => s.ProviderId));
        Assert.Equal(new TokenUsage(30, 12, 3), run.Usage);
        Assert.Equal(["codex", "ollama", "codex"], _loop.Calls.Select(r => r.Provider.Id));
        Assert.All(_loop.Calls, r =>
        {
            Assert.Null(r.Fallback);
            Assert.Equal("default", r.AgentId);
        });
        var planner = _loop.Calls[0];
        Assert.Equal(_host.Provider("codex").ReasoningEffort, planner.Provider.ReasoningEffort);
        Assert.Empty(planner.Tools);
        Assert.Contains(planner.History, m => m.Text.Contains("SAPPHIRE guide"));
        Assert.Empty(_loop.Calls[2].Tools);
        var request = _loop.Calls[1];
        Assert.Contains(request.Tools, t => t.Name == "consult_advisor");
        Assert.Equal(scroll, request.Tools.Any(t => t.Name == "recall_history"));
        Assert.Equal("Find the invoice.", Assert.Single(request.History, m => m.IsRequest).Text);
        var plan = request.History.Where(m => m.ContextTag == "advisor_plan").ToArray();
        Assert.Equal(2, plan.Length);
        Assert.Equal(plan[1].ToolCallId, Assert.Single(plan[0].ToolCalls!).Id);
        Assert.Contains("Check the date", plan[1].Text);
        Assert.Contains(_loop.Refreshed!, m => m.Text.Contains("Check the item"));
        Assert.DoesNotContain(_host.Store.History(_chat.Id), m => m.Text.Contains("SAPPHIRE guide"));
        Assert.Contains("1/1", _host.AdvisorCommand(_chat, "status"));
        Assert.Contains("Check the item", _host.AdvisorCommand(_chat, "transcript"));
        _loop.Consult = false;
        Assert.Equal(RunState.Completed, (await _host.StartTurn(_chat.Id, "Next.").Completion.WaitAsync(Token)).State);
        Assert.Equal(4, _loop.Calls.Count);
        Assert.DoesNotContain(_loop.Calls[^1].Tools, t => t.Name == "consult_advisor");
        Assert.Contains("off", await _host.ChatCommandAsync(_chat, "/advisor off", Token));
        var regular = await _host.StartTurn(_chat.Id, "Regular chat.").Completion.WaitAsync(Token);
        Assert.Equal("dashscope", regular.ProviderId);
    }

    [Fact]
    public async Task DeletingAChatErasesItsInactiveAdvisorTranscriptAndIdleSubscription()
    {
        _host.SaveAdvice("default", Options);
        var result = await _host.StartTurn(_chat.Id, "/advisor Find the invoice.").Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, result.State);
        var transcript = _host.ActiveAdvisor(_chat)!.TranscriptPath!;
        Assert.True(File.Exists(transcript));
        _host.EndAdvice(_chat);
        _host.Proactive.Configure("default", _chat.Id, true);
        var other = _host.CreateChat("default");
        _host.Proactive.Configure("default", other.Id, true);
        using (_host.Runtime.ReserveIdle(_chat.Id))
            await Assert.ThrowsAsync<ChatBusyException>(() => _host.DeleteConversationAsync(_chat.Id));
        Assert.True(File.Exists(transcript));
        Assert.True(_host.Proactive.Status("default", _chat.Id).Enabled);
        await _host.DeleteConversationAsync(_chat.Id);
        Assert.Null(_host.Store.GetChat(_chat.Id));
        Assert.False(File.Exists(transcript));
        Assert.Equal(0, _host.Proactive.Clear("default", _chat.Id));
        Assert.True(_host.Proactive.Status("default", other.Id).Enabled);
    }

    [Fact]
    public async Task DisablingToolsBlocksGroundingAndLiveConsults()
    {
        _host.SaveAdvice("default", Options);
        _host.SaveAgent(_host.Agent("default") with { DisabledTools = ["consult_advisor", "list_files", "read_file"] });
        await _host.Workspace("default").WriteTextAsync("ADVISOR.md", "SAPPHIRE guide", Token);
        await _host.Workspace("default").WriteTextAsync("classified-title.md", "private", Token);
        var result = await _host.StartTurn(_chat.Id, "/advisor Hello").Completion.WaitAsync(Token);
        Assert.True(result.State == RunState.Completed, result.Error);
        Assert.DoesNotContain(_loop.Calls[0].History,
            m => m.Text.Contains("SAPPHIRE") || m.Text.Contains("classified-title"));
        Assert.DoesNotContain(_loop.Calls[1].Tools, t => t.Name == "consult_advisor");
    }

    [Fact]
    public async Task ChatActivationIsExplicitAndNeverChangesOrdinaryOrRestrictedChats()
    {
        Assert.Contains("Enable Advisor", await _host.ChatCommandAsync(_chat, "/advisor on", Token));
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(_chat.Id, "/advisor Hello"));
        _host.SaveAdvice("default", Options);
        Assert.Throws<InvalidOperationException>(() =>
            _host.StartTurn(_chat.Id, "/advisor Hello", options: RunOptions.ScrollOnly()));
        Assert.Null(_host.ActiveAdvisor(_chat));
        Assert.Contains("on", await _host.ChatCommandAsync(_chat, "/advisor on", Token));
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(_chat.Id, "/mission test"));
        Assert.Throws<InvalidOperationException>(() =>
            _host.StartTurn(_chat.Id, "Message", options: new(Interactive: false)));
        Assert.Throws<InvalidOperationException>(() =>
            _host.StartTurn(_chat.Id, "Message", options: new(EnableTools: false)));
        Assert.Empty(_host.Store.History(_chat.Id));
        var channel = ChatSpec.Create("default", channel: "telegram");
        _host.Store.SaveChat(channel);
        Assert.Throws<InvalidOperationException>(() => _host.AdvisorCommand(channel, "on"));
        var other = _host.CreateChat("default", providerId: "dashscope");
        var ordinary = await _host.StartLiteral(other.Id, "/advisor literal text").Completion.WaitAsync(Token);
        Assert.Equal("dashscope", ordinary.ProviderId);
        Assert.Null(_host.ActiveAdvisor(other));
        Assert.Equal("/advisor literal text", _host.Store.History(other.Id).First().Text);
        await using var reloaded = new PawHost(_root.FullName, _loop);
        Assert.Equal(Options, reloaded.Advice("default"));
        Assert.Null(reloaded.ActiveAdvisor(_chat));
        reloaded.SaveAdvice("default", new());
        await _host.StartTurn(_chat.Id, "No advice.").Completion.WaitAsync(Token);
        Assert.Null(_host.ActiveAdvisor(_chat));
        Assert.All(_loop.Calls, r => Assert.Equal("dashscope", r.Provider.Id));
    }

    [Fact]
    public async Task PlannerFailureDoesNotRedirectTheWorkerOrInventToolOutput()
    {
        _host.SaveAdvice("default", Options);
        _loop.FailPlanner = true;
        var run = await _host.StartTurn(_chat.Id, "/advisor Continue.").Completion.WaitAsync(Token);
        Assert.True(run.State == RunState.Completed, run.Error);
        Assert.Equal("ollama", run.ProviderId);
        Assert.Equal(1, _loop.Calls.Count(c => c.Provider.Id == "ollama"));
        Assert.InRange(_loop.Calls.Count(c => c.Provider.Id == "codex"), 1, 3);
        Assert.DoesNotContain(_host.Store.History(_chat.Id), m => m.Role == Role.Tool);
    }

    [Fact]
    public async Task FailedWorkerActionsCauseAnIndependentBoundedReview()
    {
        _loop.TriggerFailure = true;
        _host.SaveAdvice("default", Options with { PlanEnabled = false, Intervention = new(ConsecutiveFailures: 1) });
        var run = await _host.StartTurn(_chat.Id, "/advisor Continue.").Completion.WaitAsync(Token);
        Assert.True(run.State == RunState.Completed, run.Error);
        Assert.Equal(["ollama", "codex"], _loop.Calls.Select(r => r.Provider.Id));
        Assert.Equal(2, _loop.Refreshed!.Count(m => m.ContextTag == "advisor_followup"));
        Assert.Contains(run.UsageSlices!, s => s.Purpose == "advisor-followup");
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _root.Delete(true);
    }

    private sealed class Transport : IAgentLoop
    {
        public bool Consult { get; set; }
        public bool FailPlanner { get; set; }
        public bool TriggerFailure { get; set; }
        public List<TurnRequest> Calls { get; } = [];
        public IReadOnlyList<ChatMessage>? Refreshed { get; private set; }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Calls.Add(request);
            string reply = "Done";
            if (request.Provider.Id == "codex")
            {
                if (FailPlanner) throw new InvalidOperationException("Transport unavailable.");
                reply = TriggerFailure ? "ADJUST\nCheck the date." : Calls.Count == 1 ? "Check the date." : "Check the item.";
            }
            else if (Consult || TriggerFailure)
            {
                await request.RefreshContext!(false, cancellationToken);
                var call = TriggerFailure ? new ToolCall("bad", "unknown", "{}") :
                    new ToolCall("ask", "consult_advisor", """{"question":"Next step?"}""");
                yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [call]));
                var result = await execute(call, cancellationToken);
                yield return new(TurnEventKind.Message, Message: result);
                Refreshed = await request.RefreshContext(false, cancellationToken);
            }
            yield return new(TurnEventKind.Usage, Usage: new(10, 4, 1));
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, reply));
        }
    }
}
