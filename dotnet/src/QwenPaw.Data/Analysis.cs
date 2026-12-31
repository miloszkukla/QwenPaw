using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SQLitePCL;

namespace QwenPaw.Data;

internal sealed class Analysis(DataSetInfo info)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase)
    {
        "abs", "avg", "coalesce", "count", "date", "datetime", "dense_rank", "first_value", "glob",
        "group_concat", "ifnull", "iif", "instr", "julianday", "lag", "last_value", "lead", "length",
        "like", "lower", "ltrim", "max", "min", "ntile", "nullif", "percent_rank", "rank", "round",
        "row_number", "rtrim", "strftime", "substr", "substring", "sum", "time", "total", "trim",
        "typeof", "unixepoch", "upper"
    };
    private readonly Dictionary<string, HashSet<string>> _reads = new(StringComparer.Ordinal);

    private int Authorize(object state, int action, string? first, string? second, string? database, string? source)
    {
        if (action == raw.SQLITE_SELECT)
            return raw.SQLITE_OK;
        if (action == raw.SQLITE_FUNCTION && second != null && Functions.Contains(second))
            return raw.SQLITE_OK;
        if (action != raw.SQLITE_READ || database is not (null or "main") || first == null || second == null)
            return raw.SQLITE_DENY;
        var table = Array.Find(info.Tables, t => t.Name == first);
        if (table == null || second.Length != 0 && !Array.Exists(table.Columns, c => c.Name == second))
            return raw.SQLITE_DENY;
        if (!_reads.TryGetValue(first, out var columns))
            _reads[first] = columns = new(StringComparer.Ordinal);
        if (second.Length != 0)
            columns.Add(second);
        return raw.SQLITE_OK;
    }

    internal DataResult Run(byte[] image, string sql, int maxRows, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(sql) || sql.Length > Limits.SqlLength || sql.Contains('\0') ||
            maxRows is < 1 or > Limits.ResultRows)
            throw new DataAnalysisException(DataFailure.InvalidRequest);
        sql = sql.Trim();
        if (!sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && !sql.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
            throw new DataAnalysisException(DataFailure.Query);
        long start = Stopwatch.GetTimestamp();
        using var database = new DataDatabase(image, true, token);
        database.Execute("SELECT 1 FROM sqlite_schema LIMIT 0;");
        var handle = database.Native;
        if (raw.sqlite3_set_authorizer(handle, (strdelegate_authorizer)Authorize, this) != raw.SQLITE_OK)
            throw new DataAnalysisException(DataFailure.Storage);
        using var interrupt = token.Register(static value => raw.sqlite3_interrupt((sqlite3)value!), handle);
        int status = raw.sqlite3_prepare_v3(handle, sql, raw.SQLITE_PREPARE_NO_VTAB, out var statement, out string tail);
        using (statement)
        {
            database.Check();
            if (status != raw.SQLITE_OK || statement == null || !string.IsNullOrWhiteSpace(tail) ||
                raw.sqlite3_stmt_readonly(statement) == 0 || raw.sqlite3_stmt_isexplain(statement) != 0 ||
                raw.sqlite3_bind_parameter_count(statement) != 0 || _reads.Count == 0)
                throw new DataAnalysisException(DataFailure.Query);
            var columns = Enumerable.Range(0, raw.sqlite3_column_count(statement))
                .Select(i => raw.sqlite3_column_name(statement, i).utf8_to_string()).ToArray();
            if (columns.Length is 0 or > Limits.Columns || columns.Any(c => string.IsNullOrWhiteSpace(c) || c.Length > 128 ||
                c.Any(char.IsControl)) || columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Length)
                throw new DataAnalysisException(DataFailure.Query, "Give each result column a short, distinct alias.");
            var rows = new List<JsonElement[]>();
            int bytes = 0;
            bool truncated = false;
            while (true)
            {
                status = raw.sqlite3_step(statement);
                database.Check();
                if (status == raw.SQLITE_DONE)
                    break;
                if (status != raw.SQLITE_ROW)
                    throw new DataAnalysisException(status is raw.SQLITE_TOOBIG or raw.SQLITE_INTERRUPT
                        ? DataFailure.Limit : DataFailure.Query);
                if (rows.Count == maxRows)
                {
                    truncated = true;
                    break;
                }
                var values = new object?[columns.Length];
                for (int i = 0; i < columns.Length; i++)
                    values[i] = Value(statement, i);
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(values);
                if ((bytes += json.Length + 1) > Limits.ResultBytes - 32768)
                {
                    if (rows.Count == 0)
                        throw new DataAnalysisException(DataFailure.Limit);
                    truncated = true;
                    break;
                }
                rows.Add(JsonElement.Parse(json).EnumerateArray().ToArray());
            }
            var reads = _reads.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new DataRead(pair.Key, pair.Value.Order(StringComparer.Ordinal).ToArray())).ToArray();
            var trace = new DataTrace(Guid.NewGuid().ToString("N"), info.Id, info.Revision, info.SourceSha256, sql,
                DateTimeOffset.UtcNow, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds, maxRows, rows.Count,
                truncated, reads);
            return new(trace, columns, rows.ToArray());
        }
    }

    private static object? Value(sqlite3_stmt statement, int i)
    {
        switch (raw.sqlite3_column_type(statement, i))
        {
            case raw.SQLITE_NULL: return null;
            case raw.SQLITE_INTEGER: return raw.sqlite3_column_int64(statement, i);
            case raw.SQLITE_FLOAT:
                double number = raw.sqlite3_column_double(statement, i);
                if (!double.IsFinite(number))
                    throw new DataAnalysisException(DataFailure.Query, "Return only finite numbers or nulls.");
                return number;
            case raw.SQLITE_TEXT:
                var bytes = raw.sqlite3_column_blob(statement, i);
                if (bytes.Length > Limits.TextBytes || bytes.Contains((byte)0))
                    throw new DataAnalysisException(DataFailure.Limit);
                return Utf8.GetString(bytes);
            default: throw new DataAnalysisException(DataFailure.Query, "Return numbers, text or nulls.");
        }
    }
}