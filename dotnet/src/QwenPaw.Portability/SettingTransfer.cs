using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Portability;

internal sealed partial class ApplicationInventory
{
    internal void ValidateSettings(PawStore store, string[] keys, string[] ids, bool restrict, bool subset,
        List<string>? excluded, CancellationToken token)
    {
        var agents = ids.ToHashSet(StringComparer.Ordinal);
        var chats = ids.SelectMany(id => store.Chats(id, includeArchived: true)).ToArray();
        var owned = chats.ToDictionary(chat => chat.Id, StringComparer.Ordinal);
        var links = chats.ToDictionary(chat => $"creator-chat:{chat.AgentId}:{chat.Id}", StringComparer.Ordinal);
        var scoped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in agents)
            foreach (var prefix in new[] { "security:", "loop-options:", "scroll-options:" })
                scoped.Add(prefix + id);

        foreach (var key in keys)
        {
            token.ThrowIfCancellationRequested();
            if (store.Setting(key) is not { } value) continue;
            bool keep;
            try
            {
                if (key == "active-agent") keep = agents.Contains(value);
                else if (key.StartsWith("persona:", StringComparison.Ordinal))
                    keep = agents.Contains(key[8..]);
                else if (key.StartsWith("last-chat:", StringComparison.Ordinal))
                    keep = !restrict && owned.TryGetValue(value, out var owner) && owner.AgentId == key[10..];
                else if (key == Board)
                {
                    ValidateBoard(store, value, agents, restrict, subset, token);
                    continue;
                }
                else if (key.StartsWith("loops:", StringComparison.Ordinal))
                {
                    if (!owned.TryGetValue(key[6..], out var chat))
                        throw new InvalidDataException("Loop journal has no owning chat.");
                    ValidateLoops(store, chat, value, restrict);
                    continue;
                }
                else if (key.StartsWith("scroll:", StringComparison.Ordinal))
                    keep = owned.ContainsKey(key[7..]);
                else if (key.StartsWith("creator-chat:", StringComparison.Ordinal))
                {
                    keep = links.TryGetValue(key, out var chat) && chat.Channel == "console" &&
                        _projects.Contains((chat.AgentId, value));
                    if (!keep && excluded == null && CreatorProjects != 0)
                        throw new InvalidDataException("Creator grant has no matching local project.");
                    keep &= !restrict;
                }
                else if (key.StartsWith("data-chat:", StringComparison.Ordinal))
                {
                    keep = owned.TryGetValue(key[10..], out var chat) && chat.Channel == "console" &&
                        ValidSelection(chat, value);
                    if (!keep && excluded == null && DataSets != 0)
                        throw new InvalidDataException("Analysis grant has no matching local dataset revision.");
                    keep &= !restrict;
                }
                else if (restrict) keep = false;
                else if (subset) keep = scoped.Contains(key);
                else keep = !PrivateSetting(key, value);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or NullReferenceException)
            {
                throw new InvalidDataException("Invalid application state.", ex);
            }
            if (keep) continue;
            store.SetSetting(key, null);
            if (!subset && excluded != null && !excluded.Contains("private or stale settings"))
                excluded.Add("private or stale settings");
        }
        if (subset && store.Setting("active-agent") == null)
            store.SetSetting("active-agent", ids.Order(StringComparer.Ordinal).First());
    }

    private bool ValidSelection(ChatSpec chat, string value)
    {
        var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(value, Settings);
        return entries is { Count: > 0 and <= 64 } && entries.All(item =>
            _data.TryGetValue((chat.AgentId, item.Key), out var revision) && revision == item.Value);
    }

    private static bool PrivateSetting(string key, string value)
    {
        var name = key.Split(':', 2)[0].Replace('_', '-').ToLowerInvariant();
        if (name == "channel" && (key.EndsWith(":imessage", StringComparison.Ordinal) ||
            key.EndsWith(":sip", StringComparison.Ordinal))) return true;
        if (name is "login" or "oauth" or "auth" or "api-key" or "apikey" or "access-key" or "credentials" or
            "matrix-since" or "visual-receipt" or "plugin-state" or "cache" or "private-key" or "advisor" or "proactive" or
            "powercontext" or "powercontext-error" or "variable-scope" or "openui" or "auto-title" or
            "workflow-modes" or "modes" or "cloud-plan" or "cloud-tools" or "cloud-agents" or "cloud-session" or "agent-import" or
            "remote-memory" or "remote-memory-error" or "memory-revision" or "acp" or "media-tools" or "delivery" or
            "decision-model" or "checkpoint" or "checkpoints" or "checkpoint-settings" || name.Contains("credential") ||
            name.Contains("password") || name.Contains("secret") || name.Contains("token"))
            return true;
        if (name is not ("web" or "mcp" or "mail" or "voice" or "channel" or "embeddings")) return false;
        using var configuration = JsonDocument.Parse(value, new JsonDocumentOptions { AllowDuplicateProperties = false });
        return ContainsCredential(configuration.RootElement);
    }

    private static bool ContainsCredential(JsonElement entry)
    {
        if (entry.ValueKind == JsonValueKind.Array) return entry.EnumerateArray().Any(ContainsCredential);
        if (entry.ValueKind != JsonValueKind.Object) return false;
        foreach (var field in entry.EnumerateObject())
        {
            if (field.Value.ValueKind == JsonValueKind.Null) continue;
            var name = field.Name.Replace("_", "").ToLowerInvariant();
            if (name is "headers" or "args" or "arguments" or "environment" or "env")
            {
                if (field.Value.ValueKind == JsonValueKind.Array && field.Value.GetArrayLength() == 0) continue;
                if (field.Value.ValueKind == JsonValueKind.Object && !field.Value.EnumerateObject().Any()) continue;
                return true;
            }
            if (name is "apikey" or "authorization" or "bearer" or "cookie" or "credentials" ||
                name.EndsWith("password") || name.EndsWith("secret") || name.EndsWith("token")) return true;
            if (field.Value.ValueKind == JsonValueKind.String &&
                Uri.TryCreate(field.Value.GetString(), UriKind.Absolute, out var endpoint) &&
                (endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0))
                return true;
            if (ContainsCredential(field.Value)) return true;
        }
        return false;
    }
}
