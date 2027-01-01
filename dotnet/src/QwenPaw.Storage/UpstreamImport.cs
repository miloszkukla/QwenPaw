using System.Globalization;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed record ImportResult(int Chats, int Messages, int Skipped)
{
    public int ClearedMessages { get; init; }
    public int ReplacedMessages { get; init; }
    public int SuppressedLegacyGenerations { get; init; }
}

public sealed partial class PawStore
{
    private sealed class ImportOmissions
    {
        internal int Cleared;
        internal int Replaced;
        internal HashSet<string> Generations { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>Import a QwenPaw agent workspace into an existing native agent. Existing chats are never merged.</summary>
    public ImportResult ImportUpstream(string workspacePath, string agentId) =>
        ImportUpstream(workspacePath, agentId, null);

    internal ImportResult ImportUpstream(string workspacePath, string agentId, LegacyScrollRestore? restore)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        var root = Path.GetFullPath(workspacePath);
        if (File.Exists(root) && Path.GetFileName(root) is "chats.json" or "history.db")
            root = Path.GetDirectoryName(root)!;
        var registry = Path.Combine(root, "chats.json");
        var history = Path.Combine(root, "history.db");
        var transcripts = Path.Combine(root, "transcripts");
        RejectLink(registry);
        RejectLink(history);
        RejectLink(transcripts);
        if (!File.Exists(registry) && !File.Exists(history))
            throw new FileNotFoundException("Choose an upstream agent workspace containing chats.json or history.db.");

        var chats = File.Exists(registry) ? ReadRegistry(registry, agentId) : [];
        using var legacy = File.Exists(history) ? new SourceDatabase(history) : null;
        var sessions = legacy is null ? [] : LegacySessions(legacy.Db, agentId);
        var files = SessionFiles(root, chats);
        var counts = chats.CountBy(chat => chat.SessionId).ToDictionary();

        return Write(db =>
        {
            if (ById<AgentProfile>(db, "agents", agentId) is null)
                throw new KeyNotFoundException("Select an existing agent before importing.");
            int imported = 0, messages = 0, skipped = 0;
            var omitted = new ImportOmissions();
            // Generation-qualified IDs are internal to Scroll. They cannot establish
            // another conversation or tell us which generation is currently active.
            var resetSessions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var session in sessions.Keys)
            {
                if (counts.ContainsKey(session) || LegacyGenerationOwner(session) is not { } owner) continue;
                resetSessions.Add(owner);
                omitted.Generations.Add(session);
            }
            foreach (var chat in chats)
            {
                if (ById<ChatSpec>(db, "chats", chat.Id) is { } existing &&
                    (existing.AgentId != agentId || existing.StorageId != chat.StorageId ||
                     Identity(existing) != Identity(chat)))
                    throw new InvalidDataException("A chat ID already belongs to a different conversation.");
                var key = Identity(chat);
                if (db.Scalar("""
                    SELECT 1 FROM chats WHERE agent_id = $1 AND session_id = $2 AND user_id = $3 AND channel = $4
                    """, agentId, key.Session, key.User, key.Channel) is not null)
                {
                    skipped++;
                    continue;
                }

                SaveChat(db, chat);
                imported++;
                var path = Path.Combine(transcripts, chat.StorageId + ".db");
                RejectLink(path);
                if (File.Exists(path))
                    messages += ImportTranscript(db, chat, path, omitted, restore);
                else if (legacy is not null && (sessions.ContainsKey(chat.SessionId) || resetSessions.Contains(chat.SessionId)))
                {
                    if (counts[chat.SessionId] != 1)
                        throw new InvalidDataException("Legacy history cannot distinguish two owners of the same session.");
                    if (sessions.ContainsKey(chat.SessionId)) omitted.Generations.Add(chat.SessionId);
                    bool reset = resetSessions.Contains(chat.SessionId);
                    if (files.TryGetValue(chat.Id, out var saved))
                        messages += ImportSession(db, chat, saved, legacy.Db, reset, omitted.Generations, restore);
                    else if (!reset && omitted.Generations.Remove(chat.SessionId))
                        messages += ImportLegacy(db, chat, legacy.Db);
                }
                else if (files.TryGetValue(chat.Id, out var file))
                    messages += ImportSession(db, chat, file);
            }

            // Former Scroll stores could outlive entries in chats.json. Only
            // synthesize a registry entry when no current conversation owns it.
            foreach (var (session, dates) in sessions)
            {
                if (counts.ContainsKey(session) || LegacyGenerationOwner(session) != null)
                    continue;
                if (resetSessions.Contains(session))
                {
                    omitted.Generations.Add(session);
                    continue;
                }
                if (db.Scalar("SELECT 1 FROM chats WHERE agent_id = $1 AND session_id = $2 LIMIT 1",
                    agentId, session) is not null)
                {
                    skipped++;
                    continue;
                }

                var chat = ChatSpec.Create(agentId, "Imported " + session, session, userId: session) with
                {
                    CreatedAt = dates.First,
                    UpdatedAt = dates.Last
                };
                SaveChat(db, chat);
                messages += ImportLegacy(db, chat, legacy!.Db);
                imported++;
            }
            return new ImportResult(imported, messages, skipped)
            {
                ClearedMessages = omitted.Cleared,
                ReplacedMessages = omitted.Replaced,
                SuppressedLegacyGenerations = omitted.Generations.Count
            };
        });
    }

