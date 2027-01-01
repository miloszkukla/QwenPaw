using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Runtime.Tests;

public sealed partial class ScrollRecoveryTests
{
    [Fact]
    public void SessionDirectoryAndTimelineKeepExactSequenceBoundsAndRequestSemantics()
    {
        var stamp = new DateTimeOffset(2026, 8, 24, 21, 33, 1, TimeSpan.FromHours(-3)).AddTicks(1234567);
        Add(new(Role.User, "First message") { CreatedAt = stamp });
        Add(new(Role.Assistant, "Partial", IsPartial: true));
        Add(new(Role.User, "Reminder") { ContextTag = "task_notification" });
        Add(new(Role.Assistant, "An answer\n⟦ cue ⟧"));
        Add(new(Role.User, "Active"));
        Add(new(Role.User, "Carry on") { ContextTag = "auto_continue" });
        var points = _store.Timeline(_chat.Id).ToArray();
        Assert.Equal(_store.Rows(_chat.Id).Reverse().Select(r => new HistoryPoint(r.Seq, r.Message.CreatedAt,
            r.Message.IsRequest, r.Message.IsPartial)), points);
        Assert.Equal(stamp.UtcTicks, points[^1].CreatedAt.UtcTicks);

        var recall = Manager().Recall;
        var list = recall.Read(new("sessions"), Token).Text;
        Assert.Contains("rows=3 first_seq=1 last_seq=4", list);
        var query = new RecallQuery("session", SessionId: _chat.SessionId);
        string rows = recall.Read(query, Token).Text;
        Assert.Contains("First message", rows);
        Assert.Contains("Reminder", rows);
        Assert.Contains("⟦ cue ⟧", rows);
        Assert.DoesNotContain("Partial", rows);
        Assert.DoesNotContain("Active", rows);
        Assert.DoesNotContain("Carry on", rows);
        Assert.Equal(rows, recall.ReadForInspection(query, true, Token).Text);
        var owner = recall.ReadForInspection(query, false, Token).Text;
        Assert.Contains("Active", owner);
        Assert.Contains("Carry on", owner);
        Assert.DoesNotContain("⟦ cue ⟧", recall.ReadForDisplay(query, true, Token).Text);
        Assert.Contains("rows=5 first_seq=1 last_seq=6", recall.ReadForInspection(new("sessions"), false, Token).Text);
        var agents = recall.Read(new("agents"), Token).Text;
        Assert.Contains("agent_id=main sessions=1 rows=3", agents);
        Assert.DoesNotContain("First message", agents);
    }

    [Fact]
    public async Task NamedSessionPaginatesAcrossReopenEvenAsTheActiveRunAddsRecallRequests()
    {
        string evidence = string.Concat(Enumerable.Repeat("Été 🎓 舟\n", 130)) + "last-identifier";
        Add(new(Role.User, "Earlier question"));
        Tool(9, evidence);
        Add(new(Role.Assistant, "Previous answer"));
        Add(new(Role.User, "What happened?"));
        var query = new RecallQuery("session", SessionId: _chat.SessionId);
        var options = new ScrollOptions(RecallPageBytes: 512);
        var recall = new RecallHistory(_store, _chat, options);
        var first = recall.Read(query, Token);
        Assert.NotNull(first.NextCursor);
        var tool = new ToolCall("recall-1", "recall_history",
            JsonSerializer.Serialize(new { op = "session", session_id = _chat.SessionId }));
        var answer = await recall.ExecuteAsync(tool, Token);
        Assert.False(answer.IsError);
        Assert.Equal(first.ToString(), answer.Text);
        Assert.True((await recall.ExecuteAsync(tool, Token)).IsError);
        Add(new(Role.Assistant, "", [tool]));
        Add(answer);

        using var reopened = new PawStore(_root.FullName);
        var next = new RecallHistory(reopened, _chat, options);
        var output = new StringBuilder(first.Text);
        var cursor = first.NextCursor;
        for (int n = 0; cursor != null && n < 20; n++)
        {
            var page = next.Read(query with { Cursor = cursor }, Token);
            Assert.True(Encoding.UTF8.GetByteCount(page.ToString()) <= 512);
            output.Append(page.Text);
            cursor = page.NextCursor;
        }
        Assert.Null(cursor);
        Assert.Contains(evidence, output.ToString());
        Assert.Contains("read_file tool_call_id=call-9", output.ToString());
        Assert.DoesNotContain("What happened?", output.ToString());
        Assert.DoesNotContain("recall-1", output.ToString());
        Assert.Equal(Manager().Recall.Read(query, Token).Text, output.ToString());
        Assert.Throws<ArgumentException>(() => next.Read(query with { Cursor = first.NextCursor, Lo = 3 }, Token));
        Add(new(Role.User, "Next question"));
        Assert.Throws<InvalidDataException>(() => next.Read(query with { Cursor = first.NextCursor }, Token));
    }

