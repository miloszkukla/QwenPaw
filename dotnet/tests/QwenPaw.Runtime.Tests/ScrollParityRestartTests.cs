using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Runtime.Tests;

public sealed partial class ScrollRecoveryTests
{
    // At 90 evictions tiers 0 and 1 are both one block short of a carry.
    // Reopen the real store on both sides of the nested carry. The other
    // chat breaks the assumption that this session owns consecutive seqs.
    [Fact]
    public async Task ScrollParityNestedCarrySurvivesReopeningOnBothSidesOfTheBoundary()
    {
        var other = ChatSpec.Create("main");
        _store.SaveChat(other);
        Add(new(Role.User, "Request 1"));
        var model = _provider with { ContextSize = 64_000 };
        async Task Evict(PawStore store, ScrollContextManager manager, int turn)
        {
            store.Append(other.Id, new(Role.User, "Unrelated note"));
            store.Append(_chat.Id, new(Role.Assistant, $"Answer {turn}\n⟦ Milestone {turn} ⟧"));
            store.Append(_chat.Id, new(Role.User, $"Request {turn + 1}"));
            var view = await manager.PrepareAsync(model, "", [], force: true, cancellationToken: Token);
            Assert.Equal(2, view.Evicted);
        }

        var first = Manager();
        for (int turn = 1; turn <= 90; turn++) await Evict(_store, first, turn);
        Assert.Equal([9, 9], first.State.Index.Tiers.Select(t => t.Count));
        _store.Dispose();

        string directory;
        using (var store = new PawStore(_root.FullName))
        {
            var next = new ScrollContextManager(store, _chat, counter: new CharacterCounter());
            await Evict(store, next, 91);
            directory = next.State.Index.Describe();
        }

        using var restored = new PawStore(_root.FullName);
        var manager = new ScrollContextManager(restored, _chat, counter: new CharacterCounter());
        var index = manager.State.Index;
        Assert.Equal(182, manager.State.EvictedRows);
        Assert.Equal(273, manager.State.Through);
        Assert.True(index.Covers(273));
        Assert.Equal(directory, index.Describe());
        var blocks = index.Tiers.AsEnumerable().Reverse().Select(t => Assert.Single(t)).ToArray();
        Assert.Equal([(1L, 243L), (244L, 270L), (271L, 273L)], blocks.Select(b => (b.Lo, b.Hi)));
        Assert.Equal(new IndexLine(1, 27, "Milestone 1", "Milestone 9"), blocks[0].Lines[0]);
        Assert.Equal(new IndexLine(217, 243, "Milestone 73", "Milestone 81"), blocks[0].Lines[^1]);
        var view = await manager.PrepareAsync(model, "", [], cancellationToken: Token);
        Assert.Equal(0, view.Evicted);
        Assert.Single(view.Messages, m => m.ContextTag == "scroll_memory");
        Assert.Equal("Request 92", view.Messages[^1].Text);

        var page = manager.Recall.Read(new("expand", 1, 27), Token);
        Assert.Contains("Answer 1", page.Text);
        Assert.Contains("Answer 9", page.Text);
        Assert.DoesNotContain("Unrelated note", page.Text);
    }

    [Fact]
    public async Task ScrollParityForeignEndpointForcesANewSourceBackedSummaryAfterReopen()
    {
        var other = ChatSpec.Create("main");
        _store.SaveChat(other);
        Add(new(Role.User, "Prepare a build"));
        _store.Append(other.Id, new(Role.User, "Unrelated report"));
        Add(new(Role.Assistant, "Ready\n⟦ Build ready ⟧"));
        Add(new(Role.User, "Validate the build"));
        Add(new(Role.Assistant, "Checks passed"));
        Add(new(Role.User, "Next item"));

        // The range is syntactically valid and the lower endpoint exists,
        // but only in a different session.
        var state = new ScrollState
        {
            Through = 3,
            EvictedRows = 2,
            Summary = new(2, 3, ScrollParitySummary("- Unrelated report"))
        };
        state.Index.Add(_store.Rows(_chat.Id, 1, 3));
        Save(state);
        _store.Dispose();

        using var store = new PawStore(_root.FullName);
        var manager = new ScrollContextManager(store, _chat, counter: new CharacterCounter());
        var valid = ScrollParitySummary("- Checks passed");
        string? submitted = null;
        var view = await manager.PrepareAsync(_provider with { ContextSize = 8000 }, "", [], (prompt, _) =>
        {
            submitted = prompt;
            return Task.FromResult(valid);
        }, force: true, cancellationToken: Token);

        Assert.NotNull(submitted);
        Assert.DoesNotContain("Unrelated report", submitted);
        Assert.Contains("Checks passed", submitted);
        Assert.Equal(new ContinuationSummary(4, 5, valid), manager.State.Summary);
        Assert.Contains("Build ready", view.Messages[1].Text);
        Assert.DoesNotContain("Unrelated report", view.Messages[1].Text);
    }

    [Fact]
    public async Task ScrollParityRepeatedFailedUpdatesKeepLastGoodCoverageAfterReopen()
    {
        const string valid = """
            ## Active Task
            Prepare the report
            Status: in_progress
            ## Current State
            - The draft is ready
            ## Constraints
            (none)
            ## Decisions
            (none)
            ## Open Work
            - Check the totals
            """;
        var model = _provider with { ContextSize = 8000 };
        Add(new(Role.User, "Prepare the report"));
        Add(new(Role.Assistant, "The draft is ready. Check the totals."));
        Add(new(Role.User, "Check the totals"));
        await Manager().PrepareAsync(model, "", [], (_, _) => Task.FromResult(valid),
            force: true, cancellationToken: Token);
        _store.Dispose();

        foreach (bool malformed in new[] { true, false })
        {
            using var store = new PawStore(_root.FullName);
            var manager = new ScrollContextManager(store, _chat, counter: new CharacterCounter());
            store.Append(_chat.Id, new(Role.Assistant, malformed ? "Totals checked" : "Sources checked"));
            store.Append(_chat.Id, new(Role.User, malformed ? "Check sources" : "Review everything"));
            var prompts = new List<string>();
            var view = await manager.PrepareAsync(model, "", [], (prompt, _) =>
            {
                prompts.Add(prompt);
                if (!malformed) throw new IOException("Synthetic unavailable provider");
                return Task.FromResult("Missing the mandatory sections");
            }, force: true, cancellationToken: Token);

            Assert.Equal(malformed ? 2 : 1, prompts.Count);
            Assert.All(prompts, prompt => Assert.Contains(valid, prompt));
            Assert.Equal(2, view.Evicted);
            Assert.Equal(new ContinuationSummary(1, 2, valid, Stale: true), manager.State.Summary);
        }

        using var restored = new PawStore(_root.FullName);
        var current = new ScrollContextManager(restored, _chat, counter: new CharacterCounter());
        var after = await current.PrepareAsync(model, "", [], cancellationToken: Token);
        var banner = Assert.Single(after.Messages, m => m.ContextTag == "scroll_memory");
        Assert.Contains("stale", banner.Text);
        Assert.Contains("Covered seq 1-2", banner.Text);
        Assert.Contains(valid, banner.Text);
        Assert.Equal("Review everything", after.Messages[^1].Text);
        Assert.Equal(6, current.State.Through);
        Assert.True(current.State.Index.Covers(6));
        var page = current.Recall.Read(new("expand", 3, 6), Token);
        Assert.Contains("Totals checked", page.Text);
        Assert.Contains("Sources checked", page.Text);
    }
}
