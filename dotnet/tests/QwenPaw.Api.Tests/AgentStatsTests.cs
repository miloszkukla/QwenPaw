using System.Net;
using QwenPaw.Core;

namespace QwenPaw.Api.Tests;

public sealed class AgentStatsTests
{
    [Fact]
    public async Task AgentStatsUseOneAgentAndTheCombinedTrendMustBeExplicit()
    {
        await using var host = await RunningApi.Open();
        var stamp = new DateTimeOffset(2025, 6, 9, 23, 58, 0, TimeSpan.Zero);
        foreach (string agent in new[] { "default", "other" })
        {
            var chat = ChatSpec.Create(agent, "Private title", channel: agent == "default" ? "console" : "private-channel");
            host.Store.SaveChat(chat);
            host.Store.Append(chat.Id, new ChatMessage(Role.User, "Private question") { CreatedAt = stamp });
            host.Store.Append(chat.Id, new ChatMessage(Role.Assistant, "", [new("entry", "add_entry", "{}")]) { CreatedAt = stamp });
            host.Store.Append(chat.Id, new ChatMessage(Role.Tool, "Private result", ToolCallId: "entry") { CreatedAt = stamp });
            host.Store.SaveRun(new RunInfo("usage-" + agent, chat.Id, "test", "tiny", RunState.Completed, stamp,
                stamp.AddSeconds(1), new(12, 4, 3)));
        }

        const string dates = "?start_date=2025-06-09&end_date=2025-06-10";
        var stats = await host.Get("agent-stats" + dates);
        Assert.Equal(1, stats.GetProperty("total_active_sessions").GetInt32());
        Assert.Equal(2, stats.GetProperty("total_messages").GetInt32());
        Assert.Equal(12, stats.GetProperty("total_prompt_tokens").GetInt32());
        Assert.Equal(4, stats.GetProperty("total_completion_tokens").GetInt32());
        Assert.Equal(3, stats.GetProperty("agent_cache_read_tokens").GetInt32());
        Assert.Equal(1, stats.GetProperty("total_tool_calls").GetInt32());
        Assert.Equal(1, stats.GetProperty("total_llm_calls").GetInt32());
        Assert.Equal("console", Assert.Single(stats.GetProperty("channel_stats").EnumerateArray()).GetProperty("channel").GetString());
        var days = stats.GetProperty("by_date");
        Assert.Equal(2, days.GetArrayLength());
        Assert.Equal(0, days[1].GetProperty("total_messages").GetInt32());
        Assert.DoesNotContain("private", stats.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var other = await host.Get("agents/other/agent-stats" + dates);
        Assert.Contains("private-channel", other.GetRawText());
        var trend = await host.Get("agent-stats/llm-tool-trend" + dates);
        Assert.Equal(2, trend[0].GetProperty("agent_llm_calls").GetInt32());
        Assert.Equal(2, trend[0].GetProperty("tool_calls").GetInt32());
        Assert.Equal(0, trend[1].GetProperty("tool_calls").GetInt32());
        Assert.DoesNotContain("private", trend.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("agent-stats?start_date=2024-01-01&end_date=2024-12-31")]
    [InlineData("agent-stats?end_date=2025-13-02")]
    [InlineData("agent-stats?start_date=2025-02-01&start_date=2025-02-02")]
    [InlineData("agent-stats/llm-tool-trend?agent_id=default")]
    [InlineData("agents/default/agent-stats/llm-tool-trend")]
    public async Task RejectsInvalidAgentStatsFilters(string request)
    {
        await using var host = await RunningApi.Open();
        using var response = await host.Http.GetAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
