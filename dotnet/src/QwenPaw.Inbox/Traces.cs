using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Inbox;

public sealed partial class InboxStore
{
    public InboxTrace? GetTrace(string agentId, string runId) =>
        Read(db => GetTrace(db, agentId, runId));

    private static InboxTrace? GetTrace(Database db, string agentId, string runId) =>
        db.Query("SELECT data FROM traces WHERE agent = $1 AND run_id = $2",
            row => Decode<InboxTrace>(row.GetString(0)), agentId, runId).SingleOrDefault();

    public InboxTrace SaveTrace(string agentId, string runId, IEnumerable<ChatMessage> messages,
        string status = "running", string? error = null, JsonElement? meta = null) =>
        Write(db => SaveTrace(db, agentId, runId, messages, status, error, meta));

    private InboxTrace SaveTrace(Database db, string agentId, string runId, IEnumerable<ChatMessage> messages,
        string status, string? error, JsonElement? meta)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var previous = GetTrace(db, agentId, runId);
        if (previous?.CompletedAt is not null)
            return previous;
        var events = previous?.Events.ToDictionary(e => e.Event.Id) ?? [];
        foreach (var message in messages)
        {
            if (message.IsPartial || message.Role == Role.System)
                continue;
            var visible = message with
            {
                Text = EvictionIndex.VisibleText(message),
                Reasoning = null,
                ToolCalls = message.ToolCalls?.Select(call => call with { ThoughtSignature = null }).ToArray()
            };
            var at = events.TryGetValue(message.Id, out var first) ? first.At : message.CreatedAt;
            events[message.Id] = new TraceEntry(at, visible);
        }
        var now = Clock.GetUtcNow();
        var trace = new InboxTrace(agentId, runId, previous?.CreatedAt ?? now, status == "running" ? null : now,
            status, events.Values.ToArray(), error, meta ?? previous?.Meta);
        db.Execute("""
            INSERT INTO traces(agent, run_id, data) VALUES($1, $2, $3)
            ON CONFLICT(agent, run_id) DO UPDATE SET data = excluded.data
            """, agentId, runId, Encode(trace));
        return trace;
    }
}
