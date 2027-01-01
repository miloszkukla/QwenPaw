using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed partial class AgentStatsTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2032, 2, 28, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly First = new(2032, 2, 28);
    private static readonly DateOnly Last = new(2032, 3, 1);
    private static readonly AgentStatsTotals Empty = new(0, 0, 0, 0, 0, 0, 0, 0, 0);
    private const string Secret = "PRIVATE_FIXTURE";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-statistics-");
    private readonly PawStore _store;

    public AgentStatsTests()
    {
        _store = new(_root.FullName);
        _store.SaveProvider(new("p", Secret, ProviderKind.OpenAI, "https://offline.invalid", Secret));
        _store.SaveAgent(new("main", Secret, Secret, "p"));
        _store.SaveAgent(new("other", Secret, Secret, "p"));
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }

    private ChatSpec Chat(DateTimeOffset created, string channel = "console", string agent = "main",
        bool archived = false, string? session = null, string user = Secret)
    {
        var chat = ChatSpec.Create(agent, Secret, session, user, channel) with
        {
            CreatedAt = created,
            UpdatedAt = created,
            Archived = archived
        };
        _store.SaveChat(chat);
        return chat;
    }

    private ChatMessage Append(ChatSpec chat, Role role, DateTimeOffset at, int requests = 0, bool partial = false)
    {
        var calls = Enumerable.Range(0, requests).Select(i => new ToolCall($"request-{i}", Secret, "{}")).ToArray();
        var message = new ChatMessage(role, Secret, requests == 0 ? null : calls, IsPartial: partial) { CreatedAt = at };
        _store.Append(chat.Id, message);
        return message;
    }

    private static RunInfo Run(ChatSpec chat, DateTimeOffset start, TokenUsage? usage = null) =>
        new(Guid.NewGuid().ToString("N"), chat.Id, "p", Secret, RunState.Completed, start, start, usage);

    [Fact]
    public async Task ScopedCountsRespectUtcAndChannelBoundariesAndKeepEmptyDays()
    {
        var old = Chat(Start.AddTicks(-1), archived: true, session: "shared");
        var toolOnly = Chat(Start, "mobile", session: "shared");
        var phone = Chat(Start.AddDays(2), "mobile", session: "shared", user: "second");
        Chat(Start.AddMinutes(1));
        var end = Start.AddDays(3);
        Append(old, Role.User, Start.AddTicks(-1));
        Append(old, Role.User, Start.ToOffset(TimeSpan.FromHours(-8)));
        Append(old, Role.Assistant, Start.AddMinutes(1), 2);
        Append(old, Role.Tool, Start.AddMinutes(2), 5);
        Append(old, Role.System, Start.AddMinutes(2), 2);
        Append(toolOnly, Role.Tool, Start.AddDays(1).AddTicks(-1));
        Append(old, Role.User, end.AddHours(-2), 2);
        Append(old, Role.Assistant, end.AddTicks(-1).ToOffset(TimeSpan.FromHours(12)));
        Append(old, Role.Assistant, end, 5);
        Append(phone, Role.User, Start.AddDays(2));
        Append(phone, Role.Assistant, Start.AddDays(2), 1);
        Append(phone, Role.Assistant, Start.AddDays(2), 4, partial: true);

        var foreign = Chat(Start, Secret, "other", session: "shared");
        Append(foreign, Role.Assistant, Start, 3);
        _store.SaveRun(Run(foreign, Start, new(18, 19, 20)));

        var result = await _store.AgentStatsAsync("main", First, Last, Token);
        Assert.Equal("main", result.AgentId);
        Assert.Equal(First, result.Start);
        Assert.Equal(Last, result.End);
        Assert.Equal(new AgentStatsTotals(3, 3, 3, 4, 3, 0, 0, 0, 0), result.Totals);
        Assert.Equal(7, result.Totals.TotalMessages);
        Assert.Equal(
        [
            new AgentStatsDay(First, new(2, 2, 1, 1, 2, 0, 0, 0, 0)),
            new AgentStatsDay(new(2032, 2, 29), Empty),
            new AgentStatsDay(Last, new(1, 2, 2, 3, 1, 0, 0, 0, 0))
        ], result.Daily);
        Assert.Equal(
        [
            new AgentChannelStats("console", 1, 2, 2),
            new AgentChannelStats("mobile", 2, 1, 2)
        ], result.Channels);
        Assert.Equal(3, result.Channels[1].TotalMessages);
        var json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain(Secret, json);
        Assert.DoesNotContain(old.Id, json);
        Assert.DoesNotContain("shared", json);
        Assert.DoesNotContain("request-", json);
        var overall = await _store.OverallAgentActivityAsync(First, Last, Token);
        Assert.Equal(
        [
            new AgentActivityDay(First, 1, 5), new AgentActivityDay(First.AddDays(1), 0, 0),
            new AgentActivityDay(Last, 0, 1)
        ], overall);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(overall));
    }

    [Fact]
    public async Task FallbackScrollAndLegacyUsageAreCountedOnceAtTheReportedTime()
    {
        var chat = Chat(Start.AddMonths(-1), archived: true);
        _store.SaveRun(Run(chat, Start) with
        {
            UsageSlices =
            [
                new("primary", "small", "chat", new(100, 5, 25), Start),
                new("fallback", "large", "chat", new(10, 4, 5), Start.AddDays(1)),
                new("background", "summary", "scroll", new(32, 2, 4), Start.AddDays(1).AddMinutes(1)),
                new("primary", "small", "chat", new(3)),
                new("primary", "small", "chat", new(), Start.AddDays(1)),
                new("primary", "small", "chat", new(888, 777, 666), Start.AddDays(3))
            ]
        });
        _store.SaveRun(Run(chat, Start.AddDays(-1)) with
        {
            State = RunState.Failed,
            UsageSlices =
            [
                new("primary", "small", "chat", new(800), Start.AddTicks(-1)),
                new("fallback", "large", "chat", new(9, 3, 2), Start.AddDays(2))
            ]
        });
        _store.SaveRun(Run(chat, Start, new(6, 8, 1)));
        _store.SaveRun(Run(chat, Start.AddDays(1), new(0, 0, 7)));
        _store.SaveRun(Run(chat, Start.AddDays(1)));
        _store.SaveRun(Run(chat, Start.AddDays(3), new(900)));
        _store.SaveRun(Run(Chat(Start, agent: "other"), Start.AddDays(1), new(700)));

        var stats = await _store.AgentStatsAsync("main", First, Last, Token);
        Assert.Equal(new AgentStatsTotals(0, 0, 0, 0, 0, 6, 160, 22, 44), stats.Totals);
        Assert.Equal(182, stats.Totals.TotalTokens);
        Assert.Null(stats.Totals.CacheHitRate);
        Assert.Null(stats.Totals.CacheEligibleInputTokens);
        Assert.Equal(Empty with { ModelCalls = 3, InputTokens = 109, OutputTokens = 13, CachedTokens = 26 }, stats.Daily[0].Totals);
        Assert.Equal(Empty with { ModelCalls = 2, InputTokens = 42, OutputTokens = 6, CachedTokens = 16 }, stats.Daily[1].Totals);
        Assert.Equal(Empty with { ModelCalls = 1, InputTokens = 9, OutputTokens = 3, CachedTokens = 2 }, stats.Daily[2].Totals);
        Assert.Empty(stats.Channels);
        var usage = _store.UsageReport(new("main", From: First, To: Last));
        Assert.Equal(usage.TotalTokens, stats.Totals.TotalTokens);
        Assert.Equal(usage.CachedTokens, stats.Totals.CachedTokens);
        var daily = await _store.OverallAgentActivityAsync(First, Last, Token);
        Assert.Equal([3L, 3L, 1L], daily.Select(row => row.ModelCalls));
    }

    [Fact]
    public async Task CopiedBranchRequestsAreNotNewActionsButEachChatIsActive()
    {
        var chat = Chat(Start);
        Append(chat, Role.User, Start);
        Append(chat, Role.Assistant, Start, 1);
        var result = new ChatMessage(Role.Tool, Secret, ToolCallId: "request-0", ToolName: Secret) { CreatedAt = Start };
        _store.Append(chat.Id, result);
        _store.SaveRun(Run(chat, Start, new(11, 12, 8)));
        var child = _store.Fork(chat.Id, result.Id, Secret);
        _store.Fork(child.Id, result.Id, Secret);
        Append(child, Role.Assistant, Start, 2);

        var stats = await _store.AgentStatsAsync("main", First, First, Token);
        Assert.Equal(3, stats.Totals.ActiveSessions);
        Assert.Equal(3, stats.Totals.UserMessages);
        Assert.Equal(4, stats.Totals.AssistantMessages);
        Assert.Equal(3, stats.Totals.ToolCalls);
        Assert.Equal(1, stats.Totals.ModelCalls);
        Assert.Equal(23, stats.Totals.TotalTokens);
        Assert.Equal(new AgentActivityDay(First, 1, 3), Assert.Single(await _store.OverallAgentActivityAsync(First, First, Token)));
    }

    [Fact]
    public async Task CrossRunTotalsAreWideEvenWhenASingleDayExceedsInt32()
    {
        var chat = Chat(Start);
        for (int i = 0; i < 3; i++)
            _store.SaveRun(Run(chat, Start, new(int.MaxValue, int.MaxValue, int.MaxValue)));
        var stats = await _store.AgentStatsAsync("main", First, First, Token);
        Assert.Equal(3L * int.MaxValue, stats.Totals.InputTokens);
        Assert.Equal(3L * int.MaxValue, stats.Totals.OutputTokens);
        Assert.Equal(3L * int.MaxValue, stats.Totals.CachedTokens);
        Assert.Equal(6L * int.MaxValue, stats.Totals.TotalTokens);
        Assert.Equal(3, stats.Totals.ModelCalls);
        Assert.Equal(stats.Totals, Assert.Single(stats.Daily).Totals);
    }
}
