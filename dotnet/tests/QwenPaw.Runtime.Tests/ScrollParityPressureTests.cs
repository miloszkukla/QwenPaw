using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Runtime.Tests;

public sealed partial class ScrollRecoveryTests
{
    private sealed class ScrollParityCounter(bool ignoreReasoning = false) : ITokenCounter
    {
        public bool RejectRecount { get; set; }
        public int Count(string text) => text.Length;
        public int Count(ChatMessage message)
        {
            if (RejectRecount && message is { Role: Role.Assistant, Reasoning: null })
                throw new InvalidDataException("Synthetic recount failure");
            return message.Text.Length + (ignoreReasoning ? 0 : message.Reasoning?.Length ?? 0);
        }
    }

    // Mirrors upstream _batch_fold_seen_active_thinking. Only a successful
    // recount with positive savings can commit a request-time omission.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScrollParityRejectedReasoningFoldNeverAffectsLaterInput(bool failRecount)
    {
        var counter = new ScrollParityCounter(ignoreReasoning: !failRecount);
        var manager = new ScrollContextManager(_store, _chat, counter: counter);
        var thought = new string('r', 100);
        Add(new(Role.User, "Run"));
        Add(new(Role.Assistant, "Ready", Reasoning: thought));
        await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);
        manager.Acknowledge("answer", "answer");

