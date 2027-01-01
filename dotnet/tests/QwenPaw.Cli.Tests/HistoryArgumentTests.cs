using QwenPaw.Scroll;

namespace QwenPaw.Cli.Tests;

public sealed class HistoryArgumentTests
{
    [Fact]
    public void SearchPassesStructuredFiltersAndLiteralOptionNamesUnchanged()
    {
        var (query, json) = HistoryArguments.Parse(["search", "cedar", "--session", "a", "--kind", "tool_result",
            "--limit", "22", "--from", "2026-02-01", "--to", "2026-02-03", "--source-agent", "operator",
            "--cursor", "page", "--json", "--", "OR", "--on", "now"]);
        Assert.True(json);
        Assert.Equal(new RecallQuery("search", Query: "cedar OR --on now", K: 22, Cursor: "page", SessionId: "a",
            AgentId: "operator", Kind: "tool_result", CreatedFrom: "2026-02-01", CreatedTo: "2026-02-03"), query);
    }

    [Fact]
    public void DistinctReadOperationsUseTheModelQueryContract()
    {
        Assert.Equal(new RecallQuery("search", CreatedOn: "2026-02-01"),
            HistoryArguments.Parse(["search", "--on", "2026-02-01"]).Query);
        Assert.Equal(new RecallQuery("recall_tool", ToolCallId: "duplicate", Seq: 2048, SessionId: "project"),
            HistoryArguments.Parse(["tool", "duplicate", "--seq", "2048", "--session", "project"]).Query);
        Assert.Equal(new RecallQuery("expand", 123, 123), HistoryArguments.Parse(["expand", "123"]).Query);
        Assert.Equal(new RecallQuery("expand", 5, 6), HistoryArguments.Parse(["expand", "5", "6"]).Query);
        Assert.Equal(new RecallQuery("sessions", K: 100, AllAgents: true),
            HistoryArguments.Parse(["sessions", "--limit", "100", "--all-agents"]).Query);
        Assert.Equal(new RecallQuery("session", Lo: 10, Hi: 24, SessionId: "project", AgentId: "team", Cursor: "cursor"),
            HistoryArguments.Parse(["session", "project", "--lo", "10", "--hi", "24", "--source-agent", "team",
                "--cursor", "cursor"]).Query);
        Assert.Equal(new RecallQuery("agents", K: 3, AllAgents: true),
            HistoryArguments.Parse(["agents", "--limit", "3", "--all-agents"]).Query);
        Assert.Equal(new RecallQuery("days_between", Start: "2026-03-01", End: "2026-03-02", Inclusive: true),
            HistoryArguments.Parse(["days", "2026-03-01", "2026-03-02", "--inclusive"]).Query);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("search --on 2026-02-01 --from 2026-01-03")]
    [InlineData("search text --limt 1")]
    [InlineData("search text --limit 0")]
    [InlineData("search text --limit 101")]
    [InlineData("sessions --all-agents --source-agent a")]
    [InlineData("sessions --limit 1 --limit 2")]
    [InlineData("sessions --session --all-agents")]
    [InlineData("sessions --json --json")]
    [InlineData("session")]
    [InlineData("session project --session other")]
    [InlineData("session project --lo 2 --hi 1")]
    [InlineData("session project --hi 0")]
    [InlineData("session project extra")]
    [InlineData("session project --limit 10")]
    [InlineData("agents --all-agents --source-agent a")]
    [InlineData("agents --limit 0")]
    [InlineData("agents --lo 123")]
    [InlineData("expand 2 1")]
    [InlineData("expand -1")]
    [InlineData("expand 2 --limit 1")]
    [InlineData("expand 1 --kind model_turn")]
    [InlineData("tool call --seq 0")]
    [InlineData("tool call --seq")]
    [InlineData("tool call --session s --session other")]
    [InlineData("tool call other")]
    [InlineData("days 2001-01-10 2001-02-02 --session unrelated")]
    [InlineData("other")]
    public void UnknownOrConflictingSelectorsAreNeverSilentlyIgnored(string command) =>
        Assert.Throws<ArgumentException>(() => HistoryArguments.Parse(command.Split(' ')));
}