    [Fact]
    public void CrossAgentSessionIdsMergeOnlyOnExplicitWideningAndHonorBothRetentionWindows()
    {
        _store.SaveAgent(new("side", "Other", "", _provider.Id));
        var sibling = ChatSpec.Create("side", "Sibling", _chat.SessionId) with { Archived = true };
        var job = ChatSpec.Create("side", "Automation", source: "scheduled");
        var remote = ChatSpec.Create("main", "Remote", _chat.SessionId, "visitor", "teams");
        foreach (var chat in new[] { sibling, job, remote }) _store.SaveChat(chat);
        Add(new(Role.User, "alpha"));
        _store.Append(sibling.Id, new(Role.User, "Expired") { CreatedAt = DateTimeOffset.UtcNow.AddDays(-4) });
        _store.Append(sibling.Id, new(Role.Assistant, "beta"));
        _store.Append(job.Id, new(Role.User, "Automated secret"));
        _store.Append(remote.Id, new(Role.User, "Channel secret"));
        Add(new(Role.Assistant, "gamma"));
        Add(new(Role.User, "delta"));
        var options = new ScrollOptions(AllowCrossAgentRecall: true);
        options.Save(_store, "main");
        new ScrollOptions(HistoryRetentionDays: 2).Save(_store, "side");
        var recall = new RecallHistory(_store, _chat, options);
        var session = new RecallQuery("session", SessionId: _chat.SessionId);
        Assert.DoesNotContain("beta", recall.Read(session, Token).Text);
        var wide = session with { AllAgents = true };
        string result = recall.Read(wide, Token).Text;
        Assert.True(result.IndexOf("alpha", StringComparison.Ordinal) < result.IndexOf("beta", StringComparison.Ordinal));
        Assert.True(result.IndexOf("beta", StringComparison.Ordinal) < result.IndexOf("gamma", StringComparison.Ordinal));
        Assert.DoesNotContain("Expired", result);
        Assert.DoesNotContain("secret", result);
        Assert.DoesNotContain("delta", result);
        Assert.DoesNotContain("alpha", recall.Read(wide with { Lo = 3, Hi = 6 }, Token).Text);
        var other = recall.Read(session with { AgentId = "side" }, Token).Text;
        Assert.Contains("beta", other);
        Assert.DoesNotContain("alpha", other);
        Assert.DoesNotContain("side", recall.Read(new("agents"), Token).Text);
        var agents = recall.Read(new("agents", AllAgents: true), Token).Text;
        Assert.Contains("agent_id=side sessions=1 rows=1", agents);
        Assert.Contains("agent_id=main sessions=1 rows=2", agents);
        Assert.DoesNotContain("secret", agents);

        new ScrollOptions().Save(_store, "main");
        Assert.Throws<UnauthorizedAccessException>(() => recall.Read(wide, Token));
        Assert.Throws<UnauthorizedAccessException>(() => recall.Read(new("agents", AllAgents: true), Token));
        var narrowed = new RecallHistory(_store, remote, options);
        Assert.Throws<UnauthorizedAccessException>(() => narrowed.Read(wide, Token));
        Assert.DoesNotContain("alpha", narrowed.ReadForInspection(session, false, Token).Text);
    }

    [Fact]
    public void SessionAndAgentCursorRechecksLiveRetentionAndRejectsAnUnspecifiedSession()
    {
        var other = ChatSpec.Create("main", "Earlier", "design");
        _store.SaveChat(other);
        _store.Append(other.Id, new(Role.User, new string('b', 950)) { CreatedAt = DateTimeOffset.UtcNow.AddDays(-7) });
        _store.Append(other.Id, new(Role.Assistant, "Current note"));
        var recall = new RecallHistory(_store, _chat, new(RecallPageBytes: 512));
        var query = new RecallQuery("session", SessionId: other.SessionId);
        var first = recall.Read(query, Token);
        Assert.NotNull(first.NextCursor);
        new ScrollOptions(HistoryRetentionDays: 1).Save(_store, "main");
        Assert.Throws<InvalidDataException>(() => recall.Read(query with { Cursor = first.NextCursor }, Token));
        var retained = recall.Read(query, Token).Text;
        Assert.Contains("Current note", retained);
        Assert.DoesNotContain(new string('b', 30), retained);
        Assert.Contains("sessions=1 rows=1", recall.Read(new("agents"), Token).Text);
        Assert.Throws<ArgumentException>(() => recall.Read(new("session"), Token));
        Assert.Throws<ArgumentException>(() => recall.Read(query with { Lo = 2, Hi = 1 }, Token));
        Assert.Throws<ArgumentException>(() => recall.Read(query with { Hi = 0 }, Token));
        Assert.Contains("No recorded", recall.Read(query with { SessionId = "missing" }, Token).Text);
    }
}