        var instructions = new string('p', 1700);
        if (failRecount)
        {
            counter.RejectRecount = true;
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                manager.PrepareAsync(_provider, instructions, [], cancellationToken: Token));
            counter.RejectRecount = false;
        }
        else
        {
            var window = await manager.PrepareAsync(_provider, instructions, [], cancellationToken: Token);
            Assert.Equal(0, window.ReasoningFolded);
            Assert.Equal(thought, window.Messages[^1].Reasoning);
        }

        Assert.Empty(manager.State.FoldedReasoning);
        var retried = await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);
        Assert.Equal(thought, retried.Messages[^1].Reasoning);
        var restored = await Manager().PrepareAsync(_provider, "", [], cancellationToken: Token);
        Assert.Equal(thought, restored.Messages[^1].Reasoning);
    }

    [Fact]
    public async Task ScrollParityAcknowledgedReasoningRelievesPressureBeforeOlderTools()
    {
        Add(new(Role.User, "Explore"));
        var prior = new ChatMessage(Role.Assistant, "Previous", Reasoning: new string('r', 450));
        Add(prior);
        var original = Tool(0, new string('x', 320));
        for (int i = 1; i < 6; i++) Tool(i, new string('y', 180));
        var manager = Manager();
        await manager.PrepareAsync(_provider with { ContextSize = 4000 }, "", [], cancellationToken: Token);
        manager.Acknowledge("answer", "answer");

        var unread = new ChatMessage(Role.Assistant, "Latest", Reasoning: new string('u', 180));
        Add(unread);
        var next = Manager();
        var view = await next.PrepareAsync(_provider, "", [], cancellationToken: Token);

        Assert.Equal(1, view.ReasoningFolded);
        Assert.Equal(1, view.Folded);
        Assert.Equal(0, view.ActiveFolded);
        Assert.True(view.Tokens < 1600);
        Assert.Null(Assert.Single(view.Messages, m => m.Id == prior.Id).Reasoning);
        Assert.Equal(unread.Reasoning, view.Messages[^1].Reasoning);
        Assert.Equal(original.Text, Assert.Single(view.Messages, m => m.Id == original.Id).Text);
        Assert.Equal(prior.Reasoning, _store.History(_chat.Id).Single(m => m.Id == prior.Id).Reasoning);
    }

    [Fact]
    public async Task ScrollParityCallerCancellationDuringSummaryLeavesTheArchiveUnchanged()
    {
        Add(new(Role.User, "Prior question"));
        Add(new(Role.Assistant, "Prior answer"));
        Add(new(Role.User, "Current question"));
        var manager = Manager();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var model = _provider with { ContextSize = 8000 };
        int attempts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.PrepareAsync(model, "", [], (_, token) =>
        {
            attempts++;
            cancellation.Cancel();
            return Task.FromCanceled<string>(token);
        }, force: true, cancellationToken: cancellation.Token));

        Assert.Equal(1, attempts);
        Assert.Equal(0, manager.State.Through);
        Assert.Empty(manager.State.Index.Tiers);
        var restored = await Manager().PrepareAsync(model, "", [], cancellationToken: Token);
        Assert.Equal(["Prior question", "Prior answer", "Current question"],
            restored.Messages.Skip(1).Select(m => m.Text));
    }

    [Theory]
    [InlineData(220, 1750, 1)]
    [InlineData(980, 980, 0)]
    public async Task ScrollParityManualPressureReclaimsTheLargestResultFirstAndStopsAtReserve(
        int firstLength, int secondLength, int foldedIndex)
    {
        Add(new(Role.User, "Archive this"));
        Add(new(Role.Assistant, "Archived"));
        Add(new(Role.User, "Retain this entire turn"));
        var outputs = new[] { Tool(0, new string('x', firstLength)), Tool(1, new string('y', secondLength)) };
        var folded = outputs[foldedIndex];
        var retained = outputs[1 - foldedIndex];
        for (int i = 2; i < 7; i++) Tool(i, new string('r', 20));
        Add(new(Role.User, "What happened?"));

        // The middle turn initially fits the 2,400-character reserve. The
        // new banner and instructions then force one additional live fold.
        var model = _provider with { ContextSize = 24_000 };
        var view = await Manager().PrepareAsync(model, new string('p', 200), [], force: true, cancellationToken: Token);

        Assert.Equal(2, view.Evicted);
        Assert.Equal(1, view.LiveFolded);
        Assert.Equal(retained.Text, Assert.Single(view.Messages, m => m.Id == retained.Id).Text);
        var pointer = Assert.Single(view.Messages, m => m.Id == folded.Id).Text;
        Assert.Contains(folded.ToolCallId!, pointer);
        Assert.True(view.Tokens <= 2400);
        Assert.True(view.Tokens - pointer.Length + folded.Text.Length > 2400);
    }

    [Fact]
    public async Task ScrollParityRestoredFoldCannotHideAnIneligibleShortResult()
    {
        Add(new(Role.User, "Current turn"));
        var shortResult = Tool(0, string.Concat(Enumerable.Repeat("🟢", 200)));
        for (int i = 1; i < 6; i++) Tool(i, "Newer");
        Save(new() { Folded = [3], AcknowledgedThrough = 13, Acknowledged = [3] });

        var manager = Manager();
        var view = await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);

        Assert.Equal(shortResult.Text, Assert.Single(view.Messages, m => m.Id == shortResult.Id).Text);
        Assert.Empty(manager.State.Folded);
    }

    [Fact]
    public async Task ScrollParityChangedToolSchemaCanPushUnchangedMessagesOverTheTrigger()
    {
        var manager = Manager();
        const string instructions = "Instructions";
        var tool = new ToolDefinition("read", "Read the requested report", "{\"type\":\"object\"}");
        int overhead = instructions.Length + 8 + tool.Name.Length + tool.Description.Length + tool.Schema.Length;
        Add(new(Role.User, "old"));
        Add(new(Role.Assistant, new string('x', 1600 - overhead - "oldnow".Length)));
        Add(new(Role.User, "now"));

        var atLimit = await manager.PrepareAsync(_provider, instructions, [tool], cancellationToken: Token);
        Assert.Equal(1600, atLimit.Tokens);
        Assert.Equal(0, atLimit.Evicted);

        var changed = tool with { Schema = tool.Schema + " " };
        var overLimit = await manager.PrepareAsync(_provider, instructions, [changed], cancellationToken: Token);
        Assert.Equal(2, overLimit.Evicted);
        Assert.Equal("now", overLimit.Messages[^1].Text);
        Assert.Equal(overhead + 1 + overLimit.Messages.Skip(1).Sum(m => m.Text.Length), overLimit.Tokens);
    }
}
