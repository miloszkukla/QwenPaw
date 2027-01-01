using Microsoft.Data.Sqlite;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    private const int SessionChannelLimit = 500;

    public SessionPage ListSessions(SessionQuery query, CancellationToken cancellationToken = default) =>
        ListSessionsAsync(query, cancellationToken).GetAwaiter().GetResult();

    public Task<SessionPage> ListSessionsAsync(SessionQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentException.ThrowIfNullOrWhiteSpace(query.AgentId);
        ArgumentOutOfRangeException.ThrowIfNegative(query.Offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.Limit, 100);
        string order = query.Sort switch
        {
            SessionSort.Updated => "updated",
            SessionSort.Created => "json_extract(payload, '$.CreatedAt')",
            _ => throw new ArgumentOutOfRangeException(nameof(query.Sort))
        };
        order += query.Descending ? " DESC" : " ASC";
        string? Filter(string? value)
        {
            if (value == null) return null;
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value.Length, 256);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        string? name = Filter(query.Name), user = Filter(query.UserId), channel = Filter(query.Channel);
        const string where = """
            FROM chats WHERE agent_id = $1 AND archived = $2
                AND ($3 IS NULL OR session_contains(json_extract(payload, '$.Name'), $3))
                AND ($4 IS NULL OR session_contains(json_extract(payload, '$.UserId'), $4))
                AND ($5 IS NULL OR channel = $5)
            """;
        return ReadMessageSnapshot((db, connection) =>
        {
            connection.CreateFunction("session_contains", (string? text, string? term) =>
                term == null || text?.Contains(term, StringComparison.OrdinalIgnoreCase) == true, isDeterministic: true);
            var counts = db.Query("""
                SELECT count(*) FILTER (WHERE archived = 0), count(*) FILTER (WHERE archived = 1)
                FROM chats WHERE agent_id = $1
                """, row => (Active: row.GetInt32(0), Archived: row.GetInt32(1)), query.AgentId).Single();
            var channels = db.Query("""
                SELECT DISTINCT channel FROM chats WHERE agent_id = $1
                ORDER BY channel COLLATE NOCASE, channel LIMIT $2
                """, row => row.GetString(0), query.AgentId, SessionChannelLimit + 1).ToList();
            bool truncated = channels.Count > SessionChannelLimit;
            if (truncated) channels.RemoveAt(SessionChannelLimit);

            int total = name == null && user == null && channel == null
                ? (query.Archived ? counts.Archived : counts.Active)
                : Convert.ToInt32(db.Scalar("SELECT count(*) " + where, query.AgentId, query.Archived, name, user, channel));
            var selected = db.Query($"SELECT payload {where} ORDER BY {order}, id LIMIT $6 OFFSET $7",
                row => row.GetString(0), query.AgentId, query.Archived, name, user, channel,
                query.Limit, query.Offset).ToArray();
            var rows = new List<SessionSnapshot>(selected.Length);
            foreach (string payload in selected)
                rows.Add(SessionRow(db, connection, payload, cancellationToken));
            return new SessionPage(rows.AsReadOnly(), channels.AsReadOnly(), total, counts.Active, counts.Archived)
            {
                ChannelsTruncated = truncated
            };
        }, cancellationToken);
    }

    public SessionSnapshot? GetSession(string agentId, string chatId, CancellationToken cancellationToken = default) =>
        GetSessionAsync(agentId, chatId, cancellationToken).GetAwaiter().GetResult();

    public Task<SessionSnapshot?> GetSessionAsync(string agentId, string chatId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(chatId);
        return ReadMessageSnapshot((db, connection) => SessionRow(db, connection, agentId, chatId, cancellationToken),
            cancellationToken);
    }

    private static SessionSnapshot? SessionRow(Database db, SqliteConnection connection, string agentId, string chatId,
        CancellationToken token) =>
        db.Scalar("SELECT payload FROM chats WHERE agent_id = $1 AND id = $2", agentId, chatId) is string value
            ? SessionRow(db, connection, value, token) : null;
}
