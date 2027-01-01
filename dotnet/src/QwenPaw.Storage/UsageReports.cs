namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    // One row per slice. The outer join supplies exactly one legacy row when no breakdown exists.
    private const string UsagePoints = """
        WITH entries AS (
            SELECT r.rowid AS run_key, r.started, coalesce(part.value, r.payload) AS item
            FROM runs r JOIN chats c ON c.id = r.chat_id
            LEFT JOIN json_each(r.payload, '$.UsageSlices') part
            WHERE ($1 IS NULL OR c.agent_id = $1) AND ($2 IS NULL OR r.chat_id = $2)
        ), points AS (
            SELECT run_key, json_extract(item, '$.ProviderId') AS provider, json_extract(item, '$.Model') AS model,
                coalesce(json_extract(item, '$.Purpose'), 'chat') AS purpose,
                coalesce(json_extract(item, '$.RecordedAt'), started) AS recorded,
                coalesce(json_extract(item, '$.Usage.InputTokens'), 0) AS input_tokens,
                coalesce(json_extract(item, '$.Usage.OutputTokens'), 0) AS output_tokens,
                coalesce(json_extract(item, '$.Usage.CachedTokens'), 0) AS cached_tokens
            FROM entries
        )

        """;

    private readonly record struct UsagePoint(long Key, string Provider, string Model, string Purpose,
        DateTimeOffset At, long Input, long Output, long Cached);

    private sealed class Counters
    {
        private long? _previous;
        internal long Runs { get; private set; }
        internal long Input { get; private set; }
        internal long Output { get; private set; }
        internal long Cached { get; private set; }

        internal void Add(UsagePoint point)
        {
            // Ordered by the unique run row, so distinct counts need no retained set of run IDs.
            if (_previous != point.Key) Runs++;
            _previous = point.Key;
            checked
            {
                Input += point.Input;
                Output += point.Output;
                Cached += point.Cached;
            }
        }
    }

    private static void Accumulate<TKey>(Dictionary<TKey, Counters> groups, TKey key, UsagePoint point)
        where TKey : notnull
    {
        if (!groups.TryGetValue(key, out var bucket)) groups.Add(key, bucket = new());
        bucket.Add(point);
    }

    public UsageReport UsageReport(UsageFilter? filter = null) =>
        Read(db => ReadUsage(db, filter, default));

    public Task<UsageReport> UsageReportAsync(UsageFilter? filter = null, CancellationToken token = default) =>
        ReadMessageSnapshot(db => ReadUsage(db, filter, token), token);

    private static UsageReport ReadUsage(Database db, UsageFilter? filter, CancellationToken token)
    {
        filter ??= new();
        if (filter.From > filter.To) throw new ArgumentException("The start date follows the end date.", nameof(filter));
        var zone = filter.TimeZone ?? TimeZoneInfo.Utc;
        var totals = new Counters();
        var rows = new Dictionary<(string Provider, string Model, string Purpose), Counters>();
        var dates = new Dictionary<(DateOnly Day, string Provider, string Model, string Purpose), Counters>();
        var points = db.Query(UsagePoints + """
            SELECT run_key, provider, model, purpose, recorded, input_tokens, output_tokens, cached_tokens
            FROM points
            WHERE ($3 IS NULL OR provider = $3) AND ($4 IS NULL OR model = $4) AND ($5 IS NULL OR purpose = $5)
            ORDER BY run_key
            """, r => new UsagePoint(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
            r.GetDateTimeOffset(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7)),
            filter.AgentId, filter.ChatId, filter.ProviderId, filter.Model, filter.Purpose);

        foreach (var point in points)
        {
            token.ThrowIfCancellationRequested();
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(point.At, zone).DateTime);
            if (day < filter.From || day > filter.To) continue;
            totals.Add(point);
            Accumulate(rows, (point.Provider, point.Model, point.Purpose), point);
            Accumulate(dates, (day, point.Provider, point.Model, point.Purpose), point);
        }

        var groups = rows.OrderBy(r => r.Key.Provider, StringComparer.Ordinal)
            .ThenBy(r => r.Key.Model, StringComparer.Ordinal).ThenBy(r => r.Key.Purpose, StringComparer.Ordinal)
            .Select(r => new UsageRow(r.Key.Provider, r.Key.Model, r.Key.Purpose,
                r.Value.Runs, r.Value.Input, r.Value.Output, r.Value.Cached)).ToArray();
        var daily = dates.OrderBy(r => r.Key.Day).ThenBy(r => r.Key.Provider, StringComparer.Ordinal)
            .ThenBy(r => r.Key.Model, StringComparer.Ordinal).ThenBy(r => r.Key.Purpose, StringComparer.Ordinal)
            .Select(r => new DailyUsageRow(r.Key.Day, r.Key.Provider, r.Key.Model, r.Key.Purpose,
                r.Value.Runs, r.Value.Input, r.Value.Output, r.Value.Cached)).ToArray();
        return new UsageReport(groups, daily, totals.Runs, totals.Input, totals.Output, totals.Cached);
    }
}
