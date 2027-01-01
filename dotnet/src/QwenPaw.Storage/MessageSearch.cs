using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage;

/// <summary>MatchStart and MatchLength index UTF-16 code units within Snippet.</summary>
public sealed record MessageHit(ChatSpec Chat, long Seq, string MessageId, Role Role, DateTimeOffset CreatedAt,
    string Snippet, int MatchStart, int MatchLength);

/// <summary>NextBefore is exclusive. A bounded scan can return a continuation even without a match.</summary>
public sealed record MessageSearchPage(IReadOnlyList<MessageHit> Hits, long? NextBefore)
{
    public int SkippedLargeMessages { get; init; }
}

public sealed partial class PawStore
{
    private const int SearchRows = 2048;

    /// <summary>
    /// Literal, ordinal case-insensitive search of individual messages, newest sequence first.
    /// The optional display projection runs on a worker thread and receives only message identity,
    /// text, role, time, partial status and context tag. It has no access to attachments or reasoning.
    /// </summary>
    public Task<MessageSearchPage> SearchMessagesAsync(string agentId, string query, bool archived = false,
        string? chatId = null, long before = long.MaxValue, int limit = 30,
        CancellationToken cancellationToken = default, Func<ChatMessage, string>? visibleText = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(query);
        if (chatId != null) ArgumentException.ThrowIfNullOrWhiteSpace(chatId);
        ArgumentOutOfRangeException.ThrowIfLessThan(before, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.Length, 256, nameof(query));
        string term = query.Trim();
        for (int i = 0; i < term.Length; i++)
        {
            if (!char.IsSurrogate(term[i])) continue;
            if (!char.IsSurrogatePair(term, i)) throw new ArgumentException("Enter a complete Unicode query.", nameof(query));
            i++;
        }

        return ReadMessageSnapshot<MessageSearchPage>(db =>
        {
            if (term.Length == 0) return new([], null);
            // The first pass reads sizes only. A single large attachment must not turn a page of
            // message previews into a page of base64 bodies. One lookahead row determines continuation.
            // Drive the global search from the agent's chat index. Only seek payloads after
            // merging the newest sequence keys, even when other agents have much longer histories.
            var candidates = chatId == null
                ? db.Query("""
                    SELECT m.seq, octet_length(m.payload) FROM messages m
                    WHERE m.seq IN (
                        SELECT history.seq FROM chats c INDEXED BY chat_list
                        CROSS JOIN messages history INDEXED BY chat_history ON history.chat_id = c.id
                        WHERE history.seq < $1 AND c.agent_id = $2 AND c.archived = $3
                        ORDER BY history.seq DESC LIMIT $4
                    ) ORDER BY m.seq DESC
                    """, SizeOfMessage, before, agentId, archived, SearchRows + 1).ToArray()
                : db.Query("""
                    SELECT m.seq, octet_length(m.payload) FROM messages m
                    WHERE m.chat_id = $1 AND m.seq < $2 AND EXISTS (
                        SELECT 1 FROM chats WHERE id = $1 AND agent_id = $3 AND archived = $4
                    ) ORDER BY m.seq DESC LIMIT $5
                    """, SizeOfMessage, chatId, before, agentId, archived, SearchRows + 1).ToArray();
            if (candidates.Length == 0) return new([], null);
            if (candidates[0].Bytes > SingleMessageBytes)
                return new([], candidates.Length > 1 ? candidates[0].Seq : null) { SkippedLargeMessages = 1 };
            long remaining = PageBytes - candidates[0].Bytes;
            int count = 1;
            while (count < Math.Min(SearchRows, candidates.Length) && candidates[count].Bytes <= remaining)
                remaining -= candidates[count++].Bytes;

            var sequences = JsonSerializer.Serialize(candidates.Take(count).Select(row => row.Seq));
            var hits = new List<MessageHit>();
            var chats = new Dictionary<string, ChatSpec>(StringComparer.Ordinal);
            int scanned = 0;
            foreach (var row in db.Query("""
                SELECT m.seq, m.chat_id, m.message_id, json_extract(m.payload, '$.Role'),
                    json_extract(m.payload, '$.Text'), json_extract(m.payload, '$.CreatedAt'),
                    coalesce(json_extract(m.payload, '$.IsPartial'), 0), json_extract(m.payload, '$.ContextTag')
                FROM messages m JOIN chats c ON c.id = m.chat_id
                WHERE m.seq IN (SELECT value FROM json_each($1)) AND c.agent_id = $2 AND c.archived = $3
                    AND ($4 IS NULL OR c.id = $4)
                ORDER BY m.seq DESC
                """, SearchProjection, sequences, agentId, archived, chatId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                scanned++;
                var message = row.Message;
                string text = visibleText == null ? message.Text : visibleText(message) ?? "";
                cancellationToken.ThrowIfCancellationRequested();
                int match = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (match < 0) continue;
                var (snippet, start) = MessageSnippet.Create(text, match, term.Length, cancellationToken);
                if (!chats.TryGetValue(row.ChatId, out var chat))
                {
                    chat = ById<ChatSpec>(db, "chats", row.ChatId) ?? throw new InvalidDataException("Missing chat.");
                    chats.Add(row.ChatId, chat);
                }
                hits.Add(new(chat, row.Seq, message.Id, message.Role, message.CreatedAt,
                    snippet, start, term.Length));
                if (hits.Count == limit) break;
            }
            return new(hits.AsReadOnly(), scanned < candidates.Length ? candidates[scanned - 1].Seq : null);
        }, cancellationToken);
    }

    private static (long Seq, string ChatId, ChatMessage Message) SearchProjection(SqliteDataReader row) =>
        (row.GetInt64(0), row.GetString(1),
            new ChatMessage(Enum.Parse<Role>(row.GetString(3)), row.GetString(4), IsPartial: row.GetBoolean(6))
            {
                Id = row.GetString(2),
                CreatedAt = row.GetDateTimeOffset(5),
                ContextTag = row.IsDBNull(7) ? null : row.GetString(7)
            });
}
