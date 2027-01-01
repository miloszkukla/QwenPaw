using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    private const string LegacyFilter = """
        (agent_id IS NULL OR agent_id = '' OR agent_id = $1)
        AND (kind = 'tool_result' OR kind = 'model_turn' OR
             (kind = 'context_msg' AND role IN ('user', 'assistant', 'tool')))
        """;

    private static string LegacyProjection(Database source)
    {
        var columns = source.Query("PRAGMA table_info(conversation_history)", row => row.GetString(1))
            .ToHashSet(StringComparer.Ordinal);
        if (!columns.IsSupersetOf(["seq", "session_id", "kind"]))
            throw new InvalidDataException("This Scroll history is missing required columns.");
        string[] fields = ["agent_id", "role", "content", "name", "tool_call_id", "tool_input",
            "tool_state", "blocks", "created_at", "dedup_key", "headline", "metadata"];
        var optional = fields.Select(name => columns.Contains(name) ? name : $"NULL AS {name}");
        return $"(SELECT seq, session_id, kind, {string.Join(", ", optional)} FROM conversation_history)";
    }

    private static Dictionary<string, (DateTimeOffset First, DateTimeOffset Last)> LegacySessions(Database source, string agentId)
    {
        if (source.Scalar("""
            SELECT 1 FROM sqlite_schema WHERE name = 'conversation_history' AND type = 'table'
            """) is null)
            throw new InvalidDataException("The selected history.db has no Scroll conversation history.");
        if (source.Scalar("PRAGMA user_version") is long version && version > 1)
            throw new InvalidDataException("Unsupported Scroll history version.");
        var now = DateTimeOffset.UtcNow;
        return source.Query($"""
            SELECT session_id, min(created_at), max(created_at) FROM {LegacyProjection(source)}
            WHERE {LegacyFilter} GROUP BY session_id ORDER BY min(seq)
            """, row => (Id: row.GetString(0), First: Timestamp(row[1] as string, now),
            Last: Timestamp(row[2] as string, now)), agentId).ToDictionary(row => row.Id, row => (row.First, row.Last));
    }

    private static int ImportLegacy(Database db, ChatSpec chat, Database source, string? historySession = null,
        JsonElement agent = default, LegacyScrollRestore? restore = null)
    {
        // Earlier versions stored only scalar tool fields. Current Scroll also
        // records all parallel calls in blocks, while scalars describe the last.
        var count = 0;
        var checkpoint = restore == null ? null : new LegacyScrollMapping();
        var sql = $"""
            SELECT seq, kind, role, content, name, tool_call_id, tool_input, tool_state,
                blocks, created_at, dedup_key, headline, metadata, agent_id
            FROM {LegacyProjection(source)} WHERE {LegacyFilter} AND session_id = $2 ORDER BY seq
            """;
        foreach (var row in source.Query(sql, reader =>
        {
            string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            return new
            {
                Seq = reader.GetInt64(0),
                Kind = Text(1),
                Role = Text(2),
                Content = Text(3),
                Name = Text(4),
                ToolId = Text(5),
                Input = Text(6),
                State = Text(7),
                Blocks = Text(8),
                Created = Text(9),
                Key = Text(10),
                Headline = Text(11),
                Metadata = Text(12),
                Owner = Text(13)
            };
        }, chat.AgentId, historySession ?? chat.SessionId))
        {
            var role = row.Kind == "tool_result" || row.Role == "tool" ? Role.Tool :
                row.Role == "user" ? Role.User : Role.Assistant;
            var text = row.Content ?? "";
            var calls = new List<ToolCall>();
            if (role == Role.Assistant)
            {
                if (!string.IsNullOrEmpty(row.Blocks))
                {
                    using var blocks = JsonDocument.Parse(row.Blocks);
                    foreach (var block in blocks.RootElement.EnumerateArray())
                    {
                        if (Field(block, "type") == "tool_call")
                            calls.Add(new ToolCall(Required(block, "id"), Required(block, "name"),
                                JsonOrText(block, "input") ?? "{}"));
                    }
                }
                if (calls.Count == 0 && row.ToolId is not null && row.Name is not null)
                    calls.Add(new ToolCall(row.ToolId, row.Name, row.Input ?? "{}"));
                if (!string.IsNullOrWhiteSpace(row.Headline) && !text.Contains('⟦') && !text.Contains('〚'))
                    text = $"⟦ {row.Headline} ⟧\n{text}";
            }

            using var metadata = string.IsNullOrWhiteSpace(row.Metadata) ? null : JsonDocument.Parse(row.Metadata);
            var tag = Field(metadata?.RootElement ?? default, "qwenpaw_tag");
            if (tag == "scroll_memory") continue;
            var message = new ChatMessage(role, text, calls.Count == 0 ? null : calls.ToArray(),
                role == Role.Tool ? row.ToolId : null, role == Role.Tool ? row.Name : null,
                IsError: row.State is "failed" or "error" or "cancelled") with
            {
                Id = string.IsNullOrWhiteSpace(row.Key) ? $"legacy-{row.Seq}" : row.Key,
                ContextTag = tag,
                CreatedAt = Timestamp(row.Created, chat.CreatedAt)
            };
            long native = ImportMessage(db, chat.Id, message);
            checkpoint?.Add(row.Seq, native, message, row.Owner == chat.AgentId && !string.IsNullOrWhiteSpace(row.Key));
            count++;
        }
        if (checkpoint != null)
        {
            string session = historySession ?? chat.SessionId;
            string? state = restore!(chat, session, agent, checkpoint.Verified(source, session));
            if (state != null && !ReplaceSetting(db, "scroll:" + chat.Id, null, state))
                throw new InvalidDataException("A Scroll checkpoint already exists for the imported conversation.");
        }
        return count;
    }
}
