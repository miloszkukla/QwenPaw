using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Decisions;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Runtime.Tests;

public sealed class ScrollTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-scroll-");
    private readonly PawStore _store;
    private readonly ChatSpec _chat = ChatSpec.Create("main");
    private readonly ProviderProfile _provider = new("test", "Test", ProviderKind.OpenAI, "http://localhost", "model",
        ContextSize: 2000);

    private sealed class CharacterCounter : ITokenCounter
    {
        public int Count(string text) => text.Length;
        public int Count(ChatMessage message) => message.Text.Length + (message.Reasoning?.Length ?? 0);
    }

    public ScrollTests()
    {
        _store = new PawStore(_root.FullName);
        _store.SaveProvider(_provider);
        _store.SaveAgent(new("main", "Main", "", _provider.Id));
        _store.SaveChat(_chat);
    }

    private ScrollContextManager Manager(ScrollOptions? options = null) =>
        new(_store, _chat, options, new CharacterCounter());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DecisionPreviewsRespectThePressureBoundaryAndPreserveDurableRecovery(bool available)
    {
        int calls = 0;
        using var decision = new DecisionClient(new("fixture", CompactionEnabled: true, PreviewChars: 50), (data, stop) =>
        {
            calls++;
            stop.ThrowIfCancellationRequested();
            if (!available) throw new HttpRequestException("offline");
            var request = JsonElement.Parse(data.Span);
            var questions = request.GetProperty("questions").EnumerateObject().ToDictionary(p => p.Name,
                p => new { type = "noul", noul = .001 });
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(
                new { model = "fixture", answers = questions, usage = new { input_tokens = 20, output_tokens = 0 } }));
        });
        DecisionSelection? receipt = null;
        var manager = new ScrollContextManager(_store, _chat, counter: new CharacterCounter())
        {
            DecisionModel = decision, SelectionCompleted = selection => receipt = selection
        };
        Add(Role.User, "Read my notes");
        var text = string.Concat(Enumerable.Repeat("Here is a note. ", 135)) + "end marker";
        Tool(0, text);
        for (int i = 1; i <= 5; i++) Tool(i, "Preserved " + i);
        Add(Role.Assistant, "Reviewed");
        Add(Role.User, "What should I remember?");
        await manager.PrepareAsync(_provider with { ContextSize = 8000 }, "", [], cancellationToken: Token);
        Assert.Equal(0, calls);
        var window = await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);
        Assert.Equal(1, calls);
        Assert.Equal(available ? DecisionStatus.Completed : DecisionStatus.Unavailable, receipt!.Status);
        Assert.Equal(0, window.Evicted);
        var excerpt = Assert.Single(window.Messages, m => m.ToolCallId == "call-0");
        Assert.Contains("recall_history(", excerpt.Text);
        Assert.Contains("seq=3", excerpt.Text);
        if (available)
        {
            Assert.Equal("decision_compacted", excerpt.ContextTag);
            Assert.Contains("end marker", excerpt.Text);
            Assert.Equal(20, receipt.Usage!.InputTokens);
        }
        else Assert.StartsWith("[scroll folded]", excerpt.Text);
        Assert.Equal(5, window.Messages.Count(m => m.Text.StartsWith("Preserved ", StringComparison.Ordinal)));
        Assert.Equal(text, _store.Rows(_chat.Id, 3, 3).Single().Message.Text);
        var restored = Manager();
        var replay = await restored.PrepareAsync(_provider, "", [], cancellationToken: Token);
        Assert.Equal(excerpt.Text, Assert.Single(replay.Messages, m => m.ToolCallId == "call-0").Text);
        Assert.Contains(text, restored.Recall.Read(new("recall_tool", ToolCallId: "call-0", Seq: 3), Token).Text);
        await restored.PrepareAsync(_provider, "", [], force: true, cancellationToken: Token);
        Assert.Empty(restored.State.DecisionLimits);
    }

    [Fact]
    public async Task ForcedArchivalNeverInvokesTheOptionalDecisionEndpoint()
    {
        int calls = 0;
        using var decision = new DecisionClient(new("fixture", CompactionEnabled: true), (_, _) =>
        {
            calls++;
            throw new InvalidOperationException("Unexpected decision request");
        });
        var manager = new ScrollContextManager(_store, _chat, counter: new CharacterCounter()) { DecisionModel = decision };
        Add(Role.User, "Read");
        for (int i = 0; i < 6; i++) Tool(i, string.Concat(Enumerable.Repeat("Brief note. ", 30)));
        Add(Role.Assistant, "Done");
        Add(Role.User, "New question");
        var window = await manager.PrepareAsync(_provider, "", [], force: true, cancellationToken: Token);
        Assert.True(window.Evicted > 0);
        Assert.Equal(0, calls);
    }

    private ChatMessage Add(Role role, string text, string? tool = null)
    {
        var msg = new ChatMessage(role, text, ToolCallId: tool, ToolName: tool == null ? null : "read_file");
        _store.Append(_chat.Id, msg);
        return msg;
    }

    private void Tool(int id, string content)
    {
        _store.Append(_chat.Id, new(Role.Assistant, "", [new($"call-{id}", "read_file", "{}")]));
        Add(Role.Tool, content, $"call-{id}");
    }

    // Expected values from encoding these fixtures with src/qwenpaw/tokenizer/tokenizer.json.
    [Theory]
    [InlineData("", 0)]
    [InlineData("Hello, world!", 4)]
    [InlineData("Hello, QwenPaw!", 7)]
    [InlineData("你好，世界！", 4)]
    [InlineData("Scroll ⟦ launch | ✅ 17 ⟧", 12)]
    [InlineData("🌦️ 2026-12-31", 13)]
    [InlineData("camelCase += 1;\r\n  foo", 8)]
    [InlineData("e\u0301", 1)]
    public void UpstreamTokenCounts(string text, int expected) =>
        Assert.Equal(expected, QwenTokenCounter.Instance.Count(text));

    [Fact]
    public void HeadlineExtractionKeepsCodeMathematicsAndQuotedExamples()
    {
        const string example = "Compare ⟦left⟧ and ⟦right⟧\n⟦x⟧ = ⟦y⟧\n⟦a⟧ = 1\n~~~~\n~~~\n〚 example 〛\n~~~~";
        const string label = "signed ⟦term⟧ | 结果";
        var text = example + "\n⟦ " + label + " ⟧";
        var split = ScrollHeadlines.Split(text);
        Assert.Equal(example, split.Text);
        Assert.Equal(label, split.Headline);
        Assert.Equal(text, EvictionIndex.VisibleText(new(Role.User, text)));
        Assert.Equal(text, EvictionIndex.VisibleText(new(Role.Tool, text)));
    }

    [Theory]
    [InlineData("⟦ step ⟧\nDone.", "Done.", "step")]
    [InlineData("Done.\n<!-- ⟦ step ⟧ -->", "Done.", "step")]
    [InlineData("Done.\r\n〚 step 〛\r\n", "Done.", "step")]
    [InlineData("Done.<!-- ⟦ trailing markup", "Done.", null)]
    [InlineData("Done.\n⟦ unfinished\nNext", "Done.\nNext", null)]
    [InlineData("Done.\n⟦ step 〛", "Done.", "step")]
    [InlineData("Done.\n\x60\x60\x60md\n⟦ literal ⟧\n\x60\x60\x60", "Done.\n\x60\x60\x60md\n⟦ literal ⟧\n\x60\x60\x60", null)]
    public void LegacyHeadlinesAndMalformedOutput(string raw, string visible, string? label)
    {
        Assert.Equal((visible, label), ScrollHeadlines.Split(raw));
        Assert.Equal(visible, EvictionIndex.VisibleText(new(Role.Assistant, raw)));
        Assert.Equal(label, EvictionIndex.Headline(raw));
    }

    [Fact]
    public void StreamingBlocksEverySplitOfLegacyCommentAndCapsUnicodeByScalar()
    {
        const string marker = "<!-- ⟦ legacy headline ⟧ -->";
        for (int i = 0; i <= marker.Length; i++)
            Assert.Equal("answer", EvictionIndex.VisibleText(new(Role.Assistant, "answer" + marker[..i], IsPartial: true)));
        string longLabel = string.Concat(Enumerable.Repeat("🌿", 2200));
        Assert.Equal(longLabel[..4000], EvictionIndex.Headline($"⟦{longLabel}⟧"));
    }

    [Fact]
    public void LongSingleWordsUseTheSameByteMerges()
    {
        Assert.Equal(150, QwenTokenCounter.Instance.Count(string.Concat(Enumerable.Repeat("长文本测试", 50))));
        Assert.Equal(35, QwenTokenCounter.Instance.Count(new string('a', 270)));
        Assert.Equal(96, QwenTokenCounter.Instance.Count(string.Concat(Enumerable.Repeat("这是一个长句子。", 24))));
    }

    [Theory]
    [InlineData("auto_continue")]
    [InlineData("loop_continuation")]
    [InlineData("rubric_evaluation")]
    [InlineData("task_notification")]
    public async Task ContinuationsStayInsideTheActiveRequest(string tag)
    {
        Add(Role.User, "prior");
        Add(Role.Assistant, "done");
        Add(Role.User, "unique-active-request");
        Add(Role.Assistant, new string('x', 350));
        _store.Append(_chat.Id, new(Role.User, "continue") { ContextTag = tag });
        var manager = Manager();
        var window = await manager.PrepareAsync(_provider, "", [], force: true, cancellationToken: Token);
        Assert.Equal(2, window.Evicted);
        Assert.Equal("unique-active-request", Assert.Single(window.Messages, m => m.IsRequest).Text);
        Assert.Equal(tag, window.Messages[^1].ContextTag);
        var search = new RecallQuery("search", Query: "unique-active-request");
        Assert.DoesNotContain("unique-active-request", manager.Recall.Read(search, Token).Text);
        var plain = ConversationContext.Build(_store.History(_chat.Id), "", "", characterBudget: 10);
        Assert.Equal("unique-active-request", plain[0].Text);
        Add(Role.User, "next");
        var evidence = Manager().Recall.Read(search, Token).Text;
        Assert.Contains("unique-active-request", evidence);
        Assert.Contains("continue", evidence);
    }

    [Fact]
    public void PlainChatSelectsOnlyTheRecentCompleteTurnsFromTheReverseStream()
    {
        IEnumerable<HistoryRow> NewestFirst()
        {
            yield return new(5, new(Role.User, "continue") { ContextTag = "auto_continue" });
            yield return new(4, new(Role.Assistant, "working"));
            yield return new(3, new(Role.User, "request"));
            yield return new(2, new(Role.Assistant, new string('x', 500)));
            throw new InvalidOperationException("The read should have stopped at the previous turn.");
        }
        var context = ConversationContext.Recent(NewestFirst(), "system", "", 200, Token);
        Assert.Equal(["system", "request", "working", "continue"], context.Select(m => m.Text));
    }

    [Fact]
    public async Task ExactlyAtTriggerKeepsEverything()
    {
        Add(Role.User, new string('a', 1500));
        Add(Role.Assistant, new string('b', 60));
        Add(Role.User, new string('c', 40));
        var window = await Manager().PrepareAsync(_provider, "", [], cancellationToken: Token);
        Assert.Equal(1600, window.Tokens);
        Assert.Equal(0, window.Evicted + window.Folded);
        Assert.Equal(4, window.Messages.Count);
    }

    [Fact]
    public async Task PretrimProtectsFiveNewestAndLeavesDurableEvidence()
    {
        Add(Role.User, "Read notes");
        Tool(0, new string('A', 1000));
        Tool(1, new string('B', 1000));
        for (int i = 2; i < 7; i++) Tool(i, new string('C', 230));
        Add(Role.User, "What's next?");
        var manager = Manager();
        var window = await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);
        Assert.Equal(2, window.PreFolded);
        Assert.Equal(0, window.Evicted);
        Assert.Equal(5, window.Messages.Count(m => m.Text.StartsWith("CCC", StringComparison.Ordinal)));
        Assert.Contains("call-0", window.Messages[3].Text);
        var reloaded = Manager();
        Assert.Equal(2, reloaded.State.Folded.Count);
        Assert.Contains(new string('A', 1000), reloaded.Recall.Read(new("recall_tool", ToolCallId: "call-0"), Token).Text);
        Assert.Equal(new string('B', 1000), _store.History(_chat.Id)[4].Text);
    }

    [Fact]
    public async Task ActiveTurnCanOnlyFoldAcknowledgedOldResults()
    {
        Add(Role.User, "Investigate");
        for (int i = 0; i < 7; i++) Tool(i, new string('X', 300));
        var manager = Manager();
        await Assert.ThrowsAsync<ContextUnfitException>(() => manager.PrepareAsync(_provider, "", [], cancellationToken: Token));
        Assert.Empty(manager.State.Folded);
        Assert.Empty(manager.State.Index.Tiers);
        await manager.PrepareAsync(_provider with { ContextSize = 4000 }, "", [], cancellationToken: Token);
        manager.Acknowledge("answer", "answer");
        Tool(7, "unread");
        var restored = Manager();
        var window = await restored.PrepareAsync(_provider, "", [], cancellationToken: Token);
        Assert.Equal(3, window.ActiveFolded);
        Assert.Equal("unread", window.Messages.Last().Text);
        Assert.Equal("Investigate", window.Messages[1].Text);
        Assert.Equal(0, window.Evicted);
        Assert.Equal(8, window.Messages.Count(m => m.Role == Role.Tool));
    }

    [Fact]
    public async Task EvictionRoundTripUsesOneBannerAndKeepsRawHeadline()
    {
        Add(Role.User, new string('A', 1680));
        var assistant = Add(Role.Assistant, "Done\n⟦ Plan | selected blue ⟧");
        Add(Role.User, "What color?");
        var window = await Manager().PrepareAsync(_provider, "", [], cancellationToken: Token);
        Assert.Equal(2, window.Evicted);
        Assert.Equal("What color?", window.Messages.Last().Text);
        Assert.Contains("selected blue", window.Messages[1].Text);
        Assert.Equal("Done", EvictionIndex.VisibleText(assistant));
        var manager = Manager();
        var restored = await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);
        Assert.Equal(0, restored.Evicted);
        Assert.Single(restored.Messages, m => m.Text.Contains("<system-info>", StringComparison.Ordinal));
        var page = manager.Recall.Read(new("expand", 1, 2), Token);
        Assert.Contains("⟦ Plan | selected blue ⟧", page.Text);
        Assert.Contains(new string('A', 1680), page.Text);
        Assert.Equal(3, _store.History(_chat.Id).Count);
    }

    private const string Valid = """
        ## Active Task
        Design a notebook
        Status: in_progress
        ## Current State
        - A cover was chosen
        ## Constraints
        - Blue
        ## Decisions
        (none)
        ## Open Work
        - Choose the paper
        """;

    [Fact]
    public async Task ManualCompactionRetriesInvalidSummaryAndRedactsCredentials()
    {
        Add(Role.User, "Choose blue. password=example-fake-secret");
        Add(Role.Assistant, "Blue cover selected.");
        Add(Role.User, "What is next?");
        int calls = 0;
        var manager = Manager();
        var window = await manager.PrepareAsync(_provider, "", [], (prompt, _) =>
        {
            Assert.DoesNotContain("example-fake-secret", prompt);
            return Task.FromResult(++calls == 1 ? "invalid" : Valid);
        }, force: true, cancellationToken: Token);
        Assert.Equal(2, calls);
        Assert.Equal(0, window.PreFolded);
        Assert.Equal(2, window.Evicted);
        Assert.Equal(Valid, manager.State.Summary?.Markdown);
        Assert.Contains("Covered seq 1-2", window.Messages[1].Text);
        Add(Role.Assistant, "Okay");
        Add(Role.User, "Next item");
        var next = Manager();
        await next.PrepareAsync(_provider, "", [], (_, _) => throw new IOException("Provider unavailable"), force: true, cancellationToken: Token);
        Assert.True(next.State.Summary?.Stale);
        Assert.Equal(2, next.State.Summary?.Hi);
        Assert.Equal(Valid, next.State.Summary?.Markdown);
    }

    [Fact]
    public async Task TimeoutDoesNotBlockEvictionOrStartASecondSummary()
    {
        Add(Role.User, "old");
        Add(Role.Assistant, "Done");
        Add(Role.User, "new");
        int calls = 0;
        var manager = Manager(new(SummaryTimeoutSeconds: .1));
        var result = await manager.PrepareAsync(_provider, "", [], async (_, ct) =>
        {
            calls++;
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return Valid;
        }, force: true, cancellationToken: Token);
        Assert.Equal(1, calls);
        Assert.Null(manager.State.Summary);
        Assert.Equal(2, result.Evicted);
    }

    [Fact]
    public void RejectsUnsupportedIdentifiersSecretsAndDuplicates()
    {
        var counter = new CharacterCounter();
        Assert.Null(ContinuationSummary.Validate(Valid, "", counter));
        foreach (var addition in new[] { "Ticket TASK-1234", "password=not-a-real-password", "Blue", "[seq:72]", "## New heading" })
            Assert.NotNull(ContinuationSummary.Validate(Valid + "\n- " + addition, "", counter));
    }

    [Fact]
    public void IndexOnlyRollsUpAtCapacityAndRetainsRanges()
    {
        var index = new EvictionIndex();
        for (int i = 1; i < 10; i++) index.Add([new(i, new(Role.User, "unlabelled"))]);
        Assert.Single(index.Tiers);
        Assert.Equal(9, index.Tiers[0].Count);
        index.Add([new(10, new(Role.Assistant, "text\n⟦ milestone ⟧"))]);
        Assert.Single(index.Tiers[0]);
        Assert.Equal(9, index.Tiers[1][0].Lines.Count);
        Assert.Equal(9, index.Tiers[1][0].Hi);
        Assert.Contains("no milestone", index.Describe());
        for (int i = 11; i <= 91; i++) index.Add([new(i, new(Role.User, "task"))]);
        Assert.Equal(3, index.Tiers.Count);
        Assert.Equal(81, index.Tiers[2][0].Hi);
        Assert.Equal(91, index.Tiers[0][0].Lo);
    }

    [Fact]
    public async Task AnInterruptedMultiCallIsRecallableButNeverReplayedAsAnInvalidToolGroup()
    {
        Add(Role.User, "prior");
        _store.Append(_chat.Id, new(Role.Assistant, "", [new("a", "read_file", "{}"), new("b", "read_file", "{}")]));
        Add(Role.Tool, "first partial group result", "a");
        Add(Role.Tool, "orphan result", "orphan");
        Add(Role.User, "new request");
        var manager = Manager();
        var window = await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);
        Assert.DoesNotContain(window.Messages, m => m.ToolCalls != null || m.Role == Role.Tool);
        Assert.Equal("new request", window.Messages[^1].Text);
        Assert.Contains("first partial group result", manager.Recall.Read(new("recall_tool", ToolCallId: "a"), Token).Text);
        Assert.Equal(5, _store.History(_chat.Id).Count);
    }

    [Fact]
    public async Task ExactPointersSurviveRepeatedProviderCallIds()
    {
        Add(Role.User, "first");
        Tool(7, "first evidence " + new string('A', 600));
        Add(Role.User, "second");
        Tool(7, "second evidence");
        var manager = Manager(new(ToolPreviewBytes: 512));
        var window = await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);
        var preview = window.Messages[3].Text;
        Assert.Contains("seq=3", preview);
        Assert.True(Encoding.UTF8.GetByteCount(preview) <= 512);
        var result = manager.Recall.Read(new("recall_tool", ToolCallId: "call-7", Seq: 3), Token);
        Assert.Contains("first evidence", result.Text);
        Assert.DoesNotContain("second evidence", result.Text);
        Assert.Contains("second evidence", manager.Recall.Read(new("recall_tool", ToolCallId: "call-7"), Token).Text);
    }

    [Fact]
    public void ReadSnapshotDoesNotBlockAWritingSessionOrSeeLaterRows()
    {
        Add(Role.User, "oldest");
        Add(Role.Assistant, "newest");
        using var rows = _store.Scan(_chat.Id, newestFirst: true).GetEnumerator();
        Assert.True(rows.MoveNext());
        Assert.Equal("newest", rows.Current.Message.Text);
        Add(Role.User, "after start");
        Assert.True(rows.MoveNext());
        Assert.Equal("oldest", rows.Current.Message.Text);
        Assert.False(rows.MoveNext());
        Assert.Equal(3, _store.Scan(_chat.Id).Count());
    }

    [Fact]
    public void DisplaySearchIncludesFinishedTurnsAndSeparatesCursorScopeFromModelCalls()
    {
        Add(Role.User, "project marker");
        Add(Role.Assistant, new string('z', 900) + "\n⟦ hidden code ⟧");
        var recall = Manager(new(RecallPageBytes: 512)).Recall;
        var query = new RecallQuery("search", Query: "project");
        Assert.DoesNotContain("project marker", recall.Read(query, Token).Text);
        var display = recall.ReadForDisplay(query, true, Token);
        Assert.Contains("project marker", display.Text);
        Assert.NotNull(display.NextCursor);
        Assert.Throws<ArgumentException>(() => recall.Read(query with { Cursor = display.NextCursor }, Token));
        Assert.DoesNotContain("project marker", recall.ReadForDisplay(query, false, Token).Text);
    }

    [Fact]
    public async Task ChangedCursorSnapshotLetsTheModelRestartWithoutARepeatedPageError()
    {
        Add(Role.User, new string('x', 1024));
        var recall = Manager(new(RecallPageBytes: 512)).Recall;
        var query = new RecallQuery("expand", 1, 200);
        var first = new ToolCall("one", "recall_history", """{"op":"expand","lo":1,"hi":200}""");
        Assert.False((await recall.ExecuteAsync(first, Token)).IsError);
        var cursor = recall.Read(query, Token).NextCursor;
        Assert.NotNull(cursor);
        Add(Role.Assistant, "additional evidence");
        var next = first with { Arguments = $$"""{"op":"expand","lo":1,"hi":200,"cursor":"{{cursor}}"}""" };
        var stale = await recall.ExecuteAsync(next, Token);
        Assert.True(stale.IsError);
        Assert.Contains("History changed", stale.Text);
        Assert.False((await recall.ExecuteAsync(first, Token)).IsError);
    }

    [Fact]
    public void PagedRecallPreservesUnicodeAndRejectsChangedParameters()
    {
        var original = string.Concat(Enumerable.Repeat("test🙂汉字", 500));
        Add(Role.User, original);
        Add(Role.Assistant, "done");
        Add(Role.User, "search");
        var recall = Manager(new(RecallPageBytes: 512)).Recall;
        var query = new RecallQuery("expand", 1, 2);
        var page = recall.Read(query, Token);
        var text = new StringBuilder(page.Text);
        Assert.NotNull(page.NextCursor);
        Assert.Throws<ArgumentException>(() => recall.Read(query with { Hi = 3, Cursor = page.NextCursor }, Token));
        while (page.NextCursor != null)
        {
            page = recall.Read(query with { Cursor = page.NextCursor }, Token);
            Assert.True(Encoding.UTF8.GetByteCount(page.ToString()) <= 512);
            text.Append(page.Text);
        }
        Assert.Contains(original, text.ToString());
    }

    [Fact]
    public async Task SearchReturnsWholePastTurnsExcludesSelfAndRejectsDuplicatePages()
    {
        Add(Role.User, "Need a blue hat.");
        Add(Role.Assistant, "Here is the size");
        _store.Append(_chat.Id, new(Role.Tool, "blue self echo", ToolCallId: "r", ToolName: "recall_history"));
        Add(Role.User, "blue question now");
        var manager = Manager();
        var call = new ToolCall("r1", "recall_history", """{"op":"search","query":"blue hat OR yellow"}""");
        var response = await manager.Recall.ExecuteAsync(call, Token);
        Assert.Contains("Here is the size", response.Text);
        Assert.DoesNotContain("self echo", response.Text);
        Assert.DoesNotContain("question now", response.Text);
        Assert.True((await manager.Recall.ExecuteAsync(call, Token)).IsError);
        Assert.False((await Manager().Recall.ExecuteAsync(call, Token)).IsError);
    }

    [Fact]
    public void RecallCannotCrossRemoteOrAgentBoundariesByGuessingSeq()
    {
        var remote = ChatSpec.Create("main", userId: "remote", channel: "telegram");
        _store.SaveChat(remote);
        _store.Append(remote.Id, new(Role.User, "remote needle"));
        Add(Role.User, "private needle");
        Add(Role.Assistant, "remember");
        Add(Role.User, "current");
        var other = new RecallHistory(_store, remote, new(AllowCrossAgentRecall: true));
        Assert.DoesNotContain("remote needle", Manager().Recall.Read(new("search", Query: "needle"), Token).Text);
        Assert.DoesNotContain("private needle", other.Read(new("expand", 1, 1000), Token).Text);
        Assert.Throws<UnauthorizedAccessException>(() => other.Read(new("search", Query: "needle", AllAgents: true), Token));
    }

    [Theory]
    [InlineData("2024-02-28", "2024-03-01", false, 2)]
    [InlineData("2024-03-01", "2024-02-28", true, -3)]
    [InlineData("2024-03-01T23:59:00-03:00", "2024-03-01T01:00Z", true, 1)]
    public void CalendarDaysPreserveWrittenTimezone(string start, string end, bool inclusive, int expected)
    {
        var result = Manager().Recall.Read(new("days_between", Start: start, End: end, Inclusive: inclusive), Token);
        Assert.EndsWith("= " + expected, result.Text);
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }
}
