using System.Globalization;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    public IReadOnlyList<ChatSpec> Chats(string agentId, bool includeArchived = false) => Read(db =>
        List<ChatSpec>(db, """
            SELECT payload FROM chats WHERE agent_id = $1 AND ($2 OR archived = 0)
            ORDER BY pinned DESC, updated DESC, id
            """, agentId, includeArchived));

    public ChatSpec? GetChat(string id) => Read(db => ById<ChatSpec>(db, "chats", id));

    private static ChatSpec RequireChat(Database db, string id) =>
        ById<ChatSpec>(db, "chats", id) ?? throw new KeyNotFoundException("Chat not found.");

    public bool HasActiveRun(string chatId) => Read(db => HasActiveRun(db, chatId));

    private static bool HasActiveRun(Database db, string chatId) => db.Scalar("""
        SELECT 1 FROM runs WHERE chat_id = $1 AND state IN ('Running', 'WaitingForApproval')
        """, chatId) is not null;

    private static void RequireIdle(Database db, string chatId)
    {
        if (HasActiveRun(db, chatId))
            throw new InvalidOperationException("The chat has an active run.");
    }

    public void SaveChat(ChatSpec chat) => Write(db => SaveChat(db, chat));

    private static ChatSpec CurrentChat(Database db, ChatSpec expected)
    {
        var chat = RequireChat(db, expected.Id);
        if (chat.AgentId != expected.AgentId || chat.StorageId != expected.StorageId ||
            chat.UserId != expected.UserId || chat.SessionId != expected.SessionId ||
            chat.Channel != expected.Channel || chat.Source != expected.Source || chat.CreatedAt != expected.CreatedAt)
            throw new InvalidOperationException("The selected conversation changed. Reload it first.");
        return chat;
    }

    public ChatSpec SetChatProvider(ChatSpec expected, ProviderProfile? provider) => Write(db =>
    {
        var chat = CurrentChat(db, expected);
        RequireIdle(db, chat.Id);
        var console = chat.Channel == "console" && (chat.Source == "chat" || chat.ImportedDialogue);
        if (chat.Archived || !console && chat is not { Channel: "acp", Source: "acp" })
            throw new InvalidOperationException("Choose an active console or ACP conversation to change the model.");
        if (chat.ProviderId != expected.ProviderId && chat.ProviderId != provider?.Id)
            throw new InvalidOperationException("The chat model changed. Reload the conversation first.");
        if (provider != null &&
            (ById<ProviderProfile>(db, "providers", provider.Id) is not { } current ||
             current.Kind != provider.Kind || current.Model != provider.Model || current.BaseUrl != provider.BaseUrl))
            throw new InvalidOperationException("The model configuration changed. Choose a provider again.");
        var update = chat with { ProviderId = provider?.Id };
        SaveChat(db, update);
        return update;
    });

    public ChatSpec UpdateChatDetails(ChatSpec expected, string? name = null, bool? pinned = null,
        bool changeGroup = false, string? groupId = null) => Write(db =>
    {
        var chat = CurrentChat(db, expected);
        var update = chat with
        {
            Name = name ?? chat.Name,
            Pinned = pinned ?? chat.Pinned,
            GroupId = changeGroup ? groupId : chat.GroupId
        };
        SaveChat(db, update);
        return update;
    });

    private static void SaveChat(Database db, ChatSpec chat)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chat.StorageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(chat.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(chat.Channel);
        if (ById<ChatSpec>(db, "chats", chat.Id) is { } existing)
        {
            if (existing.StorageId != chat.StorageId || existing.AgentId != chat.AgentId ||
                existing.SessionId != chat.SessionId || existing.UserId != chat.UserId ||
                existing.Channel != chat.Channel || existing.ParentChatId != chat.ParentChatId ||
                existing.CreatedAt != chat.CreatedAt || existing.Source != chat.Source)
                throw new InvalidOperationException("A chat's ownership, source and storage identity cannot change.");
            // Metadata edits may carry a stale copy. Only SetChatReasoning changes saved preferences.
            chat = chat with { ReasoningPreferences = existing.ReasoningPreferences };
            if (existing.ProviderId != chat.ProviderId)
                RequireIdle(db, chat.Id);
            if (!existing.Archived && chat.Archived)
            {
                RequireIdle(db, chat.Id);
                db.Execute("DELETE FROM settings WHERE key IN ('cloud-tools:' || $1, 'cloud-session:' || $1)", chat.Id);
            }
            if (chat.UpdatedAt < existing.UpdatedAt)
                chat = chat with { UpdatedAt = existing.UpdatedAt };
        }
        else if (chat.ReasoningPreferences != null)
            throw new InvalidOperationException("Save the conversation before setting its reasoning preference.");
        Save(db, "chats", chat.Id, chat with
        {
            CreatedAt = chat.CreatedAt.ToUniversalTime(),
            UpdatedAt = chat.UpdatedAt.ToUniversalTime()
        });
    }

    public void DeleteChat(string id) => Write(db => DeleteChat(db, id));

    private static void DeleteChat(Database db, string id)
    {
        RequireIdle(db, id);
        db.Execute("""
            DELETE FROM settings WHERE key IN ('scroll:' || $1, 'loops:' || $1, 'visual-receipt:' || $1, 'data-chat:' || $1,
                'history-dump:' || $1, 'delivery:' || $1, 'modes:' || $1, 'cloud-plan:' || $1, 'cloud-tools:' || $1,
                'cloud-session:' || $1)
                OR key IN (SELECT 'creator-chat:' || agent_id || ':' || id FROM chats WHERE id = $1)
                OR (instr(key, 'mobile-receipt:') = 1 AND value = $1)
                OR (value = $1 AND key IN (SELECT 'last-chat:' || agent_id FROM chats WHERE id = $1))
            """, id);
        db.Execute("DELETE FROM chats WHERE id = $1", id);
    }

    /// <summary>Check the open chat identity and any required permission in the same transaction as the write.</summary>
    public bool ReplaceLocalChatSetting(ChatSpec owner, string key, string? expected, string value,
        KeyValuePair<string, string>? permission = null) => Write(db =>
    {
        var chat = ById<ChatSpec>(db, "chats", owner.Id);
        if (chat is not { Channel: "console", Source: "chat", UserId: "local", Archived: false } ||
            chat.AgentId != owner.AgentId || chat.StorageId != owner.StorageId || chat.SessionId != owner.SessionId ||
            chat.CreatedAt != owner.CreatedAt) return false;
        if (permission is { } grant && (string?)db.Scalar("SELECT value FROM settings WHERE key = $1", grant.Key)
            != grant.Value) return false;
        return ReplaceSetting(db, key, expected, value);
    });

    /// <summary>Persist both transport identifiers before a remote turn can spend model tokens.</summary>
    public bool ClaimMobileRequest(ChatSpec granted, string requestDigest, string? runDigest) => Write(db =>
    {
        var chat = RequireChat(db, granted.Id);
        if (chat is not { Channel: "mobile", Source: "mobile", Archived: false } ||
            chat.AgentId != granted.AgentId || chat.UserId != granted.UserId || chat.ProviderId != granted.ProviderId)
            return false;
        var keys = new List<string> { "mobile-receipt:" + requestDigest };
        if (runDigest != null) keys.Add("mobile-receipt:" + runDigest);
        if (keys.Any(key => db.Scalar("SELECT 1 FROM settings WHERE key = $1", key) != null)) return false;
        foreach (var key in keys) db.Execute("INSERT INTO settings(key, value) VALUES ($1, $2)", key, chat.Id);
        return true;
    });

    /// <summary>Reset one idle chat atomically. Keep run accounting and explicit exports.</summary>
    public void ReplaceHistory(string id, IReadOnlyList<ChatMessage> history) => Write(db =>
    {
        var chat = RequireChat(db, id);
        RequireIdle(db, id);
        if (chat.Archived || chat.Channel != "console" || chat.Source != "chat")
            throw new InvalidOperationException("Choose an active local chat.");
        db.Execute("DELETE FROM messages WHERE chat_id = $1", id);
        foreach (var message in history)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(message.Id);
            db.Execute("INSERT INTO messages(chat_id, message_id, payload) VALUES ($1, $2, $3)",
                id, message.Id, JsonSerializer.Serialize(message, Json));
        }
        db.Execute("""
            DELETE FROM settings WHERE key IN ('scroll:' || $1, 'loops:' || $1, 'visual-receipt:' || $1,
                'data-chat:' || $1, 'modes:' || $1, 'cloud-plan:' || $1, 'cloud-tools:' || $1,
                'cloud-session:' || $1, 'creator-chat:' || $2 || ':' || $1)
            """, id, chat.AgentId);
        SaveChat(db, chat with { UpdatedAt = DateTimeOffset.UtcNow, Name = history.Count == 0 ? "New chat" : chat.Name });
    });

    public ChatSpec Fork(string chatId, string throughMessageId, string name) => Write(db =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var parent = RequireChat(db, chatId);
        var boundary = db.Scalar("""
            SELECT seq FROM messages WHERE chat_id = $1 AND message_id = $2
            """, chatId, throughMessageId) ?? throw new KeyNotFoundException("Fork message not found.");
        if (db.Scalar("""
            SELECT 1 FROM messages m LEFT JOIN runs r ON r.id = m.run_id
            WHERE m.chat_id = $1 AND m.seq <= $2 AND (
                r.state IN ('Running', 'WaitingForApproval') OR
                (m.seq = $2 AND json_extract(m.payload, '$.IsPartial')))
            LIMIT 1
            """, chatId, boundary) is not null)
            throw new InvalidOperationException("Choose a settled message as the fork boundary.");

        // Do not hand a provider half of a tool exchange at the next turn.
        if (db.Scalar("""
            SELECT 1 FROM messages m, json_each(m.payload, '$.ToolCalls') call
            WHERE m.chat_id = $1 AND m.seq <= $2 AND call.type = 'object'
            AND NOT EXISTS (
                SELECT 1 FROM messages result WHERE result.chat_id = $1
                AND result.seq > m.seq AND result.seq <= $2
                AND json_extract(result.payload, '$.ToolCallId') = json_extract(call.value, '$.Id')
            ) LIMIT 1
            """, chatId, boundary) is not null)
            throw new InvalidOperationException("A fork cannot omit a pending tool result.");

        var child = ChatSpec.Create(parent.AgentId, name, userId: parent.UserId, channel: parent.Channel) with
        {
            ParentChatId = chatId,
            Source = parent.ImportedDialogue || parent.Source == "mobile" ? parent.Source : "chat",
            GroupId = parent.GroupId,
            ProviderId = parent.ProviderId
        };
        SaveChat(db, child);
        // Keep stable message IDs within the new chat without double-counting provider usage.
        db.Execute("""
            INSERT INTO messages(chat_id, message_id, payload)
            SELECT $1, message_id, payload FROM messages
            WHERE chat_id = $2 AND seq <= $3 ORDER BY seq
            """, child.Id, chatId, boundary);
        return child;
    });

    public IReadOnlyList<ChatMessage> History(string chatId) => Read(db =>
        List<ChatMessage>(db, "SELECT payload FROM messages WHERE chat_id = $1 ORDER BY seq", chatId));

    public IReadOnlyList<HistoryRow> Rows(string chatId, long fromSeq = 1, long toSeq = long.MaxValue) => Read(db =>
        db.Query("""
            SELECT seq, payload FROM messages
            WHERE chat_id = $1 AND seq BETWEEN $2 AND $3 ORDER BY seq
            """, row => new HistoryRow(row.GetInt64(0), Decode<ChatMessage>(row.GetString(1))),
            chatId, fromSeq, toSeq).ToArray());

    // Keep an independent read snapshot so consumers can stop early, without
    // holding the writer lock or materializing an entire conversation.
    public IEnumerable<HistoryRow> Scan(string chatId, long fromSeq = 1, long toSeq = long.MaxValue,
        bool newestFirst = false)
    {
        var path = Read(_ => _connection.DataSource);
        RejectDatabaseLinks(path);
        using var snapshot = Database.Open(path, Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly);
        var sql = "SELECT seq, payload FROM messages WHERE chat_id = $1 AND seq BETWEEN $2 AND $3 ORDER BY seq" +
            (newestFirst ? " DESC" : "");
        foreach (var row in new Database(snapshot).Query(sql,
            record => new HistoryRow(record.GetInt64(0), Decode<ChatMessage>(record.GetString(1))),
            chatId, fromSeq, toSeq))
            yield return row;
    }

    public IReadOnlyList<ChatMessage> HistoryPage(string chatId, string? beforeMessageId = null, int limit = 100)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 1000);
        return Read(db => List<ChatMessage>(db, """
            SELECT payload FROM (
                SELECT seq, payload FROM messages
                WHERE chat_id = $1 AND ($2 IS NULL OR seq < (
                    SELECT seq FROM messages WHERE chat_id = $1 AND message_id = $2
                )) ORDER BY seq DESC LIMIT $3
            ) ORDER BY seq
            """, chatId, beforeMessageId, limit));
    }

    public IReadOnlyList<ChatSpec> Search(string agentId, string query, bool includeArchived = false, int limit = 100)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 1000);
        return Read(db => List<ChatSpec>(db, """
            SELECT c.payload FROM chats c WHERE c.agent_id = $1 AND ($2 OR c.archived = 0)
            AND (contains_text(json_extract(c.payload, '$.Name'), $3) OR EXISTS (
                SELECT 1 FROM messages m WHERE m.chat_id = c.id
                AND contains_text(json_extract(m.payload, '$.Text'), $3)
            )) ORDER BY c.pinned DESC, c.updated DESC, c.id LIMIT $4
            """, agentId, includeArchived, query.Trim(), limit));
    }

    public void Append(string chatId, ChatMessage message, string? runId = null) => Write(db =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message.Id);
        var payload = JsonSerializer.Serialize(message, Json);
        var previous = db.Query("""
            SELECT payload, run_id FROM messages WHERE chat_id = $1 AND message_id = $2
            """, row => new
        {
            Payload = row.GetString(0),
            RunId = row.IsDBNull(1) ? null : row.GetString(1)
        }, chatId, message.Id).SingleOrDefault();
        if (previous is not null)
        {
            if (previous.RunId != runId)
                throw new InvalidOperationException("A message cannot move between runs.");
            if (previous.Payload == payload)
                return;
            var old = Decode<ChatMessage>(previous.Payload);
            if (!old.IsPartial || old.Role != message.Role)
                throw new InvalidOperationException("A completed message cannot be replaced.");
        }

        if (runId is not null && db.Scalar("""
            SELECT 1 FROM runs WHERE id = $1 AND chat_id = $2 AND state IN ('Running', 'WaitingForApproval')
            """, runId, chatId) is null)
            throw new InvalidOperationException("The run is not active in this chat.");

        if (previous is null)
            db.Execute("INSERT INTO messages(chat_id, message_id, run_id, payload) VALUES ($1, $2, $3, $4)",
                chatId, message.Id, runId, payload);
        else
            db.Execute("UPDATE messages SET payload = $1 WHERE chat_id = $2 AND message_id = $3",
                payload, chatId, message.Id);
        db.Execute("""
            UPDATE chats SET payload = json_set(payload, '$.UpdatedAt', $1) WHERE id = $2 AND updated < $1
            """, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), chatId);
    });
}
