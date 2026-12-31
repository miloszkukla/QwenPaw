using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using QwenPaw.Core;

namespace QwenPaw.Api;

public sealed partial class PawApi
{
    private sealed record UsageRow(string Date, string AgentId, string ProviderId, string Model, TokenUsage Tokens);

    private void MapUsage(RouteGroupBuilder group)
    {
        group.MapGet("/token-usage/details", (HttpContext context) => Usage(context)
            .GroupBy(row => (row.Date, row.AgentId, row.ProviderId, row.Model))
            .OrderBy(item => item.Key.Date).Select(item => Stats(item, item.Key.Date, item.Key.AgentId, model: true)));
        group.MapGet("/token-usage", (HttpContext context) =>
        {
            var rows = Usage(context);
            long input = rows.Sum(row => (long)row.Tokens.InputTokens);
            long cached = rows.Sum(row => (long)row.Tokens.CachedTokens);
            return new
            {
                total_prompt_tokens = input,
                total_completion_tokens = rows.Sum(row => (long)row.Tokens.OutputTokens),
                total_cache_read_tokens = cached,
                total_cache_write_tokens = 0,
                total_cache_eligible_input_tokens = input,
                cache_observed_calls = rows.Count(row => row.Tokens.CachedTokens > 0),
                cache_hit_rate = input == 0 ? (double?)null : Math.Min(100.0, cached * 100.0 / input),
                total_calls = rows.Count,
                by_date = rows.GroupBy(row => row.Date).ToDictionary(item => item.Key, item => Stats(item)),
                by_model = rows.GroupBy(row => $"{row.ProviderId}:{row.Model}")
                    .ToDictionary(item => item.Key, item => Stats(item, model: true))
            };
        });
    }

    private List<UsageRow> Usage(HttpContext context)
    {
        DateOnly? Day(string field) => Query(context, field) is { } date
            ? DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

        var end = Day("end_date") ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var start = Day("start_date") ?? (end.DayNumber < 30 ? DateOnly.MinValue : end.AddDays(-30));
        if (start > end)
            (start, end) = (end, start);
        var provider = Query(context, "provider");
        var model = Query(context, "model");
        var agents = Scope(context) is null ? _store.Agents() : [Agent(context)];
        var owners = agents.SelectMany(agent => _store.Chats(agent.Id, true)).ToDictionary(c => c.Id, c => c.AgentId);

        var rows = new List<UsageRow>();
        foreach (var run in _store.Runs())
        {
            if (run.Usage is null || !owners.TryGetValue(run.ChatId, out var owner)) continue;
            foreach (var slice in run.UsageSlices ?? [new UsageSlice(run.ProviderId, run.Model, "chat", run.Usage)])
            {
                var date = DateOnly.FromDateTime((slice.RecordedAt ?? run.StartedAt).UtcDateTime);
                if (date < start || date > end || model != null && slice.Model != model ||
                    provider != null && slice.ProviderId != provider) continue;
                rows.Add(new(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), owner,
                    slice.ProviderId, slice.Model, slice.Usage));
            }
        }
        return rows;
    }

    private static object Stats(IEnumerable<UsageRow> rows, string? date = null, string? agent = null,
        bool model = false) => new
        {
            date,
            agent_id = agent,
            provider_id = model ? rows.First().ProviderId : null,
            model = model ? rows.First().Model : null,
            prompt_tokens = rows.Sum(row => (long)row.Tokens.InputTokens),
            completion_tokens = rows.Sum(row => (long)row.Tokens.OutputTokens),
            cache_read_tokens = rows.Sum(row => (long)row.Tokens.CachedTokens),
            cache_write_tokens = 0,
            cache_eligible_input_tokens = rows.Sum(row => (long)row.Tokens.InputTokens),
            cache_observed_calls = rows.Count(row => row.Tokens.CachedTokens > 0),
            call_count = rows.Count()
        };
}