    private const string GenerationSeparator = "\u001fcontext:";

    private static string? LegacyGenerationOwner(string session)
    {
        int split = session.LastIndexOf(GenerationSeparator, StringComparison.Ordinal);
        if (split <= 0) return null;
        var generation = session.AsSpan(split + GenerationSeparator.Length);
        return generation.Length > 0 && generation[0] != '0' && !generation.ContainsAnyExceptInRange('0', '9')
            ? session[..split] : null;
    }

    private static (string Session, string User, string Channel) Identity(ChatSpec chat) =>
        (chat.SessionId, chat.UserId.Length == 0 ? chat.SessionId : chat.UserId, chat.Channel);

    private static ChatSpec[] ReadRegistry(string path, string agentId)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 64 * 1024 * 1024)
            throw new InvalidDataException("The chat registry exceeds 64 MiB.");
        using var registry = JsonDocument.Parse(stream);
        var root = registry.RootElement;
        if (root.TryGetProperty("version", out var version) && version.GetInt32() != 1 ||
            !root.TryGetProperty("chats", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Unsupported QwenPaw chat registry.");

        var catalogPath = Path.Combine(Path.GetDirectoryName(path)!, "transcript_catalog.db");
        RejectLink(catalogPath);
        using var catalog = File.Exists(catalogPath) ? new SourceDatabase(catalogPath) : null;
        var chats = new List<ChatSpec>();
        foreach (var entry in entries.EnumerateArray())
        {
            var session = Required(entry, "session_id");
            var user = Field(entry, "user_id") ?? "";
            var channel = Field(entry, "channel") ?? "console";
            if (channel.Length == 0) channel = "console";
            var id = entry.TryGetProperty("id", out _) ? Required(entry, "id") :
                LegacyChatId(agentId, session, user, channel);
            var storage = Field(entry, "storage_id");
            if (catalog is not null)
            {
                var binding = catalog.Db.Query("""
                    SELECT storage_id FROM transcript_files
                    WHERE session_id = $1 AND coalesce(nullif(user_id, ''), session_id) = $2 AND channel = $3
                    """, row => row.GetString(0), session, user.Length == 0 ? session : user, channel).SingleOrDefault();
                if (binding is not null && storage is not null && storage != binding)
                    throw new InvalidDataException("Conflicting storage IDs in the registry and catalog.");
                storage ??= binding;
            }
            storage ??= id;
            if (storage.Length is < 1 or > 251 || !char.IsAsciiLetterOrDigit(storage[0]) ||
                storage.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) ||
                IsReservedFilename(storage))
                throw new InvalidDataException("Invalid transcript storage ID.");

            var created = Timestamp(Field(entry, "created_at"), DateTimeOffset.UtcNow);
            chats.Add(new ChatSpec(id, storage, agentId, Field(entry, "name") ?? "Imported chat",
                session, user, channel, created, Timestamp(Field(entry, "updated_at"), created),
                IsTrue(entry, "pinned"), Field(entry, "archived_at") is not null || IsTrue(entry, "archived"),
                Field(entry, "source") ?? "chat", Field(entry, "parent_chat_id"), Field(entry, "group_id")));
        }
        return chats.ToArray();
    }

    private static bool IsReservedFilename(string value)
    {
        var name = value.ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" ||
            name.Length == 4 && (name.StartsWith("COM") || name.StartsWith("LPT")) && name[3] is >= '1' and <= '9';
    }

    private static string Required(JsonElement item, string key) =>
        Field(item, key) is { Length: > 0 } value ? value :
            throw new InvalidDataException($"Missing or empty {key} in the upstream workspace.");

    private static string? Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsTrue(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;

    private static DateTimeOffset Timestamp(string? text, DateTimeOffset fallback) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : fallback;

    private static long ImportMessage(Database db, string chatId, ChatMessage message, string? runId = null) =>
        (long)db.Scalar("INSERT INTO messages(chat_id, message_id, run_id, payload) VALUES ($1, $2, $3, $4) RETURNING seq",
            chatId, message.Id, runId, JsonSerializer.Serialize(message, Json))!;
}
