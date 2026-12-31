using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Decisions.Tests;

public sealed class CompactionTests : DecisionFixture
{
    [Fact]
    public async Task OnlySuccessfulArchivedResultsGetRecoverablePreviews()
    {
        var model = new Model();
        using var client = new DecisionClient(Enabled with { PreviewChars = 24 }, model.SendAsync);
        var history = History();
        history.AddRange(Pair("active", "private active evidence"));
        var refs = Refs("a", "active");
        string before = JsonSerializer.Serialize(history);
        var selection = await client.SelectAsync(history, refs);
        Assert.Equal(DecisionStatus.Completed, selection.Status);
        Assert.Equal(new TokenUsage(40), selection.Usage);
        var preview = Assert.Single(selection.Previews);
        Assert.Equal("a", preview.CallId);
        Assert.Equal(history[2].Id, preview.MessageId);
        Assert.Equal(refs["a"], preview.SourceReference);
        Assert.Equal(.01, preview.Probability);
        Assert.Contains("…", preview.Text);
        Assert.EndsWith("[Compacted output. Recover from: " + refs["a"] + "]", preview.Text);
        Assert.True(preview.Text.Length < history[2].Text.Length);
        Assert.Equal(before, JsonSerializer.Serialize(history));
        var request = Assert.Single(model.Requests);
        var state = request.GetProperty("state");
        Assert.Equal("Check the report", state.GetProperty("goal").GetString());
        var unit = Assert.Single(state.GetProperty("evidence_units").EnumerateArray());
        Assert.Equal("read_file", unit.GetProperty("tool").GetString());
        Assert.False(unit.GetProperty("input_complete").GetBoolean());
        Assert.Contains("file_path", unit.GetProperty("input").GetString());
        Assert.True(unit.GetProperty("preview_complete").GetBoolean());
        Assert.Equal(history[2].Text, unit.GetProperty("result_preview").GetString());
        Assert.Equal(history[2].Text.Length, unit.GetProperty("result_chars").GetInt32());
        var question = Assert.Single(request.GetProperty("questions").EnumerateObject());
        Assert.Equal("noul", question.Value.GetProperty("type").GetString());
        Assert.Equal(unit.GetProperty("id").GetString(), question.Name);
        Assert.DoesNotContain("private", request.GetRawText());
        Assert.DoesNotContain("recall_history", request.GetRawText());
        history[2] = history[2] with { Text = preview.Text };
        Assert.Empty((await client.SelectAsync(history, refs)).Previews);
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task ActiveTurnAndRecentMessagesAreBothProtectedIncludingSyntheticContinuations()
    {
        var model = new Model();
        using var client = new DecisionClient(Enabled with { PreserveRecentMessages = 6 }, model.SendAsync);
        List<ChatMessage> history =
        [
            User("Earlier"), .. Pair("old"), .. Pair("recent"),
            User("Current request"), .. Pair("active"), User("continue") with { ContextTag = "loop_continuation" }
        ];
        var selection = await client.SelectAsync(history, Refs("old", "recent", "active"));
        Assert.Equal("old", Assert.Single(selection.Previews).CallId);
        var state = Assert.Single(model.Requests).GetProperty("state");
        Assert.Equal("Current request", state.GetProperty("goal").GetString());
        Assert.DoesNotContain("continue", state.GetRawText());
    }

    [Fact]
    public async Task InputsSignaturesReasoningAndSystemInstructionsStayOutOfEvidence()
    {
        var model = new Model();
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var history = History();
        history[0] = new(Role.System, "private-system");
        history[1] = new(Role.Assistant, "", [new("a", "read_file",
            """{"file_path":"private-input","notes":"api_key=private-code"}""", "private-signature")],
            Reasoning: "private-reasoning");
        history.Add(new(Role.Assistant, "Visible explanation", Reasoning: "private-current-thought"));
        var result = await client.SelectAsync(history, Refs("a"));
        Assert.Single(result.Previews);
        string body = Assert.Single(model.Requests).GetRawText();
        Assert.Contains("Visible explanation", body);
        Assert.DoesNotContain("private-", body);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("partial_result")]
    [InlineData("partial_call")]
    [InlineData("attachment")]
    [InlineData("different_tool")]
    [InlineData("no_result")]
    [InlineData("no_call")]
    [InlineData("duplicate_call")]
    [InlineData("duplicate_result")]
    [InlineData("duplicate_message")]
    [InlineData("missing_task")]
    [InlineData("first_message")]
    [InlineData("too_short")]
    [InlineData("no_archive")]
    [InlineData("ambiguous_archive")]
    [InlineData("bad_arguments")]
    [InlineData("sensitive_target")]
    [InlineData("sensitive_output")]
    [InlineData("sensitive_goal")]
    [InlineData("already_folded")]
    [InlineData("already_compacted")]
    public async Task ProtectedOrAmbiguousPairsAreNeverSent(string scenario)
    {
        var model = new Model();
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var h = History();
        var refs = Refs("a");
        switch (scenario)
        {
            case "error": h[2] = h[2] with { IsError = true }; break;
            case "partial_result": h[2] = h[2] with { IsPartial = true }; break;
            case "partial_call": h[1] = h[1] with { IsPartial = true }; break;
            case "attachment": h[2] = h[2] with { Attachments = [new("doc", "text/plain", "private")] }; break;
            case "different_tool": h[2] = h[2] with { ToolName = "write_file" }; break;
            case "no_result": h[2] = User("no matching result"); break;
            case "no_call": h[1] = User("no matching call"); break;
            case "duplicate_call": h.Add(Pair()[0]); break;
            case "duplicate_result": h.Add(Pair()[1]); break;
            case "duplicate_message": h[2] = h[2] with { Id = h[1].Id }; break;
            case "missing_task": h[3] = new(Role.Assistant, "reply"); break;
            case "first_message": h.RemoveAt(0); h.Add(User("next")); break;
            case "too_short": h[2] = h[2] with { Text = "short" }; break;
            case "no_archive": refs = Refs("other"); break;
            case "ambiguous_archive": refs["a"] = "pointer\nother"; break;
            case "bad_arguments": h[1].ToolCalls![0] = new("a", "read_file", "[]"); break;
            case "sensitive_target": h[1].ToolCalls![0] = new("a", "read_file", """{"api_key":"private"}"""); break;
            case "sensitive_output": h[2] = h[2] with { Text = "password=private\n" + h[2].Text }; break;
            case "sensitive_goal": h[3] = User("Authorization: Bearer private-key"); break;
            case "already_folded": h[2] = h[2] with { Text = "[scroll folded] " + h[2].Text }; break;
            case "already_compacted": h[2] = h[2] with { ContextTag = "decision_compacted" }; break;
        }
        var result = await client.SelectAsync(h, refs);
        Assert.Empty(result.Previews);
        Assert.Contains(result.Status, new[] { DecisionStatus.NoCandidates, DecisionStatus.Withheld });
        Assert.Empty(model.Requests);
    }

    [Theory]
    [InlineData("history")]
    [InlineData("result")]
    [InlineData("arguments")]
    [InlineData("reference")]
    public async Task AStaleSnapshotCannotProducePreviews(string situation)
    {
        var history = History();
        var refs = Refs("a");
        var model = new Model
        {
            Modify = _ =>
            {
                switch (situation)
                {
                    case "history": history.Add(User("new input")); break;
                    case "result": history[2] = history[2] with { Text = "updated" }; break;
                    case "arguments": history[1].ToolCalls![0] = new("a", "read_file", "{}"); break;
                    case "reference": refs["a"] = "another source"; break;
                }
            }
        };
        using var client = new DecisionClient(Enabled, model.SendAsync);
        var selection = await client.SelectAsync(history, refs);
        Assert.Equal(DecisionStatus.Withheld, selection.Status);
        Assert.Empty(selection.Previews);
        Assert.Equal(new TokenUsage(40), selection.Usage);
    }

    [Fact]
    public async Task ProbabilitySortingIsStableAndOnlyLowScoresQualify()
    {
        var model = new Model
        {
            Modify = response =>
            {
                var answers = response["answers"]!;
                answers["t1"]!["noul"] = .1;
                answers["t2"]!["noul"] = .01;
                answers["t3"]!["noul"] = .101;
                answers["t4"]!["noul"] = .01;
            }
        };
        using var client = new DecisionClient(Enabled with { EvidenceChars = 50 }, model.SendAsync);
        ChatMessage[] history = [User("Earlier"), .. Pair("a"), .. Pair("b"), .. Pair("c"), .. Pair("d"), User("Current")];
        var selection = await client.SelectAsync(history, Refs("a", "b", "c", "d"));
        Assert.Equal(["b", "d", "a"], selection.Previews.Select(p => p.CallId));
        Assert.False(Assert.Single(model.Requests).GetProperty("state").GetProperty("evidence_units")[0]
            .GetProperty("preview_complete").GetBoolean());
    }

    [Fact]
    public async Task OversizedEvidenceIsKeptAndSmallerUnitsAreBatchedOnce()
    {
        var model = new Model();
        using var client = new DecisionClient(Enabled, model.SendAsync);
        string large = new string('界', 2500);
        string medium = new string('界', 980);
        ChatMessage[] history =
        [
            User("Earlier"), .. Pair("a", medium), .. Pair("b", large), .. Pair("c", medium), User("Current")
        ];
        var selection = await client.SelectAsync(history, Refs("a", "b", "c"));
        Assert.Equal(["a", "c"], selection.Previews.Select(p => p.CallId));
        Assert.Equal(new TokenUsage(80), selection.Usage);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal(2, model.Requests.Select(r => Assert.Single(r.GetProperty("questions").EnumerateObject()).Name)
            .Distinct().Count());
    }

    [Fact]
    public async Task AMalformedLaterBatchRejectsTheEntireProposal()
    {
        int count = 0;
        var model = new Model
        {
            Modify = response =>
            {
                if (++count == 2)
                    response["answers"] = null;
            }
        };
        using var client = new DecisionClient(Enabled, model.SendAsync);
        string medium = new string('界', 980);
        ChatMessage[] history = [User("Earlier"), .. Pair("a", medium), .. Pair("b", medium), User("Current")];
        var selection = await client.SelectAsync(history, Refs("a", "b"));
        Assert.Equal(2, count);
        Assert.Empty(selection.Previews);
        Assert.Equal(DecisionStatus.InvalidResponse, selection.Status);
    }

    [Fact]
    public async Task TruncationDoesNotSplitSurrogatePairs()
    {
        string wide = string.Concat(Enumerable.Repeat("💡", 600));
        var model = new Model();
        using var client = new DecisionClient(Enabled with { PreviewChars = 25, EvidenceChars = 120 }, model.SendAsync);
        ChatMessage[] history = [User("Earlier"), .. Pair("a", wide), User("Current")];
        var selection = await client.SelectAsync(history, Refs("a"));
        string text = Assert.Single(selection.Previews).Text;
        Assert.Equal(text, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text)));
        Assert.DoesNotContain("\uFFFD", Assert.Single(model.Requests).GetRawText());
    }
}
