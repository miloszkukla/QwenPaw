using QwenPaw.Advisor;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Visual;

namespace QwenPaw.Runtime.Tests;

public sealed partial class FollowUpTests
{
    private static RunOptions ChatOnly() => new(AllowDelegation: false, EnableTools: false, IncludeWorkspace: false);

    [Theory]
    [InlineData("full", true)]
    [InlineData("chat", false)]
    [InlineData("scroll", true)]
    [InlineData("visual", true)]
    [InlineData("no-scroll", false)]
    [InlineData("no-tools", false)]
    [InlineData("no-recall", false)]
    public async Task OrdinaryComposersQueueAtMostRecallWithoutReopeningWorkspaceOrRemoteServices(string mode, bool recall)
    {
        new ScrollOptions(Enabled: mode != "no-scroll", AllowCrossAgentRecall: true, EnableHistoryQueries: true)
            .Save(_store, _agent.Id);
        if (mode == "no-tools") _store.SaveAgent(_agent with { ToolsEnabled = false });
        if (mode == "no-recall") _store.SaveAgent(_agent with { DisabledTools = ["recall_history"] });
        var options = mode switch
        {
            "chat" => ChatOnly(),
            "scroll" => RunOptions.ScrollOnly(),
            "visual" => new RunOptions(VisualEffort: VisualEffort.Low),
            _ => new RunOptions()
        };
        var first = await Completed(options with { InteractiveAnswers = true });
        Assert.True(first.SupportsFollowUp);
        Assert.True(first.CanContinueQueue);
        Assert.Equal(recall, first.FollowUpUsesScroll);
        var calls = (_workspace.Builds, _memories, _completed, _decisions, _extensions);
        var previous = first;
        foreach (var prompt in new[] { "second", "third" })
        {
            var next = _runtime.StartFollowUp(previous, " " + prompt + " ");
            Assert.False(previous.CanContinueQueue);
            Assert.Equal(RunState.Completed, (await next.Completion.WaitAsync(Token)).State);
            Assert.True(next.SupportsFollowUp);
            Assert.True(next.CanContinueQueue);
            Assert.Equal(recall, next.FollowUpUsesScroll);
            var request = _loop.Requests[^1];
            Assert.Equal(_agent.Id, request.AgentId);
            Assert.Equal(_primary.Id, request.Provider.Id);
            Assert.Equal(_backup.Id, request.Fallback?.Id);
            Assert.Equal(prompt, request.History.Last(m => m.Role == Role.User).Text);
            if (recall) Assert.Equal("recall_history", Assert.Single(request.Tools).Name);
            else Assert.Empty(request.Tools);
            Assert.DoesNotContain(request.History, m => m.Text.Contains("WORKSPACE_SENTINEL", StringComparison.Ordinal));
            Assert.Equal(calls, (_workspace.Builds, _memories, _completed, _decisions, _extensions));
            previous = next;
        }
        Assert.Equal(new[] { "first", "second", "third" },
            _store.History(_chat.Id).Where(m => m.Role == Role.User).Select(m => m.Text));
        Assert.Equal(3, _store.Runs(_chat.Id).Count);
        Rejected(first);
    }

    [Fact]
    public async Task AFollowUpIsUnavailableWhileRunningAndAfterStop()
    {
        _loop.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _runtime.Start(_chat.Id, "first");
        await _loop.Started.Task.WaitAsync(Token);
        Assert.True(first.SupportsFollowUp);
        Assert.False(first.CanContinueQueue);
        Rejected(first);
        Assert.True(_runtime.Stop(_chat.Id, first.Snapshot.Info.Id));
        Assert.Equal(RunState.Cancelled, (await first.Completion.WaitAsync(Token)).State);
        Assert.False(first.CanContinueQueue);
        Rejected(first);
    }

