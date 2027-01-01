using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    // Older chats.json files could omit the per-workspace chat ID entirely.
    public static string LegacyChatId(string agentId, string session, string user, string channel) =>
        "session-" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { agentId, session, user.Length == 0 ? session : user, channel.Length == 0 ? "console" : channel })))[..32];

    private static Dictionary<string, string> SessionFiles(string root, ChatSpec[] chats)
    {
        var folder = Path.Combine(root, "sessions");
        RejectLink(folder);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(folder)) return result;

        // Only a registry entry can establish ownership. Both older flat files
        // and newer channel subdirectories use the same lossy name encoding.
        var owners = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<(string ChatId, string Scoped, string Flat)>();
        foreach (var chat in chats)
        {
            var user = Encode(chat.UserId);
            var session = Encode(chat.SessionId);
            var channel = Encode(chat.Channel);
            var name = (user.Length == 0 || user == session ? session : user + "_" + session) + ".json";
            Validate(channel);
            Validate(name);
            var directory = Path.Combine(folder, channel);
            RejectLink(directory);
            var scoped = Path.Combine(directory, name);
            var flat = Path.Combine(folder, name);
            foreach (var path in new[] { scoped, flat })
            {
                if (!owners.TryAdd(path, chat.Id) && owners[path] != chat.Id)
                    owners[path] = null;
            }
            candidates.Add((chat.Id, scoped, flat));
        }
        foreach (var (id, scoped, flat) in candidates)
        {
            RejectLink(scoped);
            var path = File.Exists(scoped) ? scoped : flat;
            RejectLink(path);
            if (!File.Exists(path)) continue;
            if (owners[path] != id)
                throw new InvalidDataException("A legacy JSON session filename matches more than one conversation.");
            result[id] = path;
        }
        return result;

        static string Encode(string value)
        {
            var result = new StringBuilder(value.Length);
            foreach (var ch in value)
                if ("\\/:*?\"<>|".Contains(ch)) result.Append("--");
                else result.Append(ch);
            return result.ToString();
        }

        static void Validate(string value)
        {
            if (value.Length == 0 || value[0] == '.' || value[^1] is ' ' or '.' ||
                value.Any(char.IsControl) || IsReservedFilename(value.Split('.')[0].TrimEnd()))
                throw new InvalidDataException("Unsafe legacy session path.");
        }
    }

    private static int ImportSession(Database db, ChatSpec chat, string path, Database? history = null,
        bool reset = false, HashSet<string>? omitted = null, LegacyScrollRestore? restore = null)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 64 * 1024 * 1024)
            throw new InvalidDataException("A legacy session exceeds 64 MiB.");
        using var json = JsonDocument.Parse(file, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = json.RootElement;
        var agent = root.TryGetProperty("agent", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested : root;
        if (history is { } source && omitted != null)
        {
            var selected = ActiveHistorySession(root, agent, chat) ?? (reset ? null : chat.SessionId);
            if (selected != null && omitted.Remove(selected))
            {
                if (!agent.TryGetProperty("scroll", out var scroll) || scroll.ValueKind is JsonValueKind.Null)
                    restore = null;
                return ImportLegacy(db, chat, source, selected, agent, restore);
            }
            // When the saved generation has no history rows, only the saved live
            // context is authoritative. Never fall back to a different generation.
        }
        JsonElement messages = default;
        if (agent.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.Object)
            state.TryGetProperty("context", out messages);
        else if (agent.TryGetProperty("memory", out var memory) && memory.ValueKind == JsonValueKind.Object)
            memory.TryGetProperty("content", out messages);
        if (messages.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return 0;
        if (messages.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("A legacy session must contain an array of messages.");

        int count = 0;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in messages.EnumerateArray())
        {
            // AgentScope 1.x persisted [message, marks] tuples.
            var message = item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == 2 ? item[0] : item;
            if (Field(message, "role") is not ("user" or "assistant" or "tool")) continue;
            var created = Timestamp(Field(message, "created_at") ?? Field(message, "timestamp"), chat.CreatedAt);
            var original = Field(message, "id");
            foreach (var row in DecodeSessionMessage(message))
            {
                var id = original;
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
                {
                    id = row.Id;
                    ids.Add(id);
                }
                ImportMessage(db, chat.Id, row with { CreatedAt = created, Id = id });
                original = null;
                count++;
            }
        }
        return count;
    }

    private static string? ActiveHistorySession(JsonElement root, JsonElement agent, ChatSpec chat)
    {
        string? selected = null;
        if (root.TryGetProperty("_context_generation", out var value))
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long generation) || generation < 0)
                throw new InvalidDataException("Invalid legacy context generation.");
            selected = generation == 0 ? chat.SessionId :
                chat.SessionId + GenerationSeparator + generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (agent.TryGetProperty("scroll", out var scroll) && scroll.ValueKind == JsonValueKind.Object &&
            scroll.TryGetProperty("index", out var index) && Field(index, "session_id") is { } indexed)
        {
            if (indexed != chat.SessionId && LegacyGenerationOwner(indexed) != chat.SessionId ||
                selected != null && selected != indexed ||
                Field(index, "agent_id") is { Length: > 0 } owner && owner != chat.AgentId)
                throw new InvalidDataException("The legacy Scroll index does not match the saved conversation.");
            selected = indexed;
        }
        return selected;
    }

    internal static IEnumerable<ChatMessage> DecodeSessionMessage(JsonElement message)
    {
        var role = Field(message, "role") switch
        {
            "user" => Role.User,
            "tool" => Role.Tool,
            _ => Role.Assistant
        };
        message.TryGetProperty("metadata", out var metadata);
        var tag = Field(metadata, "qwenpaw_tag");
        if (tag == "scroll_memory" || !message.TryGetProperty("content", out var content)) yield break;
        var lines = new List<string>();
        var reasoning = new List<string>();
        var calls = new List<ToolCall>();
        var results = new List<ChatMessage>();
        var attachments = new List<Attachment>();
        if (content.ValueKind == JsonValueKind.String) lines.Add(content.GetString()!);
        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                switch (Field(block, "type"))
                {
                    case "text":
                        if (Field(block, "text") is { } line) lines.Add(line);
                        break;
                    case "hint" when role == Role.Assistant && Field(message, "name") == "external" &&
                        Field(block, "source") == "qwenpaw_session_notice" && Field(block, "hint") is { } hint:
                        lines.Add(hint);
                        break;
                    case "thinking" when role == Role.Assistant:
                        if ((Field(block, "thinking") ?? Field(block, "text")) is { } thought) reasoning.Add(thought);
                        break;
                    case "tool_call" or "tool_use" when role == Role.Assistant:
                        calls.Add(new ToolCall(Required(block, "id"), Required(block, "name"),
                            JsonOrText(block, "input") ?? JsonOrText(block, "arguments") ?? "{}"));
                        break;
                    case "tool_result":
                        results.Add(DecodeSessionResult(block));
                        break;
                    case "file" or "image" or "video" or "audio":
                        ReadMedia(block, lines, attachments);
                        break;
                }
            }
        }
        if (lines.Count + reasoning.Count + calls.Count + attachments.Count > 0)
            yield return new ChatMessage(role, string.Join("\n", lines), calls.Count == 0 ? null : [.. calls],
                role == Role.Tool ? Field(message, "tool_call_id") : null, role == Role.Tool ? Field(message, "name") : null,
                attachments.Count == 0 ? null : [.. attachments], Reasoning: reasoning.Count == 0 ? null : string.Join("\n", reasoning))
            {
                ContextTag = tag
            };
        foreach (var result in results) yield return result;
    }

    private static ChatMessage DecodeSessionResult(JsonElement block)
    {
        var lines = new List<string>();
        var attachments = new List<Attachment>();
        if (block.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
                switch (Field(item, "type"))
                {
                    case "hint": break;
                    case "text": lines.Add(Field(item, "text") ?? ""); break;
                    case "file" or "image" or "video" or "audio": ReadMedia(item, lines, attachments); break;
                    default: lines.Add(item.ToString()); break;
                }
        }
        else lines.Add(JsonOrText(block, "output") ?? "");
        return new ChatMessage(Role.Tool, string.Join("\n", lines),
            ToolCallId: Field(block, "id") ?? Required(block, "tool_call_id"), ToolName: Field(block, "name"),
            Attachments: attachments.Count == 0 ? null : [.. attachments],
            IsError: IsTrue(block, "is_error") || Field(block, "state") is "failed" or "error" or "cancelled");
    }
}
