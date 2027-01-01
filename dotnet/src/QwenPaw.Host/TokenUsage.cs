using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    private async Task<TokenUsageReport> QueryTokenUsageAsync(TokenUsageQuery query, CancellationToken token)
    {
        var report = await Store.UsageReportAsync(new(query.AgentId, query.ChatId, query.From, query.To,
            query.ProviderId, query.ModelName, TimeZone: query.TimeZone), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new(report.Runs, report.Daily.Select(d => new TokenUsagePoint(d.Date, d.ProviderId, d.Model,
            d.InputTokens, d.OutputTokens, d.CachedTokens)).ToArray());
    }
}