    [Fact]
    public async Task InvalidQueuedTextDoesNotConsumeThePredecessorOrCreateAnyData()
    {
        var first = await Completed();
        foreach (string value in new[] { "", " \n\t", "/new", "//literal", "\u3000 /clear", new string('x', 16385) })
            Assert.Throws<ArgumentException>(() => _runtime.StartFollowUp(first, value));
        Assert.Single(_store.Runs());
        Assert.Equal(2, _store.History(_chat.Id).Count);
        Assert.True(first.CanContinueQueue);
        string text = new('界', 16384);
        var next = _runtime.StartFollowUp(first, text);
        Assert.Equal(RunState.Completed, (await next.Completion.WaitAsync(Token)).State);
        Assert.Equal(text, _store.History(_chat.Id)[2].Text);
    }

    [Theory]
    [InlineData("special")]
    [InlineData("direct")]
    [InlineData("skill")]
    [InlineData("tools")]
    [InlineData("advisor")]
    [InlineData("workflow")]
    [InlineData("project")]
    [InlineData("selected")]
    [InlineData("unattended")]
    [InlineData("scoped")]
    [InlineData("shell")]
    [InlineData("limit")]
    [InlineData("slash")]
    [InlineData("restricted")]
    public async Task SpecialOptionsNeverSupplyAnAdmissionReceipt(string mode)
    {
        var options = mode switch
        {
            "special" => new RunOptions(AllowDelegation: false),
            "direct" => RunOptions.SkillOnly() with { RequiredSkill = new("test") },
            "skill" => new RunOptions { RequiredSkill = new("test") },
            "tools" => new RunOptions(AllowedTools: ["read_file"]),
            "selected" => RunOptions.SelectTools(["read_file"]),
            "unattended" => new RunOptions(Interactive: false),
            "scoped" => new RunOptions { ScopedTools = [External() with { Definition = new("other_scope", "Tool", "{}") }] },
            "shell" => new RunOptions { OnlyShellCommand = "nothing" },
            "limit" => new RunOptions(MaxToolCalls: 1),
            "advisor" => new RunOptions
            {
                Advice = new(new AdvisorSession(_agent.Id, _chat.Id), new(Enabled: true, PlanEnabled: false),
                    _primary.Id, _backup.Id, _ => Task.FromResult(new AdvisorGrounding(null, null)))
            },
            "restricted" => new RunOptions(EnableTools: false),
            _ => new RunOptions()
        };
        var run = mode switch
        {
            "workflow" => _runtime.StartWorkflow(_chat.Id, "workflow", options, (_, _) => Task.FromResult("done")),
            "project" => _runtime.StartProject(_chat, "project", null,
                [new ToolBinding(new("project_read", "Read", "{}", true), _workspace.ExecuteAsync) { Review = _ => new() }]),
            _ => _runtime.Start(_chat.Id, mode == "slash" ? " \n /command" : "first", options: options)
        };
        Assert.False(run.SupportsFollowUp);
        await run.Completion.WaitAsync(Token);
        Assert.False(run.CanContinueQueue);
        Rejected(run);
    }

    [Theory]
    [InlineData("remote", "local", "console")]
    [InlineData("chat", "other", "console")]
    [InlineData("chat", "local", "telegram")]
    [InlineData("automation", "local", "console")]
    [InlineData("import-codex", "local", "console")]
    [InlineData("subagent", "local", "console")]
    public async Task OnlyAnInteractiveLocalOwnerConversationCanQueue(string source, string user, string channel)
    {
        var other = ChatSpec.Create(_agent.Id, userId: user, channel: channel, source: source);
        _store.SaveChat(other);
        var run = await Completed(chatId: other.Id);
        Assert.False(run.SupportsFollowUp);
        Assert.False(run.CanContinueQueue);
        Rejected(run);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("partial")]
    [InlineData("blank")]
    [InlineData("call")]
    [InlineData("user")]
    [InlineData("error")]
    [InlineData("fail")]
    public async Task SuccessRequiresACompletedVisibleAssistantReply(string reply)
    {
        _loop.Reply = reply;
        var first = _runtime.Start(_chat.Id, "first");
        await first.Completion.WaitAsync(Token);
        Assert.False(first.CanContinueQueue);
        Rejected(first);
    }
}
