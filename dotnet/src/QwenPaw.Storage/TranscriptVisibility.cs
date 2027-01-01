namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    private readonly record struct TranscriptRange(bool Cleared, long? ReplacedFrom)
    {
        internal bool Hidden => Cleared || ReplacedFrom == 0;
    }

    private static Dictionary<string, TranscriptRange> TranscriptRanges(Database source, string session)
    {
        var ranges = new Dictionary<string, TranscriptRange>(StringComparer.Ordinal);
        bool hasEvents = HasTable("event_log");
        bool replacements = HasColumn("transcript_turns", "replaces_turn_id");
        var replacedId = replacements ? "replaces_turn_id" : "NULL";
        var turns = source.Query($"""
            SELECT turn_id, turn_seq, status, {replacedId}
            FROM transcript_turns WHERE session_id = $1 ORDER BY turn_seq
            """, r => (Id: r.GetString(0), Seq: r.GetInt64(1), State: r.GetString(2),
            Replaces: r.IsDBNull(3) ? null : r.GetString(3)), session).ToList();
        if (turns.Count == 0) return ranges;

        // A recovered turn can have several starts. Event sequence and turn_seq are
        // different clocks. Only old projections with no log use turn order throughout.
        var starts = hasEvents ? source.Query("""
            SELECT turn_id, MAX(seq) FROM event_log WHERE event_type = 'turn.started' GROUP BY turn_id
            """, r => (Id: r.GetString(0), Seq: r.GetInt64(1))).ToDictionary(t => t.Id, t => t.Seq) :
            turns.ToDictionary(t => t.Id, t => t.Seq);
        if (turns.Any(t => !starts.ContainsKey(t.Id)))
            throw new InvalidDataException("The transcript event log is missing a turn start.");

        long cutoff = hasEvents ? (long?)source.Scalar("""
            SELECT MAX(seq) FROM event_log WHERE event_type = 'runtime.committed'
                AND json_extract(payload_json, '$.reason') = 'clear'
            """) ?? 0 : 0;
        // Some historical copies preserved the completed reset reply but no clear event.
        var envelope = HasColumn("transcript_messages", "envelope_json") ? "envelope_json" : "payload_json";
        foreach (var id in source.Query($"""
            SELECT DISTINCT m.turn_id FROM transcript_messages m JOIN transcript_turns t USING(session_id, turn_id)
            WHERE m.session_id = $1 AND m.role = 'assistant' AND m.superseded_at IS NULL
                AND t.status = 'completed' AND json_type(m.{envelope}, '$.metadata.context_reset') = 'true'
            """, r => r.GetString(0), session))
            cutoff = Math.Max(cutoff, starts[id]);
        if (cutoff == 0 && HasTable("session_runtime") &&
            source.Scalar("SELECT context_generation FROM session_runtime WHERE session_id = $1", session) is long generation &&
            generation > 0)
            throw new InvalidDataException("The transcript records a context reset without its boundary.");

        foreach (var turn in turns)
        {
            if (turn.Replaces != null && !ranges.ContainsKey(turn.Replaces))
                throw new InvalidDataException("The transcript replacement has no matching earlier turn.");
            bool failedReplacement = turn.Replaces != null && turn.State is "failed" or "cancelled";
            ranges.Add(turn.Id, new(cutoff > 0 && starts[turn.Id] <= cutoff, failedReplacement ? 0 : null));
            // Without a log, only the projection's per-message superseded_at is available.
            if (!hasEvents || turn.Replaces is not { } target || failedReplacement) continue;
            var previous = ranges[target];
            // The first start, not a later recovery, carries the replacement boundary.
            var value = source.Scalar("""
                SELECT json_extract(payload_json, '$.replaces_from_ordinal') FROM event_log
                WHERE idempotency_key = $1 AND event_type = 'turn.started' AND turn_id = $2
                """, "turn:" + turn.Id + ":started", turn.Id);
            if (value is not (null or long and >= 0))
                throw new InvalidDataException("Invalid transcript replacement boundary.");
            long from = (long?)value ?? 0;
            ranges[target] = previous with { ReplacedFrom = Math.Min(previous.ReplacedFrom ?? long.MaxValue, from) };
        }
        return ranges;

        bool HasTable(string table) => source.Scalar("SELECT type FROM sqlite_schema WHERE name = $1", table) switch
        {
            null => false,
            "table" => true,
            _ => throw new InvalidDataException("Invalid transcript table.")
        };

        bool HasColumn(string table, string name) =>
            source.Scalar("SELECT 1 FROM pragma_table_info($1) WHERE name = $2", table, name) != null;
    }
}
