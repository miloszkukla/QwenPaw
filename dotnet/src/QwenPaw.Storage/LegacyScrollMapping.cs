using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage;

// A transcript may project one model step as separate text and call rows.
// Native.Seq addresses the end of the span. Its message is the original
// Scroll row, used only while verifying the saved index and live suffix.
internal readonly record struct LegacyScrollRow(long Source, HistoryRow Native, TranscriptSpan? Projection = null);
internal sealed record TranscriptSpan(string? Headline, HistoryRow[] Messages);

// Called only for a registered session and its selected history.
// The callback returns setting data for the current transaction. It cannot
// reopen the source, commit the import or publish a partially migrated profile.
internal delegate string? LegacyScrollRestore(ChatSpec chat, string session, JsonElement agent,
    IReadOnlyList<LegacyScrollRow>? rows);

internal sealed class LegacyScrollMapping
{
    private List<LegacyScrollRow>? _rows = [];
    private long _remaining = 16_000_000;

    internal void Add(long seq, long inserted, ChatMessage message, bool identified)
    {
        if (_rows == null) return;
        _remaining -= message.Text.Length + (long)message.Id.Length + (message.ContextTag?.Length ?? 0) +
            (message.ToolName?.Length ?? 0) + (message.ToolCallId?.Length ?? 0);
        if (message.ToolCalls != null)
            foreach (var call in message.ToolCalls)
                _remaining -= call.Id.Length + (long)call.Name.Length + call.Arguments.Length + 64;

        if (!identified || seq <= 0 || seq == long.MaxValue || _rows.Count >= 100_000 || _remaining < 0 ||
            _rows.Count > 0 && (seq <= _rows[^1].Source || inserted <= _rows[^1].Native.Seq))
        {
            _rows = null;
            return;
        }
        _rows.Add(new(seq, new(inserted, message)));
    }

    internal IReadOnlyList<LegacyScrollRow>? Verified(Database source, string session)
    {
        if (_rows is not { Count: > 1 }) return null;
        long lo = _rows[0].Source, hi = _rows[^1].Source;
        // A global number can belong to a different chat. Count its existence
        // without reading its contents. A purged or filtered row cannot be proved.
        if (hi - lo >= 1_000_000 || source.Scalar("""
            SELECT 1 FROM pragma_table_info('conversation_history')
            WHERE name = 'seq' AND upper(type) = 'INTEGER' AND pk = 1
              AND NOT EXISTS (SELECT 1 FROM pragma_table_info('conversation_history') WHERE pk > 1)
            """) == null ||
            (long)source.Scalar("SELECT count(*) FROM conversation_history WHERE session_id = $1", session)! != _rows.Count ||
            (long)source.Scalar("SELECT count(DISTINCT seq) FROM conversation_history WHERE seq BETWEEN $1 AND $2",
                lo, hi)! != hi - lo + 1)
            return null;
        return _rows.AsReadOnly();
    }
}
