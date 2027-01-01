using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

namespace QwenPaw.Data;

/// <summary>One turn's read-only SQL surface. Only projected rows and explicit scratch results enter SQLite.</summary>
public sealed partial class HistoryAnalysis(RecallHistory history, int pageBytes = 12000)
{
    public const string Name = "recall_history_sql";
    private const int MaxScratchTables = 4;
    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, MaxDepth = 4
    };
    private sealed record Query(string Sql, string? SessionId = null, long? Lo = null, long? Hi = null,
        string? SaveAs = null, int MaxRows = 50);
    private readonly Dictionary<string, DataResult> _scratch = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public static ToolDefinition Definition { get; } = new(Name,
        "Run one read-only SQLite SELECT over history(seq, session_id, created_at, role, kind, content, " +
        "content_bytes, clipped, tool_name, tool_call_id, is_error) for this agent's local chats. " +
        "Excludes active turn, recall tools and partial rows. Content is an 8192-byte preview. Use recall_history for exact text. " +
        "Optional session_id, lo and hi restrict input. Use save_as to retain up to four complete results for this turn. " +
        "Instead of sql, use op=tables to list saved names, op=digest for row counts and columns, or op=schema with table " +
        "to inspect one saved table. For more columns pass next_offset as offset.",
        """
        {"type":"object","properties":{
          "sql":{"type":"string","maxLength":8192},"session_id":{"type":"string"},
          "lo":{"type":"integer","minimum":1},"hi":{"type":"integer","minimum":1},
          "max_rows":{"type":"integer","minimum":1,"maximum":100},
          "save_as":{"type":"string","pattern":"^[a-zA-Z][a-zA-Z0-9_]{0,30}$"},
          "op":{"type":"string","enum":["tables","schema","digest"]},
          "table":{"type":"string","maxLength":31},"offset":{"type":"integer","minimum":0,"maximum":63}
        },"additionalProperties":false}
        """);

    public ToolBinding Bind() => new(Definition, ExecuteAsync);

    public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken token) => Task.Run(() =>
    {
        ChatMessage Reply(string text, bool error = false) =>
            new(Role.Tool, text, ToolCallId: call.Id, ToolName: Name, IsError: error);
        try
        {
            if (call.Name != Name || call.Arguments.Length > 32768)
                throw new ArgumentException("Supply one bounded history query.");
            var args = JsonElement.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            if (args.ValueKind != JsonValueKind.Object) throw new JsonException();
            if (args.TryGetProperty("op", out _))
                return Reply(Inspect(args, token));
            var query = args.Deserialize<Query>(Wire)
                ?? throw new ArgumentException("Supply the history query.");
            return Reply(Read(query, false, token));
        }
        catch (Exception ex) when (ex is ArgumentException or DataAnalysisException or JsonException or SqliteException
            or InvalidDataException or UnauthorizedAccessException)
        {
            string reason = ex is JsonException or SqliteException ? "Check the history query and argument types." : ex.Message;
            return Reply("RECALL FAILED — " + reason, true);
        }
    }, token);

    /// <summary>A user-initiated read may inspect the newest completed turn.</summary>
    public string ReadForDisplay(string sql, string? sessionId = null, long? lo = null, long? hi = null,
        bool includeCurrentTurn = false, CancellationToken token = default) =>
        Read(new(sql, sessionId, lo, hi), includeCurrentTurn, token);

    private string Read(Query query, bool includeCurrentTurn, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(query.Sql);
        if (query.MaxRows is < 1 or > 100 || query.Sql.Length > Limits.SqlLength ||
            query.SessionId is { Length: > 512 } || pageBytes is < 512 or > 100000)
            throw new ArgumentException("Choose a shorter query, 1–100 result rows and a valid session.");
        lock (_gate)
        {
            if (query.SaveAs is { } name && (name.Length is < 1 or > 31 || !char.IsAsciiLetter(name[0]) ||
                name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
                name.Equals("history", StringComparison.OrdinalIgnoreCase) || name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)
                || _scratch.Count >= MaxScratchTables || _scratch.ContainsKey(name)))
                throw new ArgumentException("Use a new simple table name. Four scratch results are allowed per turn.");
            var (snapshot, schema) = Project(query, includeCurrentTurn, token);
            var result = new Analysis(schema).Run(snapshot, query.Sql, query.MaxRows, token);
            if (query.SaveAs != null && result.Trace.Truncated)
                throw new ArgumentException("Scratch tables require complete results. Narrow the query or add LIMIT.");
            string Render(int count) => JsonSerializer.Serialize(new
            {
                columns = result.Columns, rows = result.Rows.Take(count), saved_as = query.SaveAs,
                result_rows = result.Rows.Length, truncated = result.Trace.Truncated || count < result.Rows.Length
            }, Wire);
            int shown = result.Rows.Length;
            string output = Render(shown);
            while (Encoding.UTF8.GetByteCount(output) > pageBytes && shown > 0)
                output = Render(shown /= 2);
            if (Encoding.UTF8.GetByteCount(output) > pageBytes || shown == 0 && result.Rows.Length != 0 && query.SaveAs == null)
                throw new DataAnalysisException(DataFailure.Limit, "Use shorter aliases or substr(content, 1, 200).");
            token.ThrowIfCancellationRequested();
            if (query.SaveAs != null)
            {
                // A failed save must not make every later projection of this turn unreadable.
                foreach (var column in result.Columns)
                {
                    Limits.Name(column);
                    if (Encoding.UTF8.GetByteCount(Schema(query.SaveAs, [column], null)) > pageBytes)
                        throw new DataAnalysisException(DataFailure.Limit, "Use shorter aliases for the saved columns.");
                }
                foreach (var row in result.Rows) TableWriter.ValidateValues(row.Select(ConvertValue).ToArray());
                _scratch.Add(query.SaveAs, result);
            }
            return output;
        }
    }

    private (byte[], DataSetInfo) Project(Query query, bool includeCurrentTurn, CancellationToken token)
    {
        using var buffer = new DataDatabase(null, false, token);
        var tables = new List<DataTableInfo>();
        using (var table = new TableWriter(buffer, "history",
        [
            new("seq", "INTEGER", false), new("session_id", "TEXT", false), new("created_at", "TEXT", false),
            new("role", "TEXT", false), new("kind", "TEXT", false), new("content", "TEXT", false),
            new("content_bytes", "INTEGER", false), new("clipped", "INTEGER", false),
            new("tool_name", "TEXT", true), new("tool_call_id", "TEXT", true), new("is_error", "INTEGER", false)
        ]))
        {
            long bytes = 0;
            foreach (var (chat, row, kind) in history.AnalysisRows(query.SessionId, query.Lo, query.Hi, includeCurrentTurn, token))
            {
                var message = row.Message;
                var text = message.Text;
                int length = TextBounds.Utf8Prefix(text, 8192);
                bool clipped = length < text.Length || text.AsSpan(0, length).Contains('\0');
                var tool = message.ToolCalls is [var single] ? single : null;
                if ((bytes += length + chat.SessionId.Length) > Limits.SourceBytes)
                    throw new DataAnalysisException(DataFailure.Limit, "Narrow history with session_id, lo or hi.");
                table.Insert([row.Seq, chat.SessionId, message.CreatedAt.UtcDateTime.ToString("O"),
                    message.Role.ToString().ToLowerInvariant(), kind, text[..length].Replace('\0', '\uFFFD'),
                    (long)Encoding.UTF8.GetByteCount(text), clipped ? 1L : 0L,
                    message.ToolName ?? tool?.Name, message.ToolCallId ?? tool?.Id, message.IsError ? 1L : 0L]);
            }
            tables.Add(table.Describe());
        }
        foreach (var (name, data) in _scratch)
        {
            using var table = new TableWriter(buffer, name, data.Columns.Select(c => new DataColumn(c, "", true)).ToArray());
            foreach (var row in data.Rows) table.Insert(row.Select(ConvertValue).ToArray());
            tables.Add(table.Describe());
        }
        return (buffer.Snapshot(), new("history", DataKind.Sqlite, null, DateTimeOffset.UtcNow, "", "", [.. tables], []));
    }

    private static object? ConvertValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number when value.TryGetInt64(out long n) => n,
        JsonValueKind.Number => value.GetDouble(),
        _ => throw new DataAnalysisException(DataFailure.Query)
    };
}
