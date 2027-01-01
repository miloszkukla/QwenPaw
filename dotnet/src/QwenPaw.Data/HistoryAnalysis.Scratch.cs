using System.Text;
using System.Text.Json;

namespace QwenPaw.Data;

public sealed partial class HistoryAnalysis
{
    private sealed record Inspection(string Op, string? Table = null, int? Offset = null);

    // TableWriter creates scratch columns without declared types, keys or null constraints.
    private static string Schema(string table, IEnumerable<string> names, int? next) =>
        JsonSerializer.Serialize(new
        {
            table, columns = names.Select(name => new { name, type = "", notnull = false, pk = false }),
            next_offset = next
        }, Wire);

    private string Inspect(JsonElement args, CancellationToken token)
    {
        var request = args.Deserialize<Inspection>(Wire) ?? throw new JsonException();
        if (pageBytes is < 512 or > 100000) throw new ArgumentException("Choose a valid recall page size.");
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            history.RequireAnalysisAccess();
            var names = _scratch.Keys.Order(StringComparer.Ordinal).ToArray();
            if (request is { Op: "tables", Table: null, Offset: null })
                return JsonSerializer.Serialize(new { tables = names }, Wire);
            if (request is { Op: "digest", Table: null, Offset: null })
            {
                string Digest(bool details) => JsonSerializer.Serialize(new
                {
                    tables = names.Select(name => new
                    {
                        name, rows = _scratch[name].Rows.Length,
                        columns = details ? _scratch[name].Columns : null
                    }),
                    truncated = !details
                }, Wire);
                var digest = Digest(true);
                return Encoding.UTF8.GetByteCount(digest) <= pageBytes ? digest : Digest(false);
            }
            if (request is not { Op: "schema", Table.Length: > 0 and <= 31 } ||
                !_scratch.TryGetValue(request.Table, out var saved))
                throw new ArgumentException("Use tables, digest or schema with a saved table name from this turn.");

            int offset = request.Offset ?? 0;
            if (offset < 0 || offset >= saved.Columns.Length)
                throw new ArgumentException("Use the next_offset returned by schema.");
            for (int count = saved.Columns.Length - offset; count > 0; count /= 2)
            {
                int end = offset + count;
                var page = Schema(request.Table, saved.Columns.Skip(offset).Take(count),
                    end < saved.Columns.Length ? end : null);
                if (Encoding.UTF8.GetByteCount(page) <= pageBytes) return page;
            }
            throw new DataAnalysisException(DataFailure.Limit, "Use shorter aliases for the saved columns.");
        }
    }
}
