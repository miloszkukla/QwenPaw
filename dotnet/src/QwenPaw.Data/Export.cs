using System.Net;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Data;

public sealed partial class DataWorkspace
{
    /// <summary>Create an artifact from the saved result. The host chooses where to deliver the bytes.</summary>
    public Task<DataArtifact> ExportAsync(string id, string resultId, DataFormat format,
        string? x = null, string? y = null, CancellationToken cancellationToken = default) => RunAsync(() =>
    {
        var result = ReadResult(ReadInfo(id, cancellationToken).Info, resultId, cancellationToken);
        string name = id + "-" + result.Trace.Id[..12];
        var artifact = format switch
        {
            DataFormat.Csv => new DataArtifact(name + ".csv", "text/csv", Csv(result)),
            DataFormat.Json => new DataArtifact(name + ".json", "application/json",
                JsonSerializer.SerializeToUtf8Bytes(result, Limits.Json)),
            DataFormat.Markdown => new DataArtifact(name + ".md", "text/markdown", Markdown(result)),
            DataFormat.Bar or DataFormat.Line => new DataArtifact(name + (format == DataFormat.Bar ? "-bar.svg" : "-line.svg"),
                "image/svg+xml", Chart.Draw(result, format, x, y)),
            _ => throw new DataAnalysisException(DataFailure.InvalidRequest)
        };
        cancellationToken.ThrowIfCancellationRequested();
        return artifact;
    }, cancellationToken);

    private static byte[] Csv(DataResult result)
    {
        static string Escape(string value)
        {
            // Keep spreadsheet controls inert, including when a user supplies a formula as a column alias.
            var start = value.AsSpan().TrimStart();
            if (value.Length > 0 && value[0] is '\t' or '\r' or '\n' ||
                !start.IsEmpty && start[0] is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠' or '\uFEFF')
                value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        var csv = new StringBuilder();
        csv.AppendJoin(',', result.Columns.Select(Escape)).Append("\r\n");
        foreach (var row in result.Rows)
        {
            csv.AppendJoin(',', row.Select(cell => cell.ValueKind switch
            {
                JsonValueKind.Null => "",
                JsonValueKind.String => Escape(cell.GetString()!),
                _ => cell.GetRawText()
            })).Append("\r\n");
        }
        return Encoding.UTF8.GetBytes(csv.ToString());
    }

    private static byte[] Markdown(DataResult result)
    {
        static string Escape(string value)
        {
            var escaped = new StringBuilder();
            foreach (char c in WebUtility.HtmlEncode(value).ReplaceLineEndings(" "))
            {
                if (c is '\\' or '|' or '*' or '_' or '[' or ']' or '`' or '~' or '!')
                    escaped.Append('\\');
                escaped.Append(c);
            }
            return escaped.ToString();
        }

        var trace = result.Trace;
        var body = new StringBuilder();
        body.AppendLine("# Analysis of " + Escape(trace.DatasetId)).AppendLine();
        body.AppendLine($"Saved {trace.CreatedAt:O} with {trace.RowCount} rows.");
        if (trace.Truncated)
            body.AppendLine().AppendLine("**Partial result. The query reached the row or byte limit.**");
        body.AppendLine().Append("| ").AppendJoin(" | ", result.Columns.Select(Escape)).AppendLine(" |");
        body.Append('|').AppendLine(string.Concat(Enumerable.Repeat(" --- |", result.Columns.Length)));
        foreach (var row in result.Rows)
            body.Append("| ").AppendJoin(" | ", row.Select(cell =>
                cell.ValueKind == JsonValueKind.Null ? "*null*" : Escape(cell.ToString()))).AppendLine(" |");
        body.AppendLine().AppendLine("## Evidence").AppendLine();
        body.AppendLine($"- Result `{trace.Id}`");
        body.AppendLine($"- Dataset revision `{trace.Revision}`");
        body.AppendLine($"- Source SHA-256 `{trace.SourceSha256}`");
        body.AppendLine($"- Row limit {trace.MaxRows}");
        foreach (var read in trace.Reads)
            body.AppendLine("- Read " + Escape(read.Table) + " (" + (read.Columns.Length == 0 ? "row count" :
                string.Join(", ", read.Columns.Select(Escape))) + ")");
        body.AppendLine().AppendLine("## Query").AppendLine();
        foreach (string line in trace.Sql.ReplaceLineEndings("\n").Split('\n'))
            body.Append("    ").AppendLine(line);
        return Encoding.UTF8.GetBytes(body.ToString());
    }
}