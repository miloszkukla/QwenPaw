using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace QwenPaw.Api;

public sealed partial class PawApi
{
    private void MapAgentStats(RouteGroupBuilder group)
    {
        group.MapGet("/agent-stats", async (HttpContext context) =>
        {
            var (start, end) = StatsRange(context);
            var report = await _store.AgentStatsAsync(Agent(context).Id, start, end, context.RequestAborted);
            var totals = report.Totals;
            return new
            {
                start_date = start, end_date = end,
                total_active_sessions = totals.ActiveSessions,
                totals.TotalMessages,
                total_user_messages = totals.UserMessages,
                total_assistant_messages = totals.AssistantMessages,
                total_prompt_tokens = totals.InputTokens,
                total_completion_tokens = totals.OutputTokens,
                total_llm_calls = totals.ModelCalls,
                total_tool_calls = totals.ToolCalls,
                agent_prompt_tokens = totals.InputTokens,
                agent_completion_tokens = totals.OutputTokens,
                agent_llm_calls = totals.ModelCalls,
                agent_cache_read_tokens = totals.CachedTokens,
                agent_cache_eligible_input_tokens = totals.CacheEligibleInputTokens,
                agent_cache_hit_rate = totals.CacheHitRate,
                channel_stats = report.Channels,
                by_date = report.Daily.Select(item => new
                {
                    item.Date, item.Totals.Chats, item.Totals.ActiveSessions, item.Totals.UserMessages,
                    item.Totals.AssistantMessages, item.Totals.TotalMessages,
                    prompt_tokens = item.Totals.InputTokens,
                    completion_tokens = item.Totals.OutputTokens,
                    llm_calls = item.Totals.ModelCalls,
                    item.Totals.ToolCalls,
                    agent_prompt_tokens = item.Totals.InputTokens,
                    agent_completion_tokens = item.Totals.OutputTokens,
                    agent_llm_calls = item.Totals.ModelCalls,
                    agent_cache_read_tokens = item.Totals.CachedTokens
                })
            };
        });
        group.MapGet("/agent-stats/llm-tool-trend", async (HttpContext context) =>
        {
            if (Scope(context) != null)
                throw new Fault(400, "The profile-wide trend cannot be combined with an agent selection.");
            var (start, end) = StatsRange(context);
            var days = await _store.OverallAgentActivityAsync(start, end, context.RequestAborted);
            return days.Select(day => new { day.Date, agent_llm_calls = day.ModelCalls, day.ToolCalls });
        });
    }

    private static (DateOnly Start, DateOnly End) StatsRange(HttpContext context)
    {
        DateOnly? Day(string field) => Query(context, field) is { } date
            ? DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

        var end = Day("end_date") ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var start = Day("start_date") ?? (end.DayNumber < 30 ? DateOnly.MinValue : end.AddDays(-30));
        return start > end ? (end, start) : (start, end);
    }
}
