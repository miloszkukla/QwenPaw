using System.Text.Json;

namespace QwenPaw.Runtime;

public sealed partial class PawRuntime
{
    private sealed class UsageCounts
    {
        internal long Input, Output, Cached;
        internal long Total => checked(Input + Output);

        internal void Add(TokenUsagePoint point)
        {
            checked
            {
                Input += point.InputTokens;
                Output += point.OutputTokens;
                Cached += point.CachedTokens;
            }
        }
    }

    private static bool MatchesUsage(TokenUsageQuery query, DateOnly date, string provider, string model) =>
        date >= query.From && date <= query.To &&
        (query.ProviderId == null || query.ProviderId == provider) &&
        (query.ModelName == null || query.ModelName == model);

    private static string FormatUsage(TokenUsageQuery query, TokenUsageReport report, CancellationToken token)
    {
        if (report.Runs < 0 || (report.Runs == 0) != (report.Points.Count == 0) ||
            report.Points.Count > UsagePointLimit || !UsageLabel(query.TimeZone.Id, 128))
            throw new InvalidDataException();

        var totals = new UsageCounts();
        var models = new Dictionary<(string Provider, string Model), UsageCounts>();
        var dates = new Dictionary<DateOnly, UsageCounts>();
        foreach (var point in report.Points)
        {
            token.ThrowIfCancellationRequested();
            if (point.InputTokens < 0 || point.OutputTokens < 0 || point.CachedTokens < 0 ||
                !UsageLabel(point.ProviderId, UsageProviderLimit) || !UsageLabel(point.ModelName, UsageModelLimit) ||
                !MatchesUsage(query, point.Date, point.ProviderId, point.ModelName))
                throw new InvalidDataException();

            var key = (point.ProviderId, point.ModelName);
            if (!models.TryGetValue(key, out var model))
            {
                if (models.Count >= 4096) throw new InvalidDataException();
                models.Add(key, model = new());
            }
            if (!dates.TryGetValue(point.Date, out var day)) dates.Add(point.Date, day = new());
            totals.Add(point);
            model.Add(point);
            day.Add(point);
        }

        // A run can span dates, providers and purposes. Only the host knows the distinct
        // count across those groups. Cached reads are already represented in input.
        var byModel = models.OrderByDescending(g => g.Value.Total)
            .ThenBy(g => g.Key.Provider, StringComparer.Ordinal).ThenBy(g => g.Key.Model, StringComparer.Ordinal)
            .Take(8).Select(g => new
            {
                provider_id = g.Key.Provider, model_name = g.Key.Model,
                input = g.Value.Input, output = g.Value.Output, cached = g.Value.Cached, total = g.Value.Total
            }).ToArray();
        var byDate = dates.OrderBy(g => g.Key).TakeLast(7).Select(g => new
        {
            date = g.Key, input = g.Value.Input, output = g.Value.Output, cached = g.Value.Cached, total = g.Value.Total
        }).ToArray();
        token.ThrowIfCancellationRequested();
        return JsonSerializer.Serialize(new
        {
            input = totals.Input, output = totals.Output, cached = totals.Cached, total = totals.Total,
            runs = report.Runs, scope = query.ChatId == null ? "agent" : "chat",
            from = query.From, to = query.To, timezone = query.TimeZone.Id,
            by_model = byModel, omitted_models = models.Count - byModel.Length,
            by_date = byDate, omitted_dates = dates.Count - byDate.Length
        });
    }
}
