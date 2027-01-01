using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Runtime.Tests;

public sealed partial class ScrollRecoveryTests
{
    [Fact]
    public void EstimateIncludesTheLastReplyAndOnlyCompleteToolGroups()
    {
        Add(new(Role.System, "system instructions"));
        Add(new(Role.User, "prior") { ContextTag = "scroll_memory" });
        Add(new(Role.User, "user"));
        Add(new(Role.Assistant, "ignored", [new("a", "read", "{}"), new("b", "read", "{}")]));
        Add(new(Role.Tool, "incomplete", ToolCallId: "a"));
        Add(new(Role.Assistant, "go", [new("c", "read", "{}"), new("d", "read", "{}")]));
        Add(new(Role.Tool, "one", ToolCallId: "d"));
        Add(new(Role.Tool, "duplicate", ToolCallId: "d"));
        Add(new(Role.Tool, "wrong", ToolCallId: "c", ToolName: "list"));
        Add(new(Role.Tool, "two", ToolCallId: "c"));
        Add(new(Role.Assistant, "ignored", IsPartial: true));
        Add(new(Role.Assistant, "done", Reasoning: "why"));
        Tool(9, "incomplete", partial: true);
        var estimate = Manager().Estimate(_provider, Token);
        Assert.Equal(new ScrollUsage(5, 4, 9, 6, 0, 2000, null), estimate);
        Assert.Equal(19, estimate.Tokens);
        Assert.Equal(.95, estimate.Percent);
        Assert.Null(_store.Setting("scroll:" + _chat.Id));
    }

    [Fact]
    public async Task ReopenedEstimateUsesTheCurrentBudgetAndLeavesTheLastInputAlone()
    {
        Add(new(Role.User, "original"));
        Add(new(Role.Assistant, new string('a', 1300)));
        Add(new(Role.User, "new"));
        var result = await Manager().PrepareAsync(_provider, "system", [], force: true, cancellationToken: Token);
        Assert.Equal(2, result.Evicted);
        var banner = Assert.Single(result.Messages, message => message.ContextTag == "scroll_memory");
        Add(new(Role.Assistant, "done"));
        string? before = _store.Setting("scroll:" + _chat.Id);
        var reopened = Manager();
        var estimate = reopened.Estimate(_provider, Token);
        Assert.Equal(new ScrollUsage(2, 3, 4, 0, banner.Text.Length, 2000, result.Tokens), estimate);
        var switched = reopened.Estimate(_provider with { ContextSize = 32768 }, Token);
        Assert.Equal(32768, switched.ContextSize);
        Assert.Null(switched.LastInputTokens);
        Assert.Null(reopened.Estimate(_provider with { Id = "other" }, Token).LastInputTokens);
        Assert.Null(reopened.Estimate(_provider with { Model = "other" }, Token).LastInputTokens);
        Assert.Equal(estimate, reopened.Estimate(_provider, Token));
        Assert.Equal(before, _store.Setting("scroll:" + _chat.Id));
        Assert.Equal(4, _store.History(_chat.Id).Count);
    }

    [Fact]
    public async Task ProjectedToolPreviewsAreCountedInsteadOfTheirFullPayload()
    {
        Add(new(Role.User, "user"));
        Tool(1, new string('x', 9000));
        Add(new(Role.Assistant, "done"));
        var manager = new ScrollContextManager(_store, _chat, new(ToolPreviewBytes: 512), new CharacterCounter());
        var estimate = manager.Estimate(_provider, Token);
        var result = await manager.PrepareAsync(_provider, "system", [], cancellationToken: Token);
        Assert.Equal(result.Tokens - "system".Length, estimate.Tokens);
        Assert.InRange(estimate.ToolTokens, 1, 512);
        Assert.Equal(9000, _store.History(_chat.Id).Single(m => m.Role == Role.Tool).Text.Length);
    }

    [Fact]
    public void CancelledEstimateDoesNotSaveOrAcknowledgeAProjection()
    {
        Add(new(Role.User, "retained"));
        var manager = Manager();
        Assert.Throws<OperationCanceledException>(() => manager.Estimate(_provider, new(true)));
        Assert.Null(_store.Setting("scroll:" + _chat.Id));
        Assert.Null(manager.State.Acknowledged);
    }
}
