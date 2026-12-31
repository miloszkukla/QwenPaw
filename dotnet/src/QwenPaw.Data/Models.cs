using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenPaw.Data;

public enum DataKind { Csv, Sqlite }
public enum DataFormat { Csv, Json, Markdown, Bar, Line }
public enum DataFailure { InvalidRequest, UnsafeSource, Missing, Conflict, Import, Limit, Query, Storage, Chart }

public sealed class DataAnalysisException : Exception
{
    public DataFailure Failure { get; }

    internal DataAnalysisException(DataFailure failure, string? detail = null) : base(detail ?? (failure switch
    {
        DataFailure.UnsafeSource => "Choose a regular local file without symbolic links, sidecars or an active write journal.",
        DataFailure.Missing => "The selected dataset or result is unavailable.",
        DataFailure.Conflict => "The dataset already exists or its selection changed. Check the current selection.",
        DataFailure.Import => "Check the file format, selected tables, column names and data types.",
        DataFailure.Limit => "The data or query exceeds a size, time or work limit. Narrow the selection.",
        DataFailure.Query => "Use one read-only SELECT on the selected tables with supported functions and unique output names.",
        DataFailure.Storage => "The local data store is unavailable or damaged.",
        DataFailure.Chart => "Choose two distinct result columns, a label and a finite number, for 1 to 100 rows.",
        _ => "Check the dataset ID, arguments and row limit."
    })) => Failure = failure;
}

public sealed record DataColumn(string Name, string Type, bool Nullable, int PrimaryKey = 0);
public sealed record DataTableInfo(string Name, int RowCount, DataColumn[] Columns);
public sealed record DataRelationship(string Table, string[] Columns, string ReferencedTable, string[] ReferencedColumns);
public sealed record DataSetInfo(string Id, DataKind Kind, string? Description, DateTimeOffset ImportedAt,
    string Revision, string SourceSha256, DataTableInfo[] Tables, DataRelationship[] Relationships);

public sealed record DataRead(string Table, string[] Columns);
public sealed record DataTrace(string Id, string DatasetId, string Revision, string SourceSha256, string Sql,
    DateTimeOffset CreatedAt, long DurationMilliseconds, int MaxRows, int RowCount, bool Truncated, DataRead[] Reads);
public sealed record DataResult(DataTrace Trace, string[] Columns, JsonElement[][] Rows)
{
    [JsonIgnore] public string Id => Trace.Id;
}

public sealed record DataArtifact(string FileName, string MediaType, byte[] Content);

internal static class Limits
{
    internal const int SourceBytes = 16 * 1024 * 1024;
    internal const int SnapshotBytes = 32 * 1024 * 1024;
    internal const int SchemaBytes = 512 * 1024;
    internal const int Tables = 16;
    internal const int Columns = 64;
    internal const int Rows = 100_000;
    internal const int Cells = 500_000;
    internal const int TextBytes = 16 * 1024;
    internal const int ResultRows = 500;
    internal const int ResultBytes = 256 * 1024;
    internal const int SqlLength = 8192;
    internal const int History = 64;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal static bool IsId(string? value) => value is { Length: > 0 and <= 64 } &&
        char.IsAsciiLetterOrDigit(value[0]) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static string Name(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl) || value != value.Trim())
            throw new DataAnalysisException(DataFailure.Import, "Use nonempty, distinct column and table names up to 128 characters.");
        return value;
    }

    internal static string Quote(string value) => "\"" + Name(value).Replace("\"", "\"\"") + "\"";
}