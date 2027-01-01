using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Runtime.Tests;

public sealed partial class ScrollRecoveryTests
{
    // Upstream scroll/manager.py _bounded_summary_text, _summary_archived_records
    // and _fit_summary_records preserve both endpoints at each clipping stage.
    [Theory]
    [InlineData(64_000)]
    [InlineData(4_000)]
    public async Task ScrollParityEvidenceRetainsEndpointsOfEachRoleAndToolArguments(int contextSize)
    {
        static string Long(string kind) => $"{kind}-begin {new string('x', 9000)} {kind}-end";
        Add(new(Role.User, Long("request")));
        Add(new(Role.Assistant, "", [new("job", "inspect", "{\"query\":\"" + Long("arguments") + "\"}")]));
        Add(new(Role.Tool, Long("outcome"), ToolCallId: "job", ToolName: "inspect"));
        Add(new(Role.Assistant, Long("answer")));
        Add(new(Role.User, "Continue with this request"));

        var prompt = await ScrollParityPrompt(contextSize);

        Assert.All(new[] { "request", "arguments", "outcome", "answer" }, kind =>
        {
            Assert.Contains(kind + "-begin", prompt);
            Assert.Contains(kind + "-end", prompt);
        });
        Assert.DoesNotContain(new string('x', 9000), prompt);
        Assert.DoesNotContain("Continue with this request", prompt);
        Assert.True(prompt.Length <= contextSize - Math.Min(4000, contextSize / 4));
    }

    [Theory]
    [InlineData(true, "error")]
    [InlineData(false, "success")]
    public async Task ScrollParitySummarySeparatesToolStateFromOutcomeText(bool failed, string state)
    {
        Add(new(Role.User, "Check the output"));
        Add(new(Role.Assistant, "", [new("job", "inspect", "{}")]));
        Add(new(Role.Tool, "Process exited", ToolCallId: "job", ToolName: "inspect", IsError: failed));
        Add(new(Role.User, "What happened?"));

        var prompt = await ScrollParityPrompt(8000);
        var evidence = Assert.Single(prompt.Split('\n'), line => line.Contains("Process exited", StringComparison.Ordinal));

        Assert.Contains("tool_result state=" + state, evidence);
        Assert.Contains("name=inspect", evidence);
        Assert.Contains("id=job", evidence);
    }

    // Upstream scroll/serialize.py and tool_message_utils.media_ref retain
    // searchable media descriptors even if no plain text accompanied the file.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScrollParityAttachmentOnlyEvidenceIsSearchableWithoutBinaryPayload(bool toolResult)
    {
        const string payload = "QVRUQUNITUVOVF9QQVlMT0FE";
        var attachment = new Attachment("stock.csv", "text/csv", payload);
        if (toolResult)
        {
            Add(new(Role.User, "Read inventory"));
            Add(new(Role.Assistant, "", [new("job", "inspect", "{}")]));
            Add(new(Role.Tool, "", ToolCallId: "job", ToolName: "inspect", Attachments: [attachment]));
        }
        else Add(new(Role.User, "", Attachments: [attachment]));
        Add(new(Role.Assistant, "Received"));
        Add(new(Role.User, "Continue"));

        var prompt = await ScrollParityPrompt(8000);
        var manager = Manager();
        var search = manager.Recall.Read(new("search", Query: "stock.csv"), Token);
        Assert.All(new[] { prompt, search.Text }, text =>
        {
            Assert.Contains(attachment.Name, text);
            Assert.Contains(attachment.MediaType, text);
            Assert.DoesNotContain(payload, text);
        });
        var binarySearch = manager.Recall.Read(new("search", Query: payload), Token);
        Assert.DoesNotContain(attachment.Name, binarySearch.Text);
    }

    [Fact]
    public async Task ScrollParityPreFoldReusesOnlyPairedOriginalEvidenceAcrossDuplicateCallIds()
    {
        Add(new(Role.User, "Prior request"));
        Add(new(Role.System, "excluded-system"));
        Add(new(Role.User, "excluded-banner") { ContextTag = "scroll_memory" });
        Add(new(Role.Assistant, "excluded-stream", IsPartial: true));
        Add(new(Role.Assistant, "excluded-incomplete", [new("job", "inspect", "{}"), new("lost", "read", "{}")]));
        Add(new(Role.Tool, "excluded-partial-group", ToolCallId: "job", ToolName: "inspect"));
        Add(new(Role.Assistant, "", [new("job", "inspect", "{}"), new("other", "read", "{}")]));
        Add(new(Role.Tool, "AUX", ToolCallId: "other", ToolName: "read"));
        Add(new(Role.Tool, "excluded-mismatched", ToolCallId: "job", ToolName: "wrong"));
        Add(new(Role.Tool, "FIRST " + new string('x', 2400), ToolCallId: "job", ToolName: "inspect"));
        Add(new(Role.Assistant, "", [new("job", "inspect", "{}")]));
        Add(new(Role.Tool, "SECOND " + new string('y', 2400), ToolCallId: "job", ToolName: "inspect"));
        for (int i = 0; i < 5; i++) Tool(i, "Newer");
        Add(new(Role.Assistant, new string('x', 6000), Reasoning: "excluded-reasoning"));
        Add(new(Role.User, "Latest request"));
        Add(new(Role.Assistant, "", [new("job", "inspect", "{}"), new("other", "read", "{}")]));
        Add(new(Role.Tool, "Live second", ToolCallId: "other", ToolName: "read"));
        Add(new(Role.Tool, "Live first", ToolCallId: "job", ToolName: "inspect"));
        Add(new(Role.User, "Continue") { ContextTag = "loop_continuation" });

        string? submitted = null;
        var model = _provider with { ContextSize = 7000 };
        var view = await Manager().PrepareAsync(model, "", [], (prompt, _) =>
        {
            submitted = prompt;
            throw new IOException("Synthetic offline provider");
        }, cancellationToken: Token);

        Assert.Equal(2, view.PreFolded);
        Assert.NotNull(submitted);
        Assert.Contains("FIRST", submitted);
        Assert.Contains("SECOND", submitted);
        Assert.True(submitted.IndexOf("FIRST", StringComparison.Ordinal) < submitted.IndexOf("SECOND", StringComparison.Ordinal));
        Assert.DoesNotContain("excluded-", submitted);
        Assert.DoesNotContain("Latest request", submitted);
        Assert.DoesNotContain("Live second", submitted);
        var restored = await Manager().PrepareAsync(model, "", [], cancellationToken: Token);
        Assert.Equal(["Latest request", "", "Live second", "Live first", "Continue"],
            restored.Messages.Skip(2).Select(m => m.Text));
        Assert.Equal(["job", "other"], restored.Messages[3].ToolCalls!.Select(c => c.Id));
    }

    [Fact]
    public void ScrollParityPendingUserDraftDoesNotExposeTheActiveTurnToSearchOrAnalysis()
    {
        Add(new(Role.User, "Forecast for the archived trip"));
        Add(new(Role.Assistant, "Archived forecast"));
        Add(new(Role.User, "Forecast for the active trip"));
        Add(new(Role.Assistant, "Active forecast"));
        Add(new(Role.User, "Forecast notification") { ContextTag = "task_notification" });
        Add(new(Role.User, "Forecast draft", IsPartial: true));

        var recall = Manager().Recall;
        var query = new RecallQuery("search", Query: "forecast");
        var search = recall.Read(query, Token);
        var projected = recall.AnalysisRows(hi: 3, token: Token).Select(x => x.Row.Seq).Order().ToArray();
        var exact = recall.Read(new("expand", 3, 6), Token);
        Assert.Contains("Forecast for the active trip", exact.Text);
        Assert.DoesNotContain("Forecast draft", exact.Text);
        Assert.Contains("Active forecast", recall.ReadForDisplay(query, includeCurrentTurn: true, token: Token).Text);
        Assert.Contains("Archived forecast", search.Text);
        Assert.Multiple(
            () => Assert.DoesNotContain("active trip", search.Text),
            () => Assert.DoesNotContain("Active forecast", search.Text),
            () => Assert.DoesNotContain("Forecast notification", search.Text),
            () => Assert.DoesNotContain("Forecast draft", search.Text),
            () => Assert.Equal([1L, 2L], projected));
    }

    [Fact]
    public async Task ScrollParitySmallSummaryModelKeepsEveryShortConstraintBetweenLongToolTurns()
    {
        var facts = Enumerable.Range(1, 20).Select(i => $"Requirement {i:D2} has value {i:D2}.").ToArray();
        for (int i = 0; i < facts.Length; i++)
        {
            Add(new(Role.User, facts[i]));
            Add(new(Role.Assistant, new string('a', 4000)));
            Tool(i, new string('x', 4000));
        }
        Add(new(Role.User, "Review the constraints"));

        var prompt = await ScrollParityPrompt(8000);
        int previous = -1;
        foreach (var fact in facts)
        {
            int position = prompt.IndexOf(fact, StringComparison.Ordinal);
            Assert.True(position > previous, $"Missing or reordered fact {fact}");
            previous = position;
        }
        Assert.True(prompt.Length <= 8000 - 2000 - 160);
        Assert.DoesNotContain(new string('x', 4000), prompt);
    }

    private async Task<string> ScrollParityPrompt(int contextSize)
    {
        string? submitted = null;
        var window = await Manager().PrepareAsync(_provider with { ContextSize = contextSize }, "", [], (prompt, _) =>
        {
            submitted = prompt;
            throw new IOException("Synthetic offline provider");
        }, force: true, cancellationToken: Token);

        Assert.NotNull(submitted);
        Assert.True(window.Evicted > 0);
        return submitted;
    }
}
