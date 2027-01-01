using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.AgentImport;

public sealed partial class AgentImporter
{
    // Use the store's existing transactional importer. No source path or raw JSON is passed to the store.
    private int WriteChats(ImportProvider provider, string agentId, List<Candidate> chats,
        Action validateOwner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (chats.Count == 0) return 0;
        var keys = chats.Select(c => c.Asset.Key).ToHashSet(StringComparer.Ordinal);
        if (_store.Chats(agentId, includeArchived: true).Any(c => c.Channel == "console" &&
            c.SessionId == c.UserId && keys.Contains(c.SessionId)))
            throw new InvalidDataException("A selected session ID belongs to an unrelated conversation.");
        var temp = Directory.CreateTempSubdirectory("paw-dialogue-");
        try
        {
            string sessions = temp.CreateSubdirectory("sessions").FullName;
            List<object> registry = [];
            foreach (var item in chats)
            {
                ct.ThrowIfCancellationRequested();
                string id = item.Asset.Key;
                var chat = item.Conversation!;
                var created = chat.Created ?? chat.Messages[0].At ?? DateTimeOffset.UnixEpoch;
                var updated = chat.Updated ?? chat.Messages[^1].At ?? created;
                registry.Add(new
                {
                    id, storage_id = id, session_id = id, user_id = id, channel = "console",
                    name = chat.Title, archived = true, source = Origin(provider),
                    created_at = created, updated_at = updated < created ? created : updated
                });
                using var output = File.Create(Path.Combine(sessions, id + ".json"));
                using var json = new Utf8JsonWriter(output);
                json.WriteStartObject();
                json.WriteStartObject("state");
                json.WriteStartArray("context");
                int ordinal = 0;
                foreach (var message in chat.Messages)
                {
                    ct.ThrowIfCancellationRequested();
                    json.WriteStartObject();
                    json.WriteString("role", message.Role == Role.User ? "user" : "assistant");
                    json.WriteString("content", message.Text);
                    json.WriteString("created_at", message.At ?? created);
                    json.WriteString("id", $"{id}-{++ordinal}");
                    json.WriteEndObject();
                    if (json.BytesPending > 65536) json.Flush();
                }
                json.WriteEndArray();
                json.WriteEndObject();
                json.WriteEndObject();
            }

            using (var file = File.Create(Path.Combine(temp.FullName, "chats.json")))
                JsonSerializer.Serialize(file, new { version = 1, chats = registry });
            ct.ThrowIfCancellationRequested();
            validateOwner();
            var committed = _store.ImportUpstream(temp.FullName, agentId);
            if (committed.Chats != chats.Count || committed.Messages != chats.Sum(c => c.Conversation!.Messages.Length))
                throw new InvalidDataException("A destination conversation identity conflicted. Review before retrying.");
            return committed.Messages;
        }
        finally { temp.Delete(true); }
    }
}
