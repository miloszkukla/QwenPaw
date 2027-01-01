using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    /// <summary>A delayed model response must never replace a manual rename or name a new transcript.</summary>
    public bool ApplyGeneratedTitle(ChatSpec expected, string firstRunId, string grant, string title) => Write(db =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (title.Length > 120 || title.Any(char.IsControl)) throw new ArgumentException("Invalid conversation title.");
        var chat = ById<ChatSpec>(db, "chats", expected.Id);
        if (chat is not { Channel: "console", Source: "chat", UserId: "local", Archived: false } ||
            chat.Name != expected.Name || chat.AgentId != expected.AgentId || chat.StorageId != expected.StorageId ||
            chat.SessionId != expected.SessionId || chat.CreatedAt != expected.CreatedAt ||
            chat.ProviderId != expected.ProviderId || string.IsNullOrEmpty(grant) ||
            (string?)db.Scalar("SELECT value FROM settings WHERE key = 'auto-title:' || $1", chat.AgentId) != grant ||
            (string?)db.Scalar("SELECT run_id FROM messages WHERE chat_id = $1 ORDER BY seq LIMIT 1", chat.Id) != firstRunId)
            return false;
        db.Execute("UPDATE chats SET payload = json_set(payload, '$.Name', $1) WHERE id = $2", title, chat.Id);
        return true;
    });
}
