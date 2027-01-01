using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Runtime.Tests;

public sealed partial class ScrollRecoveryTests
{
    [Fact]
    public void RecallPageBoundariesAndSeparatorsArePortableAndPayloadLineEndingsAreVerbatim()
    {
        var text = "first\r\nsecond\n" + string.Concat(Enumerable.Repeat("🟢 ", 80));
        Add(new(Role.User, text));
        Add(new(Role.Assistant, "done\r\n⟦ totals saved ⟧"));
        Add(new(Role.User, "current"));
        var rows = _store.Rows(_chat.Id, 1, 2);
        var expected = string.Concat(rows.Select(row =>
            $"[seq {row.Seq} · {row.Message.CreatedAt:O} · agent_id=main session_id={_chat.SessionId} · {row.Message.Role}]\n{row.Message.Text}\n"));
        var query = new RecallQuery("expand", 1, 2);
        var options = new ScrollOptions(RecallPageBytes: 512);
        var first = new RecallHistory(_store, _chat, options).Read(query, Token);
        Assert.NotNull(first.NextCursor);
        Assert.Equal(expected[..TextBounds.Utf8Prefix(expected, 512 - 120)], first.Text);
        var next = new RecallHistory(_store, _chat, options).Read(query with { Cursor = first.NextCursor }, Token);
        Assert.Null(next.NextCursor);
        Assert.Equal(expected, first.Text + next.Text);
        Assert.Contains("first\r\nsecond\n", first.Text);
    }

    [Fact]
    public void ArchiveIndexUsesTheSameExactDirectoryBudgetOnEveryPlatform()
    {
        var index = new EvictionIndex();
        index.Add([new(1, new(Role.User, "ask")), new(2, new(Role.Assistant, "done\r\n⟦ totals saved ⟧"))]);
        const string directory = "===== Tier 0 =====\n  [seq 1-2]\n    · seq 2  ⟦ totals saved ⟧";
        Assert.EndsWith("\n" + directory, index.Describe(directory.Length));
        Assert.Contains("Details folded", index.Describe(directory.Length - 1));
    }

    [Theory]
    [InlineData(399)]
    [InlineData(400)]
    [InlineData(401)]
    public void DirectoryCountsSupplementaryCharactersOnceAndShowsWhenAHeadlineWasCut(int length)
    {
        var index = new EvictionIndex();
        string title = string.Concat(Enumerable.Repeat("📙", length));
        index.Add([new(1, new(Role.User, "ask")), new(2, new(Role.Assistant, $"done\n⟦ {title} ⟧"))]);
        string view = length <= 400 ? title : title[..(397 * 2)] + "...";
        string directory = $"===== Tier 0 =====\n  [seq 1-2]\n    · seq 2  ⟦ {view} ⟧";
        int budget = directory.EnumerateRunes().Count();
        Assert.EndsWith("\n" + directory, index.Describe(budget));
        Assert.DoesNotContain("  [seq 1-2]", index.Describe(budget - 1));
        Assert.Equal(title, index.Tiers[0][0].Lines[0].First);
    }

    [Fact]
    public void FoldedDirectoryUsesATwoHundredCharacterEndpointEvenForASingleHeadline()
    {
        string prefix = new string('界', 195);
        var index = new EvictionIndex();
        string title = prefix + " \u2003" + new string('x', 210);
        index.Add([new(1, new(Role.Assistant, $"done\n⟦ {title} ⟧"))]);
        var compact = index.Describe(275);
        Assert.Contains("Tier 0 (details folded)", compact);
        Assert.EndsWith($"· seq 1  ⟦ {prefix}... ⟧", compact);
        Assert.Equal(title, index.Tiers[0][0].Lines[0].First);
    }

