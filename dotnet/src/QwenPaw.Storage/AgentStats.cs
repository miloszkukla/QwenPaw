using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    public const int AgentStatsMaxDays = 365;

    /// <summary>One agent's activity, including archived chats, for an inclusive range of UTC dates.</summary>
    public Task<AgentStatsSummary> AgentStatsAsync(string agentId, DateOnly start, DateOnly end,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        int length = StatsLength(start, end);
        return ReadMessageSnapshot((db, connection) =>
        {
            var channels = new Dictionary<string, StatsBucket>(StringComparer.Ordinal);
            var counts = GatherStats(db, connection, agentId, start, length, channels, token);
            var daily = counts.Select((day, i) => new AgentStatsDay(start.AddDays(i), day.Freeze())).ToArray();
            var rows = channels.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c =>
                new AgentChannelStats(c.Key, c.Value.Sessions, c.Value.Users, c.Value.Assistants)).ToArray();
            // The same chat may have activity on multiple days. Count it once through its channel.
            var totals = new AgentStatsTotals(counts.Sum(d => d.Chats), rows.Sum(c => c.SessionCount),
                counts.Sum(d => d.Users), counts.Sum(d => d.Assistants), counts.Sum(d => d.Tools),
                counts.Sum(d => d.Calls), counts.Sum(d => d.Input), counts.Sum(d => d.Output), counts.Sum(d => d.Cached));
            return new AgentStatsSummary(agentId, start, end, totals, daily, rows);
        }, token);
    }

    /// <summary>Explicit owner-only query across agents. The host must authorize the caller.</summary>
    public Task<IReadOnlyList<AgentActivityDay>> OverallAgentActivityAsync(DateOnly start, DateOnly end,
        CancellationToken token = default)
    {
        int length = StatsLength(start, end);
        return ReadMessageSnapshot<IReadOnlyList<AgentActivityDay>>((db, connection) =>
        {
            var counts = GatherStats(db, connection, null, start, length, null, token);
            return counts.Select((day, i) => new AgentActivityDay(start.AddDays(i), day.Calls, day.Tools)).ToArray();
        }, token);
    }

    private static int StatsLength(DateOnly start, DateOnly end)
    {
        int length = end.DayNumber - start.DayNumber + 1;
        if (length is < 1 or > AgentStatsMaxDays)
            throw new ArgumentOutOfRangeException(nameof(end), "Choose an inclusive range of 1 to 365 UTC days.");
        return length;
    }

    private sealed class StatsBucket
    {
        internal long Chats, Sessions, Users, Assistants, Calls, Tools, Input, Output, Cached;

        internal AgentStatsTotals Freeze() => new(Chats, Sessions, Users, Assistants, Tools, Calls, Input, Output, Cached);
    }

    private readonly record struct StatsChat(string Id, string? Parent, string Channel, DateOnly? Created);

    private static StatsBucket[] GatherStats(Database db, SqliteConnection connection, string? agentId,
        DateOnly start, int length, Dictionary<string, StatsBucket>? channels, CancellationToken token)
    {
        const string metadata = """
            CASE WHEN octet_length(c.channel) <= 512 AND length(c.channel) BETWEEN 1 AND 128 THEN c.channel END,
            substr(json_extract(c.payload, '$.CreatedAt'), 1, 41)
            """;
        var chats = db.Query($"""
            SELECT c.id, parent.id, {(agentId == null ? "NULL, NULL" : metadata)}
            FROM chats c LEFT JOIN chats parent ON parent.id = json_extract(c.payload, '$.ParentChatId')
                AND parent.agent_id = c.agent_id AND parent.id <> c.id
            {(agentId == null ? "" : "WHERE c.agent_id = $1")}
            """, r => new StatsChat(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1),
                r.IsDBNull(2) ? "unknown" : r.GetString(2),
                r.IsDBNull(3) ? null : AgentStatsDate.Parse(r.GetString(3))), agentId == null ? [] : [agentId]);
        var days = new StatsBucket[length];
        for (int i = 0; i < days.Length; i++) days[i] = new();
        var active = new bool[length];
        using var reader = new AgentStatsMessageReader();
        foreach (var chat in chats)
        {
            token.ThrowIfCancellationRequested();
            if (chat.Created is { } created && (uint)(created.DayNumber - start.DayNumber) < length)
                days[created.DayNumber - start.DayNumber].Chats++;

            Array.Clear(active);
            StatsBucket? channel = null;
            // Keep the large column out of the SQLite result. Even json_extract(payload, ...)
            // would require a full copy of each attachment before projecting its metadata.
            foreach (var row in db.Query("""
                SELECT m.seq, CASE WHEN $2 IS NULL OR m.run_id IS NOT NULL THEN 0 ELSE EXISTS (
                    SELECT 1 FROM messages original WHERE original.chat_id = $2 AND original.message_id = m.message_id
                ) END
                FROM messages m WHERE m.chat_id = $1
                """, r => (Seq: r.GetInt64(0), Inherited: r.GetBoolean(1)), chat.Id, chat.Parent))
            {
                token.ThrowIfCancellationRequested();
                using var payload = new SqliteBlob(connection, "messages", "payload", row.Seq, readOnly: true);
                if (reader.Read(payload, token) is not { } message) continue;
                int index = message.Date.DayNumber - start.DayNumber;
                if ((uint)index >= length) continue;
                var day = days[index];
                if (!row.Inherited) day.Tools = checked(day.Tools + message.Requests);
                if (channels == null) continue;
                if (!active[index])
                {
                    active[index] = true;
                    day.Sessions++;
                }
                if (channel == null)
                {
                    string key = string.IsNullOrWhiteSpace(chat.Channel) || chat.Channel.Any(char.IsControl)
                        ? "unknown" : chat.Channel;
                    if (!channels.TryGetValue(key, out channel)) channels.Add(key, channel = new());
                    channel.Sessions++;
                }
                if (message.Role == Role.User)
                {
                    day.Users++;
                    channel.Users++;
                }
                else if (message.Role == Role.Assistant)
                {
                    day.Assistants++;
                    channel.Assistants++;
                }
            }

            foreach (var point in db.Query(StatsUsage, ReadStatsUsage, chat.Id))
            {
                token.ThrowIfCancellationRequested();
                if (point.Date is not { } date) continue;
                int index = date.DayNumber - start.DayNumber;
                if ((uint)index >= length) continue;
                var day = days[index];
                checked
                {
                    if (point.Input > 0 || point.Output > 0) day.Calls++;
                    day.Input += point.Input;
                    day.Output += point.Output;
                    day.Cached += point.Cached;
                }
            }
        }
        return days;
    }

    // One row per attributed slice, or a single aggregate for a legacy run. Ignore malformed
    // slice members without falling through to the run total and counting valid slices twice.
    private const string StatsUsage = """
        WITH points AS (
            SELECT r.started, CASE WHEN part.type = 'object' THEN part.value
                WHEN part.id IS NULL THEN r.payload END AS item
            FROM runs r LEFT JOIN json_each(CASE WHEN json_type(r.payload, '$.UsageSlices') = 'array'
                THEN json_extract(r.payload, '$.UsageSlices') ELSE '[]' END) part
            WHERE r.chat_id = $1
        )
        SELECT substr(coalesce(json_extract(item, '$.RecordedAt'), started), 1, 41),
            CASE WHEN json_type(item, '$.Usage.InputTokens') = 'integer' THEN json_extract(item, '$.Usage.InputTokens') END,
            CASE WHEN json_type(item, '$.Usage.OutputTokens') = 'integer' THEN json_extract(item, '$.Usage.OutputTokens') END,
            CASE WHEN json_type(item, '$.Usage.CachedTokens') = 'integer' THEN json_extract(item, '$.Usage.CachedTokens') END
        FROM points WHERE json_type(item, '$.Usage') = 'object'
        """;

    private readonly record struct StatsUsagePoint(DateOnly? Date, long Input, long Output, long Cached);

    private static StatsUsagePoint ReadStatsUsage(SqliteDataReader row)
    {
        // TokenUsage uses nonnegative Int32 counters. Accumulate in Int64 across runs.
        long Counter(int field) => row.GetValue(field) is long value && value is >= 0 and <= int.MaxValue ? value : 0;
        return new(row.IsDBNull(0) ? null : AgentStatsDate.Parse(row.GetString(0)), Counter(1), Counter(2), Counter(3));
    }
}
