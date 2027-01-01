using System.Globalization;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Runtime.Tests;

public sealed class ScrollRetentionTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-scroll-retention-");
    private readonly PawStore _store;
    private readonly ChatSpec _chat = ChatSpec.Create("main", "Current");
    private readonly ProviderProfile _provider = new("test", "Local", ProviderKind.OpenAI, "http://localhost", "model");
    private readonly ManualClock _clock = new();
    private DateTimeOffset Boundary => _clock.Now.AddDays(-1);

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new DateTimeOffset(2027, 3, 1, 10, 11, 12, TimeSpan.Zero).AddTicks(1234567);
        public int Reads { get; private set; }

        public override DateTimeOffset GetUtcNow()
        {
            Reads++;
            return Now;
        }
    }

    public ScrollRetentionTests()
    {
        _store = new PawStore(_root.FullName);
        _store.SaveProvider(_provider);
        _store.SaveAgent(new("main", "Main", "", _provider.Id));
        _store.SaveAgent(new("other", "Other", "", _provider.Id));
        _store.SaveChat(_chat);
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }

    private RecallHistory Recall(int days = 1, bool wide = false) =>
        new(_store, _chat, new(HistoryRetentionDays: days, AllowCrossAgentRecall: wide), _clock);

    private ChatSpec Session(string name, string agent = "main", bool archived = false)
    {
        var chat = ChatSpec.Create(agent, name) with { Archived = archived };
        _store.SaveChat(chat);
        return chat;
    }

    private void Add(ChatMessage message, DateTimeOffset time, ChatSpec? chat = null) =>
        _store.Append((chat ?? _chat).Id, message with { CreatedAt = time });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(36500)]
    public void LegacyProfilesDefaultToUnlimitedAndSettingsSurviveRestart(int days)
    {
        _store.SetSetting("scroll-options:main", """{"TriggerRatio":0.7}""");
        var legacy = ScrollOptions.Load(_store, "main");
        Assert.Equal(0, legacy.HistoryRetentionDays);
        var chosen = legacy with { HistoryRetentionDays = days };
        chosen.Save(_store, "main");
        using var reopened = new PawStore(_root.FullName);
        Assert.Equal(chosen, ScrollOptions.Load(reopened, "main"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(36501)]
    public void InvalidRetentionIsRejectedBeforeSavingOrReading(int days)
    {
        var options = new ScrollOptions(HistoryRetentionDays: days);
        Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.Save(_store, "main"));
        Assert.Null(_store.Setting("scroll-options:main"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ScrollContextManager(_store, _chat, options));
        Assert.Throws<ArgumentOutOfRangeException>(() => Recall(days).Read(new("sessions"), Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => Recall(days).AnalysisRows(token: Token).ToArray());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(36500)]
    public void CutoffUsesExactUtcInstantAcrossOffsetsAndDateFilters(int days)
    {
        var edge = _clock.Now.AddDays(-days);
        Add(new(Role.User, "expired marker"), edge.AddTicks(-1).ToOffset(TimeSpan.FromHours(14)));
        Add(new(Role.User, "boundary marker"), edge.ToOffset(TimeSpan.FromHours(-11)));
        Add(new(Role.Assistant, "retained marker"), edge.AddTicks(1));
        Add(new(Role.User, "active"), _clock.Now);
        var recall = Recall(days);
        var date = edge.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var query = new RecallQuery("search", Query: "marker", CreatedOn: date);
        foreach (var page in new[]
        {
            recall.Read(new("expand", 1, 3), Token),
            recall.ReadForDisplay(new("expand", 1, 3), true, Token),
            recall.Read(query, Token),
            recall.ReadForDisplay(query, false, Token)
        })
        {
            Assert.DoesNotContain("expired marker", page.Text);
            Assert.Contains("boundary marker", page.Text);
            Assert.Contains("retained marker", page.Text);
        }
        Assert.Equal([3L, 2L], recall.AnalysisRows(token: Token).Select(x => x.Row.Seq));
        Assert.Empty(recall.AnalysisRows(hi: 1, includeCurrentTurn: true, token: Token));
        Assert.DoesNotContain("expired marker", recall.Read(new("expand", Seq: 1), Token).Text);
    }

    [Fact]
    public async Task OriginalRowsAndCurrentModelContextSurviveARecallLimit()
    {
        Add(new(Role.User, "original question"), Boundary.AddDays(-50));
        Add(new(Role.Assistant, "original answer"), Boundary.AddDays(-49));
        Add(new(Role.User, "active request"), _clock.Now);
        var original = _store.Rows(_chat.Id);
        new ScrollOptions(HistoryRetentionDays: 1).Save(_store, "main");
        var manager = new ScrollContextManager(_store, _chat, clock: _clock);
        var window = await manager.PrepareAsync(_provider, "", [], cancellationToken: Token);

        Assert.Contains(window.Messages, m => m.Text == "original question");
        Assert.Contains(window.Messages, m => m.Text == "original answer");
        Assert.Contains(window.Messages, m => m.Text == "active request");
        var savedState = _store.Setting("scroll:" + _chat.Id);
        var query = new RecallQuery("expand", 1, 3);
        Assert.DoesNotContain("original answer", manager.Recall.Read(query, Token).Text);
        Assert.DoesNotContain("original answer", manager.Recall.ReadForDisplay(query, true, Token).Text);
        Assert.Equal(savedState, _store.Setting("scroll:" + _chat.Id));

        using var reopened = new PawStore(_root.FullName);
        Assert.Equal(original, reopened.Rows(_chat.Id));
        new ScrollOptions().Save(reopened, "main");
        var unlimited = new ScrollContextManager(reopened, _chat, clock: _clock);
        Assert.Contains("original answer", unlimited.Recall.Read(query, Token).Text);
        Assert.Equal(original, reopened.Rows(_chat.Id));
    }

    [Fact]
    public void ExpiredRequestsRemainTurnBoundariesWithoutContributingText()
    {
        Add(new(Role.User, "separate question"), Boundary);
        Add(new(Role.Assistant, "unrelated answer"), Boundary);
        Add(new(Role.User, "hidden request"), Boundary.AddTicks(-1));
        Add(new(Role.Assistant, "matching response"), Boundary);
        Add(new(Role.User, "expired current request"), Boundary.AddTicks(-1));
        Add(new(Role.Assistant, "active response"), _clock.Now);
        var recall = Recall();

        var search = recall.Read(new("search", Query: "response"), Token).Text;

        Assert.Contains("matching response", search);
        Assert.DoesNotContain("unrelated answer", search);
        Assert.DoesNotContain("hidden request", search);
        Assert.DoesNotContain("active response", search);
        Assert.DoesNotContain("matching response", recall.Read(new("search", Query: "hidden"), Token).Text);
        var display = recall.ReadForDisplay(new("search", Query: "active"), true, Token).Text;
        Assert.Contains("active response", display);
        Assert.DoesNotContain("matching response", display);
        Assert.Equal([4L, 2L, 1L], recall.AnalysisRows(token: Token).Select(x => x.Row.Seq));
        Assert.Equal([6L, 4L, 2L, 1L], recall.AnalysisRows(includeCurrentTurn: true, token: Token).Select(x => x.Row.Seq));
    }

    [Fact]
    public void SessionsFilterBeforeTheLimitAndIgnoreRecentMetadataOrPartialRows()
    {
        Add(new(Role.User, "old"), Boundary.AddTicks(-1));
        Add(new(Role.Assistant, "partial", IsPartial: true), _clock.Now);
        var retained = Session("Retained archive", archived: true);
        Add(new(Role.User, "yes"), Boundary, retained);
        var expired = Session("Expired rename");
        Add(new(Role.User, "no"), Boundary.AddDays(-1), expired);
        var query = new RecallQuery("sessions", K: 1);
        var recall = Recall();

        var sessions = recall.Read(query, Token).Text;

        Assert.Contains(retained.Name, sessions);
        Assert.DoesNotContain(expired.Name, sessions);
        Assert.DoesNotContain(_chat.Name, sessions);
        Assert.Contains(retained.Name, recall.ReadForDisplay(query, true, Token).Text);
        Assert.DoesNotContain(expired.Name, recall.Read(query with { SessionId = expired.SessionId }, Token).Text);
        Assert.Contains(_chat.Name, Recall(0).Read(query, Token).Text);
    }

    [Fact]
    public void ExpiredAssistantArgumentsDoNotLeakOrFallBackToReusedCallIds()
    {
        Add(new(Role.User, "request"), Boundary);
        Add(new(Role.Assistant, "older invocation", [new("same", "read_file", "earlier args")]), Boundary);
        Add(new(Role.Tool, "earlier result", ToolCallId: "same", ToolName: "read_file"), Boundary);
        Add(new(Role.Assistant, "aged invocation", [new("same", "read_file", "aged args")]), Boundary.AddTicks(-1));
        var attachment = new Attachment("current.png", "image/png", "eA==");
        Add(new(Role.Tool, "retained result", ToolCallId: "same", ToolName: "read_file", Attachments: [attachment]), Boundary);
        Add(new(Role.User, "next"), _clock.Now);
        var recall = Recall();
        var query = new RecallQuery("recall_tool", ToolCallId: "same", Seq: 5);

        var tool = recall.Read(query, Token);

        Assert.Contains("retained result", tool.Text);
        Assert.DoesNotContain("invocation", tool.Text);
        Assert.DoesNotContain("args", tool.Text);
        Assert.DoesNotContain("earlier result", tool.Text);
        Assert.Equal(attachment, Assert.Single(tool.Attachments!));
        Assert.DoesNotContain("aged args", recall.Read(new("search", Query: "retained"), Token).Text);
        Assert.DoesNotContain("aged args", recall.Read(new("expand", 4, 5), Token).Text);
        Assert.Equal([5L], recall.AnalysisRows(lo: 4, hi: 5, token: Token).Select(x => x.Row.Seq));
        Assert.Contains("aged args", Recall(0).Read(query, Token).Text);
    }

    [Fact]
    public async Task ExpiredResultNeverReturnsTextOrMediaEvenThroughTheToolBinding()
    {
        Add(new(Role.User, "request"), Boundary);
        Add(new(Role.Assistant, "action", [new("a", "read_file", "{}"), new("b", "read_file", "{}")]), Boundary);
        var old = new Attachment("expired-name", "image/png", "eA==");
        Add(new(Role.Tool, "expired result", ToolCallId: "a", ToolName: "read_file", Attachments: [old]), Boundary.AddTicks(-1));
        Add(new(Role.Tool, "fresh result", ToolCallId: "b", ToolName: "read_file"), Boundary);
        Add(new(Role.User, "next"), _clock.Now);
        var recall = Recall();
        var stale = new RecallQuery("recall_tool", ToolCallId: "a", Seq: 3);

        foreach (var page in new[]
        {
            recall.Read(stale, Token), recall.Read(stale with { Seq = null }, Token),
            recall.ReadForDisplay(stale, true, Token), recall.Read(new("expand", 2, 4), Token),
            recall.Read(new("search", Query: "result"), Token)
        })
        {
            Assert.Null(page.Attachments);
            Assert.DoesNotContain("expired", page.Text);
        }
        var response = await recall.ExecuteAsync(new("id", "recall_history",
            """{"op":"recall_tool","tool_call_id":"a","seq":3}"""), Token);
        Assert.Null(response.Attachments);
        Assert.DoesNotContain("expired", response.Text);
        Assert.Contains("fresh result", recall.Read(new("recall_tool", ToolCallId: "b"), Token).Text);
        Assert.Equal([4L, 2L, 1L], recall.AnalysisRows(token: Token).Select(x => x.Row.Seq));
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(0, 1, false)]
    [InlineData(0, 2, true)]
    [InlineData(1, 0, false)]
    [InlineData(1, 3, false)]
    [InlineData(3, 1, false)]
    [InlineData(2, 3, true)]
    public void CrossAgentRecallEnforcesBothWindowsOnEveryPath(int sourceDays, int targetDays, bool visible)
    {
        var other = Session("foreign session", "other", archived: true);
        var time = _clock.Now.AddDays(-2);
        Add(new(Role.User, "foreign request"), time, other);
        Add(new(Role.Tool, "foreign result", ToolCallId: "cross", ToolName: "read_file"), time, other);
        var recall = Recall(sourceDays, wide: true);
        new ScrollOptions(Enabled: false, HistoryRetentionDays: targetDays).Save(_store, "other");
        var search = new RecallQuery("search", Query: "foreign", AgentId: "other");

        foreach (var query in new[]
        {
            search,
            new RecallQuery("expand", 1, 2, AgentId: "other"),
            new RecallQuery("recall_tool", ToolCallId: "cross", AgentId: "other"),
            new RecallQuery("sessions", AgentId: "other")
        })
        {
            Assert.Equal(visible, recall.Read(query, Token).Text.Contains("foreign"));
            var all = query with { AgentId = null, AllAgents = true };
            Assert.Equal(visible, recall.Read(all, Token).Text.Contains("foreign"));
            Assert.Equal(visible, recall.ReadForDisplay(all, true, Token).Text.Contains("foreign"));
        }
        Assert.Empty(recall.AnalysisRows(token: Token));
        Assert.Throws<UnauthorizedAccessException>(() => Recall(0).Read(search, Token));
    }

    [Fact]
    public void ANewlyTightenedPolicyAppliesToAnExistingReaderAndInvalidLimitsFailClosed()
    {
        var other = Session("target", "other");
        Add(new(Role.User, "historical owner"), Boundary.AddTicks(-1));
        Add(new(Role.User, "historical target"), Boundary.AddTicks(-1), other);
        var recall = Recall(0, wide: true);
        var query = new RecallQuery("expand", 1, 2, AllAgents: true);
        Assert.Contains("historical target", recall.Read(query, Token).Text);
        new ScrollOptions(HistoryRetentionDays: 1).Save(_store, "other");
        Assert.DoesNotContain("historical target", recall.Read(query, Token).Text);
        Assert.Contains("historical owner", recall.Read(query, Token).Text);
        new ScrollOptions(HistoryRetentionDays: 1, AllowCrossAgentRecall: true).Save(_store, "main");
        Assert.DoesNotContain("historical", recall.Read(query, Token).Text);
        Assert.Empty(recall.AnalysisRows(includeCurrentTurn: true, token: Token));
        _store.SetSetting("scroll-options:other", """{"HistoryRetentionDays":-1}""");
        Assert.Throws<ArgumentOutOfRangeException>(() => recall.Read(query, Token));
    }

    [Fact]
    public void EveryPageRechecksRetentionWithOneStableClockReadingAcrossAgents()
    {
        var other = Session("target", "other");
        Add(new(Role.User, "recent " + new string('x', 1000)), Boundary);
        Add(new(Role.User, "other record"), Boundary, other);
        var options = new ScrollOptions(HistoryRetentionDays: 1, RecallPageBytes: 512, AllowCrossAgentRecall: true);
        var recall = new RecallHistory(_store, _chat, options, _clock);
        var query = new RecallQuery("expand", 1, 2, AllAgents: true);
        var page = recall.Read(query, Token);
        Assert.Contains("recent", page.Text);
        Assert.NotNull(page.NextCursor);
        Assert.Equal(1, _clock.Reads);
        _clock.Now = _clock.Now.AddTicks(1);
        Assert.Throws<InvalidDataException>(() => recall.Read(query with { Cursor = page.NextCursor }, Token));
        Assert.Equal(2, _clock.Reads);
        Assert.DoesNotContain("recent", recall.Read(query, Token).Text);
        Assert.Equal(3, _clock.Reads);
    }
}