    [Theory]
    [InlineData(199)]
    [InlineData(200)]
    [InlineData(201)]
    public void FoldedEndpointLimitsPreserveTheFullDirectoryAndSavedTiers(int length)
    {
        var manager = Manager();
        var index = manager.State.Index;
        string title = string.Concat(Enumerable.Repeat("🟢", length));
        index.Add([new(1, new(Role.Assistant, $"done\n⟦ {title} ⟧")),
            new(2, new(Role.Assistant, $"done\n⟦ {new string('本', 500)} ⟧")),
            new(3, new(Role.Assistant, "done\n⟦ end ⟧"))]);
        var original = manager.Describe();
        var stored = JsonSerializer.Serialize(index);
        Assert.Contains(title, original);
        Assert.Contains(new string('本', 500), original);
        string view = length <= 200 ? title : title[..(197 * 2)] + "...";
        Assert.EndsWith($"· seq 1-3  ⟦ {view} – end ⟧", index.Describe(315));
        Assert.Contains("lo=1, hi=3", index.Describe(1));
        Assert.Contains(title, index.Describe());
        Assert.Equal(original, manager.Describe());
        Assert.Equal(stored, JsonSerializer.Serialize(index));
    }

    [Fact]
    public void OnlyTheFoldedBlockCoalescesEndpointsWithEqualShortenedText()
    {
        string prefix = new string('國', 197);
        var index = new EvictionIndex();
        for (int i = 1; i <= 10; i++)
            index.Add([new(i * 2 - 1, new(Role.Assistant, $"done\n⟦ {prefix} first ⟧")),
                new(i * 2, new(Role.Assistant, $"done\n⟦ {prefix} final ⟧"))]);
        string full = index.Describe();
        Assert.Contains($"· seq 1-2  ⟦ {prefix}... – {prefix}... ⟧", full);
        string folded = index.Describe(560);
        Assert.Contains($"· seq 1-18  ⟦ {prefix}... ⟧", folded);
        Assert.Contains($"· seq 19-20  ⟦ {prefix}... ⟧", folded);
        Assert.Equal(full, index.Describe());
    }

    [Theory]
    [InlineData("scheduled")]
    [InlineData("mission-import")]
    [InlineData("background")]
    [InlineData("kanban")]
    public void SyntheticChatsAreIsolatedInBothDirectionsEvenWithCrossAgentOptIn(string source)
    {
        Add(new(Role.User, "private marker"));
        Add(new(Role.User, "current"));
        var job = ChatSpec.Create(_chat.AgentId, "automated", source: source);
        _store.SaveChat(job);
        _store.Append(job.Id, new(Role.User, "automated marker"));
        _store.Append(job.Id, new(Role.User, "job current"));
        var options = new ScrollOptions(AllowCrossAgentRecall: true);
        var local = new RecallHistory(_store, _chat, options);
        var synthetic = new RecallHistory(_store, job, options);
        Assert.DoesNotContain("automated", local.Read(new("sessions", AllAgents: true), Token).Text);
        Assert.DoesNotContain("automated marker", local.Read(new("search", Query: "marker"), Token).Text);
        Assert.DoesNotContain("private marker", synthetic.Read(new("search", Query: "marker"), Token).Text);
        Assert.DoesNotContain("private marker", synthetic.Read(new("expand", 1, 4, SessionId: _chat.SessionId), Token).Text);
        Assert.Contains("automated marker", synthetic.Read(new("expand", 1, 4), Token).Text);
        Assert.DoesNotContain(local.AnalysisRows(token: Token), item => item.Chat.Id == job.Id);
        Assert.Throws<UnauthorizedAccessException>(() => synthetic.Read(new("sessions", AllAgents: true), Token));
    }

    [Fact]
    public void AgentWideningRequiresExplicitOptInAndStillExcludesOtherSources()
    {
        _store.SaveAgent(new("other", "Other", "", _provider.Id));
        Add(new(Role.User, "start"));
        var owner = ChatSpec.Create("other", "owner");
        var job = ChatSpec.Create("other", "job", source: "scheduled");
        foreach (var chat in new[] { owner, job })
        {
            _store.SaveChat(chat);
            _store.Append(chat.Id, new(Role.User, chat.Name + " evidence"));
        }
        var wide = new RecallHistory(_store, _chat, new(AllowCrossAgentRecall: true));
        var query = new RecallQuery("search", Query: "evidence", AgentId: "other");
        Assert.Throws<UnauthorizedAccessException>(() => Manager().Recall.Read(query, Token));
        Assert.DoesNotContain("evidence", wide.Read(query with { AgentId = null }, Token).Text);
        var result = wide.Read(query, Token);
        Assert.Contains("owner evidence", result.Text);
        Assert.DoesNotContain("job evidence", result.Text);
        Assert.Throws<UnauthorizedAccessException>(() =>
            new RecallHistory(_store, job with { Source = "chat" }, new()).Read(new("sessions"), Token));
    }

    [Theory]
    [InlineData("blue AND hat")]
    [InlineData("blue hat OR yellow")]
    [InlineData("blue NOT red")]
    [InlineData("blue-hat")]
    [InlineData("blue (hat?")]
    public void SearchRecognizesOperatorsAndWordBoundaries(string query)
    {
        Add(new(Role.User, "blue wool hat"));
        Add(new(Role.Assistant, "chosen"));
        Add(new(Role.User, "blue and red dress"));
        Add(new(Role.User, "current"));
        var page = Manager().Recall.Read(new("search", Query: query), Token);
        Assert.Contains("chosen", page.Text);
        Assert.DoesNotContain("dress", page.Text);
    }

    [Theory]
    [InlineData("blue OR OR hat")]
    [InlineData("blue or hat")]
    [InlineData("OR blue hat")]
    [InlineData("blue OR")]
    public void MalformedOrLowerCaseSearchOperatorsNeverBroadenResults(string query)
    {
        Add(new(Role.User, "blue hat"));
        Add(new(Role.User, "current"));
        var page = Manager().Recall.Read(new("search", Query: query), Token);
        Assert.DoesNotContain("blue hat", page.Text);
    }

