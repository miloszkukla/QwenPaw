using System.Text.Json;
using System.Text.Json.Nodes;
using QwenPaw.Storage;

namespace QwenPaw.Portability;

public static partial class UpstreamMigration
{
    private static void ResolveChatIds(string root, string agentId, PawStore store, List<string> warnings)
    {
        // The Python registry is per workspace. Native chat IDs are unique in
        // the profile, while transcript storage IDs remain scoped to an agent.
        var path = Path.Combine(root, "chats.json");
        if (!File.Exists(path)) return;
        if (new FileInfo(path).Length > 64 * 1024 * 1024)
            throw new InvalidDataException("Chat registry exceeds 64 MiB.");
        var registry = JsonNode.Parse(File.ReadAllBytes(path),
            documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (registry?["chats"] is not JsonArray entries)
            throw new InvalidDataException("Invalid upstream chat registry.");
        var ids = new HashSet<string>();
        var rename = new Dictionary<string, string>();
        var generated = 0;
        foreach (var entry in entries)
        {
            if (entry is JsonObject chat && !chat.ContainsKey("id") &&
                chat["session_id"]?.GetValue<string>() is { Length: > 0 } session)
            {
                chat["id"] = PawStore.LegacyChatId(agentId, session, chat["user_id"]?.GetValue<string>() ?? "",
                    chat["channel"]?.GetValue<string>() ?? "console");
                generated++;
            }
            var id = entry?["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
                throw new InvalidDataException("Missing or repeated chat identity within one agent.");
            if (store.GetChat(id) is not null)
                rename.Add(id, "import-" + Transfer.Hash(agentId + "\n" + id)[..32]);
        }
        if (rename.Count == 0 && generated == 0) return;
        var catalog = File.Exists(Path.Combine(root, "transcript_catalog.db"));
        foreach (var node in entries)
        {
            var entry = node!.AsObject();
            var id = entry["id"]!.GetValue<string>();
            if (rename.TryGetValue(id, out var replacement))
            {
                if (ids.Contains(replacement) || store.GetChat(replacement) is not null)
                    throw new InvalidDataException("Generated chat ID collides with an existing chat.");
                if (entry["storage_id"] is null && !catalog) entry["storage_id"] = id;
                entry["id"] = replacement;
            }
            if (entry["parent_chat_id"]?.GetValue<string>() is { } parent && rename.TryGetValue(parent, out var updated))
                entry["parent_chat_id"] = updated;
        }
        // Only the private staging copy is rewritten. Apply is bound to the
        // fingerprint of the original registry that was presented for review.
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(registry));
        if (rename.Count > 0)
            warnings.Add($"Remapped {rename.Count} overlapping chat IDs for {agentId} and preserved their parent links.");
    }
}
