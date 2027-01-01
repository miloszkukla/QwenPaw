using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace QwenPaw.Portability.Tests;

public sealed partial class LegacyScrollResumeTests
{
    private const string Transcript = "transcripts/pages.db";
    private const string Lookup = "Checking the paper.";
    private const string Receipt = "Archive receipt\r\nNORTH-624\r\n用紙";
    private const string Call = "paper-2027";
    private const string Time = "2026-03-04T11:00:00Z";

    private static object[] CurrentBlocks(Entry row) =>
        [new { type = "text", text = row.Text, id = row.Id + "-block", created_at = Time, finished_at = (string?)null }];

    // Match the current conversation projections. A single assistant message
    // produces separate display envelopes for its text, call and result.
    private void CurrentProfile(string? variation = null, bool turnCommit = false)
    {
        var state = Profile();
        // Keep a plausible older checkpoint and database with the same identity.
        // Neither one may replace evidence missing from the current transcript.
        Sql("history.db", """
            UPDATE conversation_history SET content=$1, blocks=json_set(blocks,'$[0].text',$1) WHERE seq=2
            """, Secret);
        Put("chats.json", """
            {"version":1,"chats":[
              {"id":"before","storage_id":"before","session_id":"offset","channel":"console","user_id":"local"},
              {"id":"work","storage_id":"pages","session_id":"reading","name":"Notes",
               "channel":"console","user_id":"local","source":"chat"}]}
            """);
        Put("sessions/console/local_offset.json", """
            {"agent":{"state":{"context":[
              {"id":"other-1","role":"user","content":"Another chat"},
              {"id":"other-2","role":"assistant","content":"Unrelated answer"}]}}}
            """);

        state.Remove("_context_generation");
        var agent = state["agent"]!;
        var scroll = agent["scroll"]!;
        agent["state"]!["context"]![1]!["content"] = JsonSerializer.SerializeToNode(CurrentBlocks(Entries[4]));
        agent["state"]!["context"]![2]!["content"] = JsonSerializer.SerializeToNode(CurrentBlocks(Entries[5]));
        var block = scroll["index"]!["tiers"]![0]![0]!;
        block["seq_lo"] = 1;
        block["lines"]![0]![0] = 4;
        block["lines"]![0]![1] = 4;
        var summary = scroll["continuation_summary"]!;
        summary["covered_seq"]![0] = 1;
        foreach (var section in new[] { "current_state", "constraints", "decisions", "open_work" })
            summary[section]![0]!["sources"]![0]!["lo"] = 1;
        agent["state"]!["context"]![0]!["content"]![0]!["text"] = Banner
            .Replace("2–6", "1–6", StringComparison.Ordinal).Replace("seq 3 ", "seq 4 ", StringComparison.Ordinal);

        Sql(Transcript, """
            PRAGMA application_id = 0x51504345;
            PRAGMA user_version = 1;
            CREATE TABLE transcript_sessions(session_id TEXT PRIMARY KEY, storage_id TEXT, user_id TEXT,
                channel TEXT, next_turn_seq INTEGER);
            INSERT INTO transcript_sessions VALUES ('reading','pages','local','console',4);
            CREATE TABLE transcript_turns(session_id TEXT, turn_seq INTEGER, turn_id TEXT, status TEXT, error_json TEXT,
                replaces_turn_id TEXT, created_at TEXT, finished_at TEXT, PRIMARY KEY(session_id,turn_seq));
            CREATE TABLE transcript_messages(session_id TEXT, turn_id TEXT, message_id TEXT, ordinal INTEGER, role TEXT,
                envelope_json TEXT, client_message_id TEXT, superseded_at TEXT, created_at TEXT, finished_at TEXT,
                PRIMARY KEY(session_id,message_id), UNIQUE(session_id,turn_id,ordinal));
            CREATE TABLE transcript_blocks(session_id TEXT, message_id TEXT, block_id TEXT, ordinal INTEGER,
                kind TEXT, content_hash TEXT, payload_json TEXT, byte_length INTEGER, version INTEGER,
                PRIMARY KEY(session_id,block_id));
            CREATE VIEW transcript_message_payloads AS
                SELECT m.*, json_set(m.envelope_json,'$.content',json((
                    SELECT json_group_array(json(payload_json)) FROM (
                        SELECT b.payload_json FROM transcript_blocks b
                        WHERE b.session_id=m.session_id AND b.message_id=m.message_id ORDER BY b.ordinal
                    )))) AS payload_json FROM transcript_messages m;
            CREATE TABLE projection_turn_usage(session_id TEXT, turn_id TEXT, usage_json TEXT, event_seq INTEGER);
            CREATE TABLE session_runtime(session_id TEXT PRIMARY KEY, context_generation INTEGER NOT NULL,
                state_json TEXT NOT NULL, current_usage_json TEXT, updated_at TEXT);
            CREATE TABLE conversation_history(
                seq INTEGER PRIMARY KEY AUTOINCREMENT, session_id TEXT NOT NULL, agent_id TEXT, kind TEXT NOT NULL,
                role TEXT, name TEXT, content TEXT, tool_call_id TEXT, tool_input TEXT, tool_state TEXT, headline TEXT,
                blocks TEXT, metadata TEXT, created_at TEXT, dedup_key TEXT, UNIQUE(session_id,dedup_key));
            CREATE TABLE event_log(seq INTEGER PRIMARY KEY AUTOINCREMENT, event_id TEXT UNIQUE, event_type TEXT,
                payload_version INTEGER, turn_id TEXT, message_id TEXT, block_id TEXT, payload_json TEXT,
                payload_hash TEXT, idempotency_key TEXT UNIQUE, recorded_at TEXT);
            CREATE TABLE content_objects(content_hash TEXT PRIMARY KEY, codec TEXT, payload BLOB, byte_length INTEGER);
            INSERT INTO session_runtime VALUES('reading',0,$1,NULL,$2);
            """, state.ToJsonString(), Time);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Source, Transcript), Pooling = false
        }.ToString());
        db.Open();
        using var transaction = db.BeginTransaction();
        void Insert(string sql, params object?[] values)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + (i + 1), values[i] ?? DBNull.Value);
            command.ExecuteNonQuery();
        }

        static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

        string Store(string codec, string json)
        {
            string key = Hash(codec + "\0" + json);
            var bytes = Encoding.UTF8.GetBytes(json);
            Insert("INSERT INTO content_objects VALUES($1,$2,$3,$4)", key, codec, bytes, bytes.Length);
            return key;
        }

        int nextEvent = 1;
        void Event(string type, string key, object payload, string? turn = null, string? message = null)
        {
            var envelope = new
            {
                block_id = (string?)null, event_type = type, message_id = message, payload, payload_version = 1, turn_id = turn
            };
            Insert("INSERT INTO event_log VALUES($1,$2,$3,1,$4,$5,NULL,$6,$7,$8,$9)",
                nextEvent++, "event-" + key, type, turn, message, JsonSerializer.Serialize(payload),
                Hash(JsonSerializer.Serialize(envelope)), key, Time);
        }

        Event("session.created", "session:created",
            new { channel = "console", session_id = "reading", storage_id = "pages", user_id = "local" });
        nextEvent++; // Leave room for the generation boundary case before the first turn.
        int nextMessage = 1, ordinal = 0;
        string turn = "";
        void Start(int number, string id)
        {
            turn = id;
            ordinal = 0;
            Insert("INSERT INTO transcript_turns VALUES('reading',$1,$2,'completed',NULL,NULL,$3,$3)", number, id, Time);
            Event("turn.started", $"turn:{id}:started",
                new { created_at = Time, replaces_turn_id = (string?)null, turn_seq = number }, id);
        }

        void End() => Event("turn.completed", $"turn:{turn}:terminal",
            new { error = (string?)null, finished_at = Time, status = "completed" }, turn);

        void Display(Entry row, string type, object content)
        {
            int position = nextMessage++;
            string id = "public-" + (variation == "reversed" && position is 2 or 3 ? 5 - position : position);
            string original = (variation, id) switch
            {
                ("wrong-original-id", "public-5") or ("wrong-tool-origin", "public-4") or
                    ("wrong-call-origin", "public-3") => Secret,
                _ => row.Id
            };
            var metadata = new { metadata = new { }, original_id = original, original_name = row.Role };
            string envelope = JsonSerializer.Serialize(new { id, metadata, role = row.Role, status = "completed", type });
            var display = JsonSerializer.SerializeToNode(content)!.AsObject();
            display["delta"] = false;
            display["object"] = "content";
            display["index"] = display["msg_id"] = display["status"] = null;
            string body = display.ToJsonString();
            string kind = type == "message" ? "text" : "data";
            Insert("INSERT INTO transcript_messages VALUES('reading',$1,$2,$3,$4,$5,NULL,NULL,$6,NULL)",
                turn, id, ordinal, row.Role, envelope, Time);
            Insert("INSERT INTO transcript_blocks VALUES('reading',$1,$2,0,$3,$4,$5,$6,1)",
                id, "block-" + id, kind, Hash(body), body, Encoding.UTF8.GetByteCount(body));
            var block_refs = new[] { Store("message-block-v1", body) };
            string envelope_ref = Store("message-envelope-v1", envelope);
            Event("message.committed", $"message:{id}:{Hash(body)}", new
            {
                block_refs, client_message_id = (string?)null, created_at = Time, envelope_ref,
                finished_at = (string?)null, ordinal, role = row.Role
            }, turn, id);
            ordinal++;
        }

        void Text(Entry row) => Display(row, "message",
            new { text = row.Text.Split('\n')[0], type = "text" });

        var lookup = new Entry(2, "inspect", "assistant", Lookup);
        var receipt = new Entry(3, Call, "assistant", Receipt);
        Start(1, "turn-1");
        Text(Entries[0]);
        if (variation != "reversed") Text(lookup);
        Display(lookup, "plugin_call",
            new { data = new { arguments = "{}", call_id = Call, name = "grep" }, type = "data" });
        if (variation == "reversed") Text(lookup);
        Display(lookup, "plugin_call_output", new
        {
            data = new { call_id = Call, name = "grep", output = JsonSerializer.Serialize(CurrentBlocks(receipt)), state = "running" },
            type = "data"
        });
        Text(variation == "changed-public" ? Entries[1] with { Text = "A changed public reply." } : Entries[1]);
        End();
        Start(2, "turn-4");
        Text(Entries[2]);
        Text(Entries[3]);
        End();
        Start(3, "turn-6");
        Text(Entries[4]);
        Text(Entries[5]);
        End();

        // Vary the source before writing its fact so journal and projection
        // agree even when the visible and underlying conversations do not.
        string input = variation == "changed-call" ? JsonSerializer.Serialize(new { x = Secret }) : "{}";
        if (variation == "changed-tool-output") receipt = receipt with { Text = Secret };
        void Recall(Entry row, string? kind = null, object[]? blocks = null)
        {
            var entry = new
            {
                agent_id = "solo", blocks = JsonSerializer.Serialize(blocks ?? CurrentBlocks(row)), content = row.Text,
                created_at = Time, dedup_key = row.Id, headline = row.Headline,
                kind = kind ?? (row.Role == "user" ? "context_msg" : "model_turn"),
                metadata = (string?)null, name = blocks == null ? null : "grep", role = row.Role, session_id = "reading",
                tool_call_id = blocks == null ? null : Call, tool_input = row == lookup ? input : null,
                tool_state = row == receipt ? "running" : null
            };
            Insert("""
                INSERT INTO conversation_history VALUES($1,'reading','solo',$2,$3,$4,$5,$6,$7,$8,$9,$10,NULL,$11,$12)
                """, row.Seq, entry.kind, row.Role, entry.name, row.Text, entry.tool_call_id,
                entry.tool_input, entry.tool_state, row.Headline, entry.blocks, Time, row.Id);
            string entry_ref = Store("recall-entry-v1", JsonSerializer.Serialize(entry));
            Event("recall.entry_committed", $"recall:reading:{row.Id}:{entry_ref}",
                new { agent_id = "solo", entry_ref, history_session_id = "reading", source_seq = row.Seq });
        }

        Recall(Entries[0] with { Seq = 1 });
        Recall(lookup, "model_turn",
            [CurrentBlocks(lookup)[0], new { type = "tool_call", id = Call, name = "grep", input, state = "pending",
                suggested_rules = Array.Empty<string>(), created_at = Time, finished_at = (string?)null }]);
        Recall(receipt, "tool_result",
            [new { type = "tool_result", id = Call, name = "grep", output = CurrentBlocks(receipt), state = "running",
                metadata = new { }, created_at = Time, finished_at = (string?)null }]);
        var paper = Entries[1] with { Seq = 4 };
        if (variation == "hidden-prose") paper = paper with { Text = paper.Text.Replace("\n", $"\n{Secret}\n", StringComparison.Ordinal) };
        if (variation == "wrong-headline") paper = paper with { Headline = Secret };
        Recall(paper);
        foreach (var row in Entries.Skip(2))
            Recall(variation == "changed-raw" && row.Seq == 5 ? row with { Text = Secret } : row);
        Event("runtime.committed", "runtime:current",
            new { generation = 0, reason = turnCommit ? "turn_commit" : "snapshot", revision_id = "current" },
            turnCommit ? turn : null);
        transaction.Commit();
    }
}