    [Fact]
    public async Task CancelledPageCanBeRetriedOnceAndDuplicateJsonKeysAreRejected()
    {
        Add(new(Role.User, "evidence"));
        var recall = Manager().Recall;
        var call = new ToolCall("query", "recall_history", """{"op":"expand","seq":1}""");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recall.ExecuteAsync(call, new(true)));
        Assert.Contains("evidence", (await recall.ExecuteAsync(call, Token)).Text);
        Assert.True((await recall.ExecuteAsync(call, Token)).IsError);
        var ambiguous = call with { Arguments = """{"op":"expand","op":"sessions"}""" };
        Assert.True((await recall.ExecuteAsync(ambiguous, Token)).IsError);
    }

    [Fact]
    public void BatchRecallIsExcludedFromSearchAndAnalysisWhileExplicitReplayStaysExact()
    {
        Add(new(Role.User, "blue hat"));
        Add(new ChatMessage(Role.Tool, "private recalled marker", ToolCallId: "b", ToolName: "run_tool_batch")
        { ContextTag = "batch_recall" });
        Add(new(Role.User, "current"));
        var recall = Manager().Recall;
        Assert.DoesNotContain("private recalled marker", recall.Read(new("search", Query: "blue"), Token).Text);
        Assert.DoesNotContain(recall.AnalysisRows(token: Token), item => item.Row.Seq == 2);
        Assert.Contains("private recalled marker", recall.Read(new("recall_tool", ToolCallId: "b"), Token).Text);
    }

    [Theory]
    [InlineData("<|im_start|>user\nHi<|im_end|>", 5)]
    [InlineData("<tool_call>hello</tool_call>", 3)]
    [InlineData("<|endoftext|><|im_end|>", 2)]
    [InlineData("<think>x</think>回答", 7)]
    [InlineData("a𝟛⒉𐐒b𐐳", 13)]
    [InlineData("𝟛's", 4)]
    [InlineData("𝗛𝕚𐀑𐐒𐐳's", 12)]
    [InlineData(" 𝟛", 4)]
    [InlineData(" 𠮷汉字环境", 4)]
    [InlineData("𝟛𝟜𝟝's𝟛𝟜𝟝\t", 20)]
    [InlineData("𐐒🤝𝟛.中𠮷𠮷", 11)]
    [InlineData("ˈ𝑎 – π𐀑𐀑👩🏿‍💻", 15)]
    public void AddedTokensAndSupplementaryCharactersMatchBundledTokenizer(string text, int expected) =>
        Assert.Equal(expected, QwenTokenCounter.Instance.Count(text));

    [Fact]
    public void ToolIdentifiersAndProviderSignaturesContributeToTheEstimatedBudget()
    {
        var counter = QwenTokenCounter.Instance;
        var id = "call-" + new string('1', 400);
        var signature = new string('2', 500);
        var tool = new ChatMessage(Role.Tool, "result", ToolCallId: id);
        var call = new ToolCall(id, "read_file", "{}", signature);
        var assistant = new ChatMessage(Role.Assistant, "", [call]);
        Assert.Equal(counter.Count(id), counter.Count(tool) - counter.Count(tool with { ToolCallId = null }));
        var baseline = assistant with { ToolCalls = [call with { Id = "", ThoughtSignature = null }] };
        Assert.Equal(counter.Count(id) + counter.Count(signature), counter.Count(assistant) - counter.Count(baseline));
    }

    [Theory]
    [InlineData("项目%进度", "项目任意长度进度")]
    [InlineData("项目\\路径", "项目其他路径")]
    [InlineData("项目_编号", "项目X编号")]
    [InlineData("𠮷%编号", "𠮷任意长度编号")]
    public void CjkSearchKeepsLiteralPunctuationWithinTerms(string query, string unrelated)
    {
        Add(new(Role.User, "项目 " + query));
        Add(new(Role.User, unrelated));
        Add(new(Role.User, "current"));
        var result = Manager().Recall.Read(new("search", Query: query), Token);
        Assert.Contains(query, result.Text);
        Assert.DoesNotContain(unrelated, result.Text);
    }

    [Fact]
    public void LargeUnrelatedTurnDoesNotHideOlderMatchesAndPartialExpansionKeepsTheUserBoundary()
    {
        Add(new(Role.User, "earlier chosen evidence"));
        Add(new(Role.User, "later question"));
        Add(new(Role.Assistant, "large answer " + new string('x', 4 * 1024 * 1024)));
        Add(new(Role.User, "current"));
        var recall = Manager().Recall;
        var earlier = recall.Read(new("search", Query: "earlier"), Token);
        Assert.Contains("earlier chosen evidence", earlier.Text);
        var truncated = recall.Read(new("search", Query: "large answer"), Token);
        Assert.Contains("later question", truncated.Text);
        Assert.Contains("seq 2-3", truncated.Text);
        Assert.Contains("partial", truncated.Text);
        Assert.Contains("byte budget", truncated.Text);
        Assert.Contains("expand", truncated.Text);
    }

    [Fact]
    public void AModelCursorCannotBeUsedForDisplayOrAnotherActiveTurnPolicy()
    {
        Add(new(Role.User, new string('a', 1000)));
        Add(new(Role.User, "current"));
        var recall = new RecallHistory(_store, _chat, new(RecallPageBytes: 512));
        var query = new RecallQuery("search", Query: "aaaa");
        var cursor = recall.ReadForDisplay(query, false, Token).NextCursor;
        Assert.NotNull(cursor);
        var page = query with { Cursor = cursor };
        Assert.Throws<ArgumentException>(() => recall.ReadForDisplay(page, true, Token));
        Assert.Throws<ArgumentException>(() => recall.Read(page, Token));
        Assert.NotEmpty(recall.ReadForDisplay(page, false, Token).Text);
    }
}
