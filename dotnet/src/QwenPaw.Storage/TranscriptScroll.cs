using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    // A current transcript owns its runtime and Scroll rows. A similarly named
    // sessions/*.json or history.db can never supply missing evidence here.
    private sealed partial class TranscriptScroll
    {
        private const int MaxRows = 100_000;
        private const int MaxBytes = 16_000_000;
        private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };
        private sealed record Display(string Turn, string Original, string Sender, string? State, HistoryRow Row);
        private readonly List<Display> _messages = [];
        private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
        private readonly HashSet<string> _turns = new(StringComparer.Ordinal);
        private long _remaining = MaxBytes;
        private int _ordinal;
        private bool _valid;
        internal JsonElement Agent { get; private init; }

        private static bool MissingEvidence(Exception ex) =>
            ex is InvalidDataException or InvalidOperationException or JsonException or KeyNotFoundException or
                SqliteException or InvalidCastException or FormatException or ArgumentException or OverflowException;

        private static void Check(bool valid)
        {
            if (!valid) throw new InvalidDataException("Incomplete Scroll transcript evidence.");
        }

        internal static TranscriptScroll? Read(Database source, ChatSpec chat, Dictionary<string, TranscriptRange> ranges)
        {
            try
            {
                if (source.Scalar("SELECT 1 FROM sqlite_schema WHERE name='session_runtime' AND type='table'") == null ||
                    source.Scalar("SELECT 1 FROM session_runtime WHERE session_id=$1", chat.SessionId) == null)
                    return null;
                var json = source.Scalar("""
                    SELECT CASE WHEN typeof(state_json) = 'text' AND length(CAST(state_json AS BLOB)) <= $2
                        THEN state_json END FROM session_runtime WHERE session_id=$1
                    """, chat.SessionId, MaxBytes) as string;
                using var state = JsonDocument.Parse(json ?? "", Strict);
                var root = state.RootElement;
                if (!root.TryGetProperty("agent", out var agent) || !agent.TryGetProperty("scroll", out _))
                    return null;
                Check(source.Scalar("SELECT COUNT(*) FROM session_runtime") is 1L &&
                    source.Scalar("SELECT context_generation FROM session_runtime WHERE session_id=$1", chat.SessionId) is 0L &&
                    ActiveHistorySession(root, agent, chat) == chat.SessionId &&
                    ranges.Values.All(r => !r.Cleared && r.ReplacedFrom == null));
                return new TranscriptScroll { Agent = agent.Clone(), _valid = true };
            }
            catch (Exception ex) when (MissingEvidence(ex))
            {
                // A failed attempt is counted without leaking contents or changing public history.
                return new TranscriptScroll();
            }
        }

        internal void Reject() => _valid = false;

        internal void Add(string turn, long ordinal, string role, string payload, HistoryRow row)
        {
            if (!_valid) return;
            try
            {
                _remaining -= System.Text.Encoding.UTF8.GetByteCount(payload);
                Check(_remaining >= 0 && _messages.Count < MaxRows && _ids.Add(row.Message.Id) &&
                    Identifier(turn) && Identifier(row.Message.Id) &&
                    (_messages.Count == 0 || row.Seq == _messages[^1].Row.Seq + 1));
                if (_messages.Count == 0 || _messages[^1].Turn != turn)
                {
                    Check(_turns.Add(turn));
                    _ordinal = 0;
                }
                Check(ordinal == _ordinal++ && (ordinal == 0 ? role == "user" : role == "assistant"));
                using var document = JsonDocument.Parse(payload, Strict);
                var envelope = document.RootElement;
                var metadata = envelope.GetProperty("metadata");
                var original = Required(metadata, "original_id");
                var sender = Required(metadata, "original_name");
                Check(Identifier(original) && Identifier(sender) &&
                    Field(envelope, "role") == role && Field(envelope, "id") == row.Message.Id &&
                    Field(envelope, "status") == "completed" &&
                    Only(envelope, "role", "id", "status", "type", "content", "metadata") &&
                    Only(metadata, "original_id", "original_name", "timestamp", "finished_at", "metadata") &&
                    (!metadata.TryGetProperty("metadata", out var details) || details.GetPropertyCount() == 0));
                var content = envelope.GetProperty("content");
                Check(content.GetArrayLength() == 1 && !row.Message.IsPartial && row.Message.Attachments == null);
                var block = content[0];
                Check(!block.TryGetProperty("delta", out var delta) || delta.ValueKind == JsonValueKind.False);
                string? state = null;
                switch (Field(envelope, "type"))
                {
                    case "message":
                        Check(Field(block, "type") == "text" && Field(block, "text") == row.Message.Text &&
                            Only(block, "type", "text", "delta", "index", "msg_id", "object", "status"));
                        break;
                    case "plugin_call" or "function_call" or "mcp_tool_call":
                        var data = block.GetProperty("data");
                        Check(role == "assistant" && Field(block, "type") == "data" &&
                            Only(block, "type", "data", "delta", "index", "msg_id", "object", "status") &&
                            Only(data, "call_id", "name", "arguments") && Field(data, "arguments") != null &&
                            row.Message.ToolCalls is [var call] && Identifier(call.Id) && Identifier(call.Name));
                        break;
                    default:
                        Check(TryTranscriptToolOutput(envelope, role, out _, out state, out bool understood) && understood);
                        break;
                }
                _messages.Add(new(turn, original, sender, state, row));
            }
            catch (Exception ex) when (MissingEvidence(ex)) { Reject(); }
        }

        private static bool Identifier(string value) =>
            value.Length <= 512 && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

        private static bool Only(JsonElement value, params string[] fields) =>
            value.EnumerateObject().All(entry => fields.Contains(entry.Name, StringComparer.Ordinal));

        internal IReadOnlyList<LegacyScrollRow>? Verify(Database source, ChatSpec chat)
        {
            if (!_valid || _messages.Count == 0) return null;
            try
            {
                CheckEvents(source, chat);
                return MatchHistory(source, chat);
            }
            catch (Exception ex) when (MissingEvidence(ex)) { return null; }
        }
    }
}
