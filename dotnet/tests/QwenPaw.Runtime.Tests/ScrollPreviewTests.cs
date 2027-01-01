using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Runtime.Tests;

public sealed partial class ScrollRecoveryTests
{
    [Fact]
    public async Task APreviewCanBeDisabledAndRestoredWithoutRewritingTheOriginal()
    {
        _store.SetSetting("scroll-options:main", """{"ToolPreviewBytes":512}""");
        Add(new(Role.User, "Read notes"));
        var raw = Tool(1, string.Concat(Enumerable.Repeat("🌱汉字", 600)) + "last-code");
        var options = ScrollOptions.Load(_store, "main");
        Assert.True(options.PruneToolResults);
        foreach (bool prune in new[] { true, false, true })
        {
            (options with { PruneToolResults = prune }).Save(_store, "main");
            var manager = new ScrollContextManager(_store, _chat);
            var view = await manager.PrepareAsync(_provider with { ContextSize = 32768 }, "", [], cancellationToken: Token);
            var text = Assert.Single(view.Messages, m => m.Role == Role.Tool).Text;
            if (prune)
            {
                Assert.True(Encoding.UTF8.GetByteCount(text) <= 512);
                Assert.DoesNotContain("\ufffd", text);
                Assert.Contains("recall_history(", text);
            }
            else Assert.Equal(raw.Text, text);
            Assert.Equal(raw.Text, _store.Rows(_chat.Id, 3, 3).Single().Message.Text);
            Assert.Contains("last-code", manager.Recall.Read(new("recall_tool", ToolCallId: "call-1"), Token).Text);
        }
    }

    [Fact]
    public async Task DisablingToolPreviewsNeverSilentlyDropsOversizedUnseenEvidence()
    {
        Add(new(Role.User, "Read a large file"));
        var raw = Tool(1, new string('x', 3100) + "tail");
        var manager = new ScrollContextManager(_store, _chat, new(PruneToolResults: false), new CharacterCounter());
        await Assert.ThrowsAsync<ContextUnfitException>(() => manager.PrepareAsync(_provider, "", [], cancellationToken: Token));
        Assert.Contains(raw.Text, manager.Recall.Read(new("recall_tool", ToolCallId: "call-1"), Token).Text);
        Assert.Empty(manager.State.Folded);
        Assert.Equal(0, manager.State.Through);
    }

    [Fact]
    public async Task LongRecallPagesKeepTheirOwnCursorWhenOrdinaryToolPreviewsAreShort()
    {
        Add(new(Role.User, "Remember " + new string('d', 2600) + "final marker"));
        Add(new(Role.Assistant, "Confirmed"));
        Add(new(Role.User, "Recall the marker"));
        var settings = new ScrollOptions(ToolPreviewBytes: 512, RecallPageBytes: 1200);
        var manager = new ScrollContextManager(_store, _chat, settings);
        var arguments = """{"op":"expand","seq":1}""";
        var combined = new StringBuilder();
        for (int i = 0; i < 10; i++)
        {
            var call = new ToolCall("recall-" + i, "recall_history", arguments);
            Add(new(Role.Assistant, "", [call]));
            var answer = await manager.Recall.ExecuteAsync(call, Token);
            Assert.False(answer.IsError, answer.Text);
            Add(answer);
            var view = await manager.PrepareAsync(_provider with { ContextSize = 32768 }, "", [], cancellationToken: Token);
            var received = view.Messages[^1].Text;
            Assert.Equal(answer.Text, received);
            Assert.True(Encoding.UTF8.GetByteCount(received) <= 1200);
            var parts = received.Split("\nnext_cursor=");
            combined.Append(parts[0]);
            if (parts.Length == 1) break;
            arguments = JsonSerializer.Serialize(new { op = "expand", seq = 1, cursor = parts[1] });
        }
        Assert.Contains(new string('d', 2600) + "final marker", combined.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RevokingAStoredCrossAgentGrantAlsoStopsPendingCursors(bool remove)
    {
        _store.SaveAgent(new("sibling", "Other", "", _provider.Id));
        var sibling = ChatSpec.Create("sibling");
        _store.SaveChat(sibling);
        _store.Append(sibling.Id, new(Role.User, new string('d', 3000) + "target"));
        var settings = new ScrollOptions(RecallPageBytes: 512, AllowCrossAgentRecall: true);
        settings.Save(_store, "main");
        var manager = new ScrollContextManager(_store, _chat);
        var query = new RecallQuery("expand", 1, 1, AgentId: "sibling");
        var cursor = manager.Recall.Read(query, Token).NextCursor;
        Assert.NotNull(cursor);
        if (remove) _store.SetSetting("scroll-options:main", null);
        else (settings with { AllowCrossAgentRecall = false }).Save(_store, "main");
        Assert.Throws<UnauthorizedAccessException>(() => manager.Recall.Read(query with { Cursor = cursor }, Token));
        Assert.Throws<UnauthorizedAccessException>(() => manager.Recall.Read(new("sessions", AllAgents: true), Token));
        Assert.DoesNotContain("sibling", manager.Recall.Read(new("sessions"), Token).Text);
    }

    [Theory]
    [InlineData("recall_history", "settings")]
    [InlineData("recall_history", "tool")]
    [InlineData("recall_history_sql", "sql")]
    [InlineData("recall_history_sql", "tool")]
    public async Task ARunningTurnChecksHistoryPermissionAgainBeforeReading(string name, string revoke)
    {
        var settings = new ScrollOptions(EnableHistoryQueries: true);
        settings.Save(_store, "main");
        Add(new(Role.User, "Earlier evidence"));
        var loop = new RevokeBeforeRecall(name, () =>
        {
            if (revoke == "settings") (settings with { Enabled = false }).Save(_store, "main");
            else if (revoke == "sql") (settings with { EnableHistoryQueries = false }).Save(_store, "main");
            else _store.SaveAgent(_store.Agents().Single() with { DisabledTools = ["recall_history"] });
        });
        await using var runtime = new PawRuntime(_root.FullName, _store, loop, _ => new SummaryCapture())
        {
            CreateHistoryQuery = (_, _) => new(new("recall_history_sql", "SQL", "{}"),
                (_, _) => throw new InvalidOperationException("The revoked history tool was invoked."))
        };
        var run = await runtime.Start(_chat.Id, "Read").Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, run.State);
        Assert.True(loop.Answer!.IsError);
        Assert.Contains("History access has changed", loop.Answer.Text);
    }

    private sealed class RevokeBeforeRecall(string name, Action revoke) : IAgentLoop
    {
        public ChatMessage? Answer { get; private set; }

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Assert.Contains(request.Tools, t => t.Name == name);
            revoke();
            var call = new ToolCall("read", name, """{"op":"expand","seq":1}""");
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [call]));
            Answer = await execute(call, cancellationToken);
            yield return new(TurnEventKind.Message, Message: Answer);
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "Finished"));
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
