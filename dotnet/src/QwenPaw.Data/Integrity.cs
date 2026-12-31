using System.Text;
using System.Text.Json;

namespace QwenPaw.Data;

public sealed partial class DataWorkspace
{
    /// <summary>Inspect a stable snapshot and its saved results without altering files or executing saved queries.</summary>
    public Task ValidateAsync(string id, CancellationToken cancellationToken = default) => RunAsync(() =>
    {
        var manifest = ReadInfo(id, cancellationToken);
        var info = manifest.Info;
        string folder = Dataset(id);
        var files = Directory.EnumerateFileSystemEntries(folder).Take(Limits.History + 3).ToArray();
        Require(files.Length <= Limits.History + 2 && files.All(path => DataFiles.Regular(path) &&
            (Path.GetFileName(path) is "schema.qpd" or "tables.qpd" || IsResult(path))));
        ValidateInfo(info);
        var image = DataFiles.Stored(Path.Combine(folder, "tables.qpd"), Limits.SnapshotBytes, cancellationToken);
        Require(Hash(image) == manifest.ImageHash);
        VerifyImage(info, image, cancellationToken);
        foreach (var path in files.Where(IsResult))
        {
            var result = ReadResult(info, Path.GetFileNameWithoutExtension(path), cancellationToken);
            ValidateResult(info, result);
        }
        return true;
    }, cancellationToken, validateOnly: true);

    private static void Require(bool valid)
    {
        if (!valid)
            throw new DataAnalysisException(DataFailure.Storage);
    }

    private static void ValidateInfo(DataSetInfo info)
    {
        Require(info.SourceSha256.Length == 64 && info.SourceSha256.All(char.IsAsciiHexDigit) &&
            info.Description is not { Length: > 4096 } && info.Description?.Contains('\0') != true &&
            info.Tables.Length is > 0 and <= Limits.Tables && info.Relationships.Length <= 64 &&
            info.Tables.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == info.Tables.Length);
        if (info.Kind == DataKind.Csv)
            Require(info.Tables.Length == 1 && info.Tables[0].Name == "records" && info.Relationships.Length == 0);
        int rows = 0, cells = 0;
        foreach (var table in info.Tables)
        {
            Limits.Name(table.Name);
            Require(table.RowCount is >= 0 and <= Limits.Rows && table.Columns.Length is > 0 and <= Limits.Columns &&
                table.Columns.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == table.Columns.Length);
            rows += table.RowCount;
            cells += table.RowCount * table.Columns.Length;
            foreach (var column in table.Columns)
            {
                Limits.Name(column.Name);
                Require(column.Type is "TEXT" or "INTEGER" or "NUMERIC" or "REAL" or "MIXED" &&
                    column.PrimaryKey >= 0 && column.PrimaryKey <= table.Columns.Length);
            }
            int[] key = table.Columns.Select(c => c.PrimaryKey).Where(k => k > 0).Order().ToArray();
            Require(key.SequenceEqual(Enumerable.Range(1, key.Length)));
        }
        Require(rows <= Limits.Rows && cells <= Limits.Cells);
        foreach (var link in info.Relationships)
            Require(link.Columns.Length is > 0 and <= Limits.Columns && link.Columns.Length == link.ReferencedColumns.Length &&
                Contains(info, link.Table, link.Columns) && Contains(info, link.ReferencedTable, link.ReferencedColumns));
    }

    private static bool Contains(DataSetInfo info, string table, string[] columns) =>
        Array.Find(info.Tables, t => t.Name == table) is { } item &&
        columns.All(name => Array.Exists(item.Columns, column => column.Name == name));

    private static void VerifyImage(DataSetInfo info, byte[] image, CancellationToken token)
    {
        using var source = new DataDatabase(image, false, token);
        var tables = info.Tables.ToDictionary(t => t.Name, t => TableWriter.Declaration(t.Name, t.Columns));
        var indexes = new List<string>();
        static string Index(string name, string[] columns) =>
            $" ON {Limits.Quote(name)}({string.Join(',', columns.Select(Limits.Quote))})";
        foreach (var table in info.Tables)
        {
            var keys = table.Columns.Where(c => c.PrimaryKey > 0).OrderBy(c => c.PrimaryKey).Select(c => c.Name).ToArray();
            if (keys.Length > 0)
                indexes.Add(Index(table.Name, keys));
        }
        foreach (var link in info.Relationships)
            indexes.Add(Index(link.Table, link.Columns));

        using var command = source.Connection.CreateCommand();
        command.CommandText = "SELECT type, name, sql FROM main.sqlite_schema";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                source.Check();
                string type = reader.GetString(0), name = reader.GetString(1), sql = reader.GetString(2);
                if (type == "table")
                {
                    Require(tables.Remove(name, out var expected) && sql == expected);
                    continue;
                }
                string prefix = "CREATE INDEX " + name;
                Require(type == "index" && name.StartsWith("idx_", StringComparison.Ordinal) &&
                    Guid.TryParseExact(name[4..], "N", out _) && sql.StartsWith(prefix, StringComparison.Ordinal) &&
                    indexes.Remove(sql[prefix.Length..]));
            }
        }
        Require(tables.Count == 0 && indexes.Count == 0);
        command.CommandText = "PRAGMA quick_check(1)";
        Require(command.ExecuteScalar() is "ok");
        foreach (var table in info.Tables)
        {
            command.CommandText = "SELECT * FROM main." + Limits.Quote(table.Name);
            using var reader = command.ExecuteReader();
            int rows = 0;
            var values = new object[table.Columns.Length];
            while (reader.Read())
            {
                source.Check();
                Require(++rows <= table.RowCount && reader.GetValues(values) == values.Length);
                TableWriter.ValidateValues(values);
            }
            Require(rows == table.RowCount);
        }
    }

    private static void ValidateResult(DataSetInfo info, DataResult result)
    {
        var trace = result.Trace;
        Require(trace.MaxRows is > 0 and <= Limits.ResultRows && result.Rows.Length <= trace.MaxRows &&
            trace.Sql.Length is > 0 and <= Limits.SqlLength && !trace.Sql.Contains('\0') && trace.DurationMilliseconds >= 0 &&
            trace.Reads.Length is > 0 and <= Limits.Tables && trace.Reads.All(read => Contains(info, read.Table, read.Columns)));
        Require(result.Columns.Length is > 0 and <= Limits.Columns &&
            result.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() == result.Columns.Length &&
            result.Columns.All(c => !string.IsNullOrWhiteSpace(c) && c.Length <= 128 && !c.Any(char.IsControl)));
        foreach (var value in result.Rows.SelectMany(row => row))
            Require(value.ValueKind switch
            {
                JsonValueKind.Null => true,
                JsonValueKind.Number => value.TryGetDouble(out double n) && double.IsFinite(n),
                JsonValueKind.String => value.GetString() is { } text && !text.Contains('\0') &&
                    Encoding.UTF8.GetByteCount(text) <= Limits.TextBytes,
                _ => false
            });
    }
}