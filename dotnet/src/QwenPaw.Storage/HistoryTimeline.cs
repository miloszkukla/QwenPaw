using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    /// <summary>Newest first, from one snapshot. Do not copy transcript text or base64 into the history index.</summary>
    public IEnumerable<HistoryPoint> Timeline(string chatId)
    {
        var path = Read(_ => _connection.DataSource);
        RejectDatabaseLinks(path);
        using var snapshot = Database.Open(path, Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly);
        const string sql = """
            SELECT seq, json_extract(payload, '$.CreatedAt'), json_extract(payload, '$.Role'),
                json_extract(payload, '$.ContextTag'), coalesce(json_extract(payload, '$.IsPartial'), 0)
            FROM messages WHERE chat_id = $1 ORDER BY seq DESC
            """;
        foreach (var entry in new Database(snapshot).Query(sql, row => new HistoryPoint(row.GetInt64(0),
            row.GetDateTimeOffset(1), ChatMessage.IsUserRequest(Enum.Parse<Role>(row.GetString(2)),
                row.IsDBNull(3) ? null : row.GetString(3)), row.GetBoolean(4)), chatId))
            yield return entry;
    }
}
