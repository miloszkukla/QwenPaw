using System.Globalization;
using System.Text;

namespace QwenPaw.Data;

internal static class CsvImport
{
    internal static ImportedData Read(byte[] input, CancellationToken token)
    {
        string csv = new UTF8Encoding(false, true).GetString(input);
        if (csv.Length == 0 || csv.Contains('\0'))
            throw new DataAnalysisException(DataFailure.Import);
        int start = csv[0] == '\uFEFF' ? 1 : 0;
        var header = ParseRow(csv, ref start, token);
        if (header.Count == 0)
            throw new DataAnalysisException(DataFailure.Import);
        var names = header.Select(value => Limits.Name(value ?? "")).ToArray();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new DataAnalysisException(DataFailure.Import, "Give each CSV column a unique name.");
        var rows = new List<string?[]>();
        var types = new string?[names.Length];
        var nullable = new bool[names.Length];
        var needsIntegerPrecision = new bool[names.Length];
        while (start < csv.Length)
        {
            token.ThrowIfCancellationRequested();
            var fields = ParseRow(csv, ref start, token);
            if (fields.Count != names.Length)
                throw new DataAnalysisException(DataFailure.Import, "Every CSV record must match the header width.");
            if (rows.Count >= Limits.Rows || (long)(rows.Count + 1) * names.Length > Limits.Cells)
                throw new DataAnalysisException(DataFailure.Limit);
            for (int i = 0; i < fields.Count; i++)
            {
                if (fields[i] is not { } value)
                {
                    nullable[i] = true;
                    continue;
                }
                string kind = Infer(value);
                if (kind == "INTEGER" && value.Length >= 16 &&
                    long.Parse(value, CultureInfo.InvariantCulture) is < -9007199254740992L or > 9007199254740992L)
                    needsIntegerPrecision[i] = true;
                if (types[i] == null)
                    types[i] = kind;
                else if (types[i] != kind)
                    types[i] = types[i] == "TEXT" || kind == "TEXT" ? "TEXT" : "REAL";
                if (types[i] == "REAL" && needsIntegerPrecision[i])
                    types[i] = "TEXT";
            }
            rows.Add(fields.ToArray());
        }
        var columns = names.Select((name, i) => new DataColumn(name, types[i] ?? "TEXT", nullable[i])).ToArray();
        using var target = new DataDatabase(null, false, token);
        target.Execute("BEGIN;");
        using var table = new TableWriter(target, "records", columns);
        object?[] values = new object?[names.Length];
        foreach (var row in rows)
        {
            for (int i = 0; i < row.Length; i++)
                values[i] = row[i] == null ? null : types[i] switch
                {
                    "INTEGER" => long.Parse(row[i]!, CultureInfo.InvariantCulture),
                    "REAL" => double.Parse(row[i]!, CultureInfo.InvariantCulture),
                    _ => row[i]
                };
            table.Insert(values);
        }
        target.Execute("COMMIT;");
        return new(target.Snapshot(), [table.Describe()], []);
    }

    private static string Infer(string value)
    {
        if (value.Length is 0 or > 32 || value != value.Trim() || value[0] == '+')
            return "TEXT";
        var magnitude = value.AsSpan(value[0] == '-' ? 1 : 0);
        if (magnitude.Length > 1 && magnitude[0] == '0' && char.IsAsciiDigit(magnitude[1]))
            return "TEXT";
        if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            return "INTEGER";
        if (value.Count(char.IsAsciiDigit) > 15 || !value.AsSpan().ContainsAny('.', 'e', 'E'))
            return "TEXT";
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && double.IsFinite(n)
            ? "REAL" : "TEXT";
    }

    private static List<string?> ParseRow(string csv, ref int index, CancellationToken token)
    {
        var fields = new List<string?>();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (fields.Count == Limits.Columns)
                throw new DataAnalysisException(DataFailure.Limit);
            bool quoted = index < csv.Length && csv[index] == '"';
            if (quoted)
                index++;
            var field = new StringBuilder();
            bool closed = false;
            while (index < csv.Length)
            {
                char c = csv[index];
                if (!quoted && c is ',' or '\n' or '\r')
                    break;
                index++;
                if (c == '"')
                {
                    if (!quoted)
                        throw new DataAnalysisException(DataFailure.Import);
                    if (index >= csv.Length || csv[index] != '"')
                    {
                        closed = true;
                        break;
                    }
                    index++;
                }
                field.Append(c);
                if (field.Length > Limits.TextBytes)
                    throw new DataAnalysisException(DataFailure.Limit);
            }
            if (quoted && !closed)
                throw new DataAnalysisException(DataFailure.Import, "Close every quoted field in the CSV file.");
            fields.Add(!quoted && field.Length == 0 ? null : field.ToString());
            if (index == csv.Length)
                return fields;
            switch (csv[index++])
            {
                case ',': continue;
                case '\r':
                    if (index < csv.Length && csv[index] == '\n')
                        index++;
                    return fields;
                case '\n': return fields;
                default: throw new DataAnalysisException(DataFailure.Import);
            }
        }
    }
}