using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed record StoredMessage(long Seq, string? RunId, ChatMessage Message);

public sealed partial class PawStore
{
    public RunInfo? GetRun(string id) => Read(db => ById<RunInfo>(db, "runs", id));

    public ChatSpec? FindChat(string agentId, string session, string user, string channel) => Read(db =>
        db.Scalar("""
            SELECT payload FROM chats WHERE agent_id = $1 AND session_id = $2 AND user_id = $3 AND channel = $4
            """, agentId, session, user.Length == 0 ? session : user, channel) is string value
            ? Decode<ChatSpec>(value) : null);

    public int UserMessageCount(string chatId) => Read(db =>
        Convert.ToInt32(db.Scalar("SELECT count(*) FROM messages WHERE chat_id = $1 AND json_extract(payload, '$.Role') = 'User'", chatId)));

    public StoredMessage? GetMessage(string chatId, string messageId) => Read(db =>
        db.Query("SELECT seq, run_id, payload FROM messages WHERE chat_id = $1 AND message_id = $2",
            Stored, chatId, messageId).SingleOrDefault());

    private static StoredMessage Stored(Microsoft.Data.Sqlite.SqliteDataReader row) =>
        new(row.GetInt64(0), row.IsDBNull(1) ? null : row.GetString(1), Decode<ChatMessage>(row.GetString(2)));

    /// <summary>A bounded page, always in display order. Cursors are exclusive and scoped to this chat.</summary>
    public IReadOnlyList<StoredMessage> Messages(string chatId, string? runId = null, long before = long.MaxValue,
        long after = 0, int limit = 100, bool userOnly = false, bool oldestFirst = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 1001);
        var order = oldestFirst ? "ASC" : "DESC";
        return Read(db => db.Query($"""
            SELECT seq, run_id, payload FROM (
                SELECT seq, run_id, payload FROM messages
                WHERE chat_id = $1 AND ($2 IS NULL OR run_id = $2)
                    AND seq < $3 AND seq > $4 AND ($5 = 0 OR json_extract(payload, '$.Role') = 'User')
                ORDER BY seq {order} LIMIT $6
            ) ORDER BY seq
            """, Stored, chatId, runId, before, after, userOnly, limit).ToArray());
    }
}
