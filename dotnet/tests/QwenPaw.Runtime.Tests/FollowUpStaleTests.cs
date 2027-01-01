using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Runtime.Tests;

public sealed partial class FollowUpTests
{
    [Theory]
    [InlineData("instructions")]
    [InlineData("tools")]
    [InlineData("disabled")]
    [InlineData("default")]
    [InlineData("model")]
    [InlineData("endpoint")]
    [InlineData("key")]
    [InlineData("generation")]
    [InlineData("reasoning")]
    [InlineData("preference")]
    [InlineData("masked")]
    [InlineData("fallback")]
    [InlineData("fallback-profile")]
    [InlineData("fallback-reasoning")]
    [InlineData("pin")]
    [InlineData("archived")]
    [InlineData("group")]
    [InlineData("scroll")]
    [InlineData("summary")]
    [InlineData("summary-route")]
    [InlineData("summary-effort")]
    [InlineData("history")]
    [InlineData("identity")]
    public async Task ChangedInputsRequireManualReviewBeforeAnyNewRunOrMessage(string change)
    {
        var settings = new ScrollOptions(SummaryProviderId: _summary.Id);
        settings.Save(_store, _agent.Id);
        if (change == "masked") _runtime.SetChatReasoning(_chat, _primary, "high");
        var first = await Completed();
        Assert.True(first.CanContinueQueue);
        var chat = _store.GetChat(_chat.Id)!;
        switch (change)
        {
            case "instructions": _store.SaveAgent(_agent with { Instructions = "different instruction" }); break;
            case "tools": _store.SaveAgent(_agent with { ToolsEnabled = false }); break;
            case "disabled": _store.SaveAgent(_agent with { DisabledTools = ["other", "read_file"] }); break;
            case "default": _store.SaveAgent(_agent with { ProviderId = _summary.Id }); break;
            case "model": _store.SaveProvider(_primary with { Model = "other" }); break;
            case "endpoint": _store.SaveProvider(_primary with { BaseUrl = "https://different.invalid" }); break;
            case "key": _store.SaveProvider(_primary with { KeyVariable = "SYNTHETIC_OTHER_NAME" }); break;
            case "generation": _store.SaveProvider(_primary with { Stop = ["other"] }); break;
            case "reasoning":
            case "masked": _store.SaveProvider(_primary with { ReasoningEffort = "low" }); break;
            case "preference": _runtime.SetChatReasoning(chat, _primary, "high"); break;
            case "fallback": _store.SaveAgent(_agent with { FallbackProviderId = null }); break;
            case "fallback-profile": _store.SaveProvider(_backup with { Model = "changed" }); break;
            case "fallback-reasoning": _store.SaveProvider(_backup with { ReasoningEffort = "high" }); break;
            case "pin": _runtime.SetChatProvider(chat, _primary); break;
            case "archived": _store.SaveChat(chat with { Archived = true }); break;
            case "group": _store.SaveChat(chat with { GroupId = "other" }); break;
            case "scroll": (settings with { RecallPageBytes = 4200 }).Save(_store, _agent.Id); break;
            case "summary": (settings with { SummaryProviderId = _backup.Id }).Save(_store, _agent.Id); break;
            case "summary-route": _store.SaveProvider(_summary with { BaseUrl = "https://moved.invalid" }); break;
            case "summary-effort": _store.SaveProvider(_summary with { ReasoningEffort = "high" }); break;
            case "history": _store.Append(_chat.Id, new(Role.Assistant, "Fixture answer.")); break;
            case "identity":
                _store.DeleteChat(_chat.Id);
                _store.SaveChat(ChatSpec.Create(_agent.Id) with { Id = _chat.Id });
                break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        Rejected(first);
    }

    [Theory]
    [InlineData("primary", true)]
    [InlineData("fallback", true)]
    [InlineData("effort", false)]
    [InlineData("other", false)]
    public async Task OnlyTheExactRequestedPrimaryOrFallbackCanSupplyTheFinalReply(string route, bool eligible)
    {
        _loop.Reply = route;
        var first = await Completed();
        Assert.Equal(eligible, first.CanContinueQueue);
        if (!eligible) Rejected(first);
    }

    [Fact]
    public async Task ADeletedConversationCannotBeRecreatedByQueuedText()
    {
        var first = await Completed();
        _store.DeleteChat(_chat.Id);
        Assert.Throws<InvalidOperationException>(() => _runtime.StartFollowUp(first, "queued"));
        Assert.Null(_store.GetChat(_chat.Id));
        Assert.Empty(_store.Runs(_chat.Id));
    }

    [Fact]
    public async Task AnInFlightModelChangeCannotBecomeTheApprovedRouteAtCompletion()
    {
        _loop.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _runtime.Start(_chat.Id, "first");
        await _loop.Started.Task.WaitAsync(Token);
        _store.SaveProvider(_primary with { Model = "new-model" });
        _loop.Hold.SetResult();
        Assert.Equal(RunState.Completed, (await first.Completion.WaitAsync(Token)).State);
        Rejected(first);
    }

    [Fact]
    public async Task ASecondRuntimeCannotSpendTheReceiptAndOrdinaryTitleUpdatesDoNotBreakIt()
    {
        var expected = _runtime.SetChatReasoning(_chat, _primary, "high");
        var first = await Completed();
        await using var other = new PawRuntime(_root.FullName, _store, new Loop(), _ => _workspace);
        Rejected(first, other);
        Assert.True(first.CanContinueQueue);
        _store.SaveChat(expected with { Name = "automatic title", Pinned = true });
        var next = _runtime.StartFollowUp(first, "owner");
        Assert.Equal(RunState.Completed, (await next.Completion.WaitAsync(Token)).State);
        Assert.Equal("high", _loop.Requests[^1].Provider.ReasoningEffort);
        Assert.Equal("low", _loop.Requests[^1].Fallback?.ReasoningEffort);
    }

    [Fact]
    public async Task TheChatLeaseProtectsAdmissionAcrossIndependentProfileConnections()
    {
        var first = await Completed();
        using var store = new PawStore(_root.FullName);
        var loop = new Loop { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var other = new PawRuntime(_root.FullName, store, loop, _ => _workspace);
        var second = other.Start(_chat.Id, "intervening");
        await loop.Started.Task.WaitAsync(Token);
        Assert.Throws<ChatBusyException>(() => _runtime.StartFollowUp(first, "racing"));
        loop.Hold.SetResult();
        Assert.Equal(RunState.Completed, (await second.Completion.WaitAsync(Token)).State);
        Rejected(first);
        Assert.Equal(2, _store.Runs(_chat.Id).Count);
        Assert.Equal(4, _store.History(_chat.Id).Count);
        Assert.Single(_loop.Requests);
    }

    [Theory]
    [InlineData(RunState.Failed)]
    [InlineData(RunState.Running)]
    public async Task AnInterveningRunWithoutAnAppendedMessagePreventsAdmissionAndRecoverySideEffects(RunState state)
    {
        var first = await Completed();
        using var store = new PawStore(_root.FullName);
        var earlier = first.Snapshot.Info.StartedAt.AddSeconds(-5);
        var inserted = new RunInfo("other", _chat.Id, _primary.Id, _primary.Model, state, earlier,
            state == RunState.Failed ? earlier.AddSeconds(1) : null);
        store.SaveRun(inserted);
        Assert.Equal(first.Snapshot.Info, _store.Runs(_chat.Id)[0]);
        Rejected(first);
        Assert.Equal(inserted, _store.Runs(_chat.Id)[1]);
        Assert.Equal(2, _store.History(_chat.Id).Count);
    }

    [Fact]
    public async Task SimultaneousAdmissionHasOnlyOneWinnerEvenWhenTheSuccessorFinishesQuickly()
    {
        var first = await Completed();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<LiveRun?> Race(int index)
        {
            await gate.Task.WaitAsync(Token);
            try { return _runtime.StartFollowUp(first, "racer " + index); }
            catch (InvalidOperationException) { return null; }
        }
        var tasks = Enumerable.Range(0, 12).Select(Race).ToArray();
        gate.SetResult();
        var winner = Assert.Single((await Task.WhenAll(tasks)).OfType<LiveRun>());
        Assert.Equal(RunState.Completed, (await winner.Completion.WaitAsync(Token)).State);
        Assert.False(first.CanContinueQueue);
        Rejected(first);
        Assert.Equal(2, _store.Runs(_chat.Id).Count);
        Assert.Equal(2, _store.History(_chat.Id).Count(m => m.Role == Role.User));
        Assert.Equal(2, _loop.Requests.Count);
    }
}
