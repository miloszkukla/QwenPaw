using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    private sealed partial class TranscriptScroll
    {
        private void CheckEvents(Database source, ChatSpec chat)
        {
            // The public projection is authoritative for display. Only use a
            // checkpoint when its supporting projections and journal agree.
            Check(source.Scalar("""
                SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN
                    ('event_log','content_objects','conversation_history','transcript_messages','transcript_blocks')
                """) is 5L &&
                (long)source.Scalar("SELECT count(*) FROM transcript_turns WHERE replaces_turn_id IS NULL")! == _turns.Count &&
                (long)source.Scalar("SELECT count(*) FROM transcript_messages")! == _messages.Count &&
                (long)source.Scalar("SELECT count(*) FROM transcript_blocks")! == _messages.Count);
            var events = source.Query("""
                SELECT event_type, count(*), count(DISTINCT message_id)
                FROM event_log GROUP BY event_type
                """, row => (Name: row.GetString(0), Count: row.GetInt64(1), Distinct: row.GetInt64(2)))
                .ToDictionary(e => e.Name);
            var messages = events["message.committed"];
            Check(messages.Count == _messages.Count && messages.Distinct == _messages.Count &&
                events["session.created"].Count == 1 && events["turn.started"].Count == _turns.Count &&
                events["turn.completed"].Count == _turns.Count && !events.ContainsKey("recall.entries_purged") &&
                !events.ContainsKey("turn.failed") && !events.ContainsKey("turn.cancelled"));
            Check(source.Scalar("""
                SELECT 1 FROM event_log e JOIN transcript_sessions s
                    ON json_extract(e.payload_json,'$.session_id')=s.session_id
                WHERE e.event_type='session.created' AND e.payload_version=1
                    AND json_extract(e.payload_json,'$.storage_id')=s.storage_id
                    AND json_extract(e.payload_json,'$.channel')=s.channel
                    AND json_extract(e.payload_json,'$.user_id') IS s.user_id
                """) != null &&
                (long)source.Scalar("""
                SELECT count(DISTINCT t.turn_id) FROM transcript_turns t
                JOIN event_log e USING(turn_id) WHERE e.event_type='turn.completed' AND e.payload_version=1
                    AND json_extract(e.payload_json,'$.status')='completed' AND t.status='completed'
                """)! == _turns.Count);
            long snapshots = events["runtime.committed"].Count;
            Check(snapshots > 0 && (long)source.Scalar("""
                SELECT count(*) FROM event_log WHERE event_type='runtime.committed' AND payload_version=1
                    AND json_extract(payload_json,'$.generation')=0
                    AND (json_extract(payload_json,'$.reason') IN ('snapshot','state_update','usage_update')
                        OR (json_extract(payload_json,'$.reason')='turn_commit' AND turn_id IN
                            (SELECT turn_id FROM transcript_turns WHERE session_id=$1)))
                """, chat.SessionId)! == snapshots);
            Check((long)source.Scalar("""
                SELECT count(DISTINCT m.message_id) FROM event_log e
                JOIN transcript_messages m USING (turn_id, message_id)
                JOIN transcript_blocks b USING (session_id, message_id)
                JOIN content_objects a ON a.content_hash=json_extract(e.payload_json,'$.envelope_ref')
                JOIN content_objects c ON c.content_hash=json_extract(e.payload_json,'$.block_refs[0]')
                WHERE e.event_type='message.committed' AND e.payload_version=1 AND m.session_id=$1
                    AND json_extract(e.payload_json,'$.role')=m.role AND json_extract(e.payload_json,'$.ordinal')=m.ordinal
                    AND json_array_length(e.payload_json,'$.block_refs')=1 AND b.ordinal=0
                    AND a.codec='message-envelope-v1' AND CAST(a.payload AS TEXT)=m.envelope_json
                    AND c.codec='message-block-v1' AND CAST(c.payload AS TEXT)=b.payload_json
                """, chat.SessionId)! == _messages.Count);
        }

        private List<LegacyScrollRow> MatchHistory(Database source, ChatSpec chat)
        {
            var count = (long)source.Scalar("SELECT count(*) FROM conversation_history")!;
            Check(count is > 1 and <= MaxRows &&
                (long)source.Scalar("SELECT count(*) FROM event_log WHERE event_type='recall.entry_committed'")! == count);
            var result = new List<LegacyScrollRow>((int)count);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Dictionary<string, Display>(StringComparer.Ordinal);
            int next = 0;
            long remaining = MaxBytes;
            // Each recall fact contains the original row, including the block
            // list. Do not mix newer projections with stale committed evidence.
            foreach (var fact in source.Query("""
                SELECT h.seq, CAST(o.payload AS TEXT)
                FROM event_log e
                JOIN content_objects o ON o.content_hash=json_extract(e.payload_json,'$.entry_ref')
                JOIN conversation_history h ON h.seq=json_extract(e.payload_json,'$.source_seq')
                WHERE e.event_type='recall.entry_committed' AND e.payload_version=1
                    AND json_extract(e.payload_json,'$.agent_id')=$1 AND json_extract(e.payload_json,'$.history_session_id')=$2
                    AND o.codec='recall-entry-v1' AND length(o.payload)<=$3 AND h.agent_id=$1 AND h.session_id=$2
                    AND h.agent_id IS json_extract(CAST(o.payload AS TEXT),'$.agent_id')
                    AND h.session_id IS json_extract(CAST(o.payload AS TEXT),'$.session_id')
                    AND h.kind IS json_extract(CAST(o.payload AS TEXT),'$.kind')
                    AND h.role IS json_extract(CAST(o.payload AS TEXT),'$.role')
                    AND h.dedup_key IS json_extract(CAST(o.payload AS TEXT),'$.dedup_key')
                    AND h.content IS json_extract(CAST(o.payload AS TEXT),'$.content')
                    AND h.headline IS json_extract(CAST(o.payload AS TEXT),'$.headline')
                    AND h.name IS json_extract(CAST(o.payload AS TEXT),'$.name')
                    AND h.tool_call_id IS json_extract(CAST(o.payload AS TEXT),'$.tool_call_id')
                    AND h.tool_state IS json_extract(CAST(o.payload AS TEXT),'$.tool_state')
                    AND h.tool_input IS json_extract(CAST(o.payload AS TEXT),'$.tool_input')
                    AND h.metadata IS json_extract(CAST(o.payload AS TEXT),'$.metadata')
                    AND h.blocks IS json_extract(CAST(o.payload AS TEXT),'$.blocks')
                ORDER BY e.seq
                """, r => (Seq: r.GetInt64(0), Json: r.GetString(1)), chat.AgentId, chat.SessionId, MaxBytes))
            {
                remaining -= System.Text.Encoding.UTF8.GetByteCount(fact.Json);
                Check(remaining >= 0 && next < _messages.Count && fact.Seq is > 0 and < long.MaxValue &&
                    (result.Count == 0 || fact.Seq == result[^1].Source + 1));
                using var record = JsonDocument.Parse(fact.Json, Strict);
                var entry = record.RootElement;
                var key = Required(entry, "dedup_key");
                Check(Identifier(key) && keys.Add(key) && Field(entry, "metadata") is null or "{}");
                using var document = JsonDocument.Parse(Required(entry, "blocks"), Strict);
                var blocks = document.RootElement;
                int start = next;
                var original = Match(entry, blocks, key, pending, ref next);
                var span = new HistoryRow[next - start];
                for (int i = start; i < next; i++) span[i - start] = _messages[i].Row;
                result.Add(new(fact.Seq, new(span[^1].Seq, original), new(Field(entry, "headline"), span)));
            }
            Check(next == _messages.Count && result.Count == count && pending.Count == 0);
            return result;
        }

        private ChatMessage Match(JsonElement entry, JsonElement blocks, string key,
            Dictionary<string, Display> pending, ref int next)
        {
            var first = _messages[next];
            var message = first.Row.Message;
            var content = Field(entry, "content");
            var name = Field(entry, "name");
            var callId = Field(entry, "tool_call_id");
            var state = Field(entry, "tool_state");
            var input = Field(entry, "tool_input");
            var kind = Field(entry, "kind");
            var role = Field(entry, "role");
            Check(blocks.GetArrayLength() is > 0 and <= TranscriptToolGroup.MaxCalls + 1);
            if (kind == "tool_result")
            {
                var block = blocks[0];
                Check(pending.Remove(key, out var request) && blocks.GetArrayLength() == 1 && role == "assistant" &&
                    input == null && request.Original == first.Original && request.Turn == first.Turn &&
                    request.Sender == first.Sender && request.Row.Message.ToolCalls is [var prior] && prior.Name == name &&
                    request.Row.Message.TranscriptGroup?.Id == message.TranscriptGroup?.Id &&
                    message.Role == Role.Tool && message.Text == content && state == first.State &&
                    key == callId && key == message.ToolCallId && name == message.ToolName &&
                    Field(block, "type") == "tool_result" && Field(block, "id") == key && Field(block, "name") == name &&
                    Only(block, "type", "id", "name", "state", "output", "metadata", "created_at", "finished_at") &&
                    (!block.TryGetProperty("metadata", out var meta) || meta.GetPropertyCount() == 0) &&
                    Field(block, "state") == state && Field(entry, "headline") == null);
                string output = JsonOrText(block, "output") ?? throw new InvalidDataException();
                Check(TranscriptToolText(output, out bool understood) == content && understood);
                next++;
                return message with { Id = key, TranscriptGroup = null };
            }

            Check(pending.Count == 0 && key == first.Original && state == null && content != null &&
                (role == "user" && kind == "context_msg" && message.Role == Role.User ||
                 role == "assistant" && kind == "model_turn" && message.Role == Role.Assistant));
            int i = 0;
            if (Field(blocks[0], "type") == "text")
            {
                Check(Field(blocks[0], "text") == content && message.ToolCalls == null &&
                    Only(blocks[0], "type", "id", "text", "created_at", "finished_at"));
                next++;
                i++;
            }
            else Check(content == "");
            ToolCall[]? calls = null;
            if (i < blocks.GetArrayLength())
            {
                calls = new ToolCall[blocks.GetArrayLength() - i];
                Check(calls.Length <= TranscriptToolGroup.MaxCalls);
                for (int j = 0; j < calls.Length; j++, i++)
                {
                    Check(next < _messages.Count);
                    var call = _messages[next++];
                    var block = blocks[i];
                    Check(role == "assistant" && first.Turn == call.Turn && first.Sender == call.Sender &&
                        call.Original == key && Only(block, "type", "id", "name", "state", "input", "suggested_rules",
                            "created_at", "finished_at") &&
                        (!block.TryGetProperty("suggested_rules", out var rules) || rules.GetArrayLength() == 0) &&
                        Field(block, "type") == "tool_call" && call.Row.Message is { Text: "", ToolCalls: [var tool] } &&
                        tool.Id == Field(block, "id") && tool.Name == Field(block, "name") &&
                        tool.Arguments == Field(block, "input") && pending.TryAdd(tool.Id, call));
                    calls[j] = call.Row.Message.ToolCalls![0];
                }
                // The scalar columns describe only the last invocation.
                Check(calls[^1].Id == callId && calls[^1].Name == name && calls[^1].Arguments == input);
            }
            else Check(callId == null && name == null && input == null);
            return message with { Id = key, Text = content!, ToolCalls = calls, TranscriptGroup = null };
        }
    }
}
