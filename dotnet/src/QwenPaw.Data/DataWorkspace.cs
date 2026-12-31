using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace QwenPaw.Data;

/// <summary>One agent's private local snapshots and bounded query history. Only the host can import or remove data.</summary>
public sealed partial class DataWorkspace
{
    private sealed record Manifest(string AgentId, DataSetInfo Info, string ImageHash);
    private readonly string _root;
    private readonly string _directory;
    private readonly Dictionary<string, string>? _selection;
    public string AgentId { get; }

    public DataWorkspace(string privateRoot, string agentId)
    {
        if (!Limits.IsId(agentId))
            throw new DataAnalysisException(DataFailure.InvalidRequest);
        AgentId = agentId;
        _root = DataFiles.Local(privateRoot);
        _directory = Path.Combine(_root, "agent-" + Hash(Encoding.UTF8.GetBytes(agentId)));
    }

    private DataWorkspace(DataWorkspace source, IReadOnlyList<string> ids,
        IReadOnlyDictionary<string, string>? expectedRevisions) : this(source._root, source.AgentId)
    {
        _selection = new(StringComparer.Ordinal);
        foreach (string id in ids)
        {
            string revision = source.ReadInfo(id, default).Info.Revision;
            if (expectedRevisions != null && (!expectedRevisions.Keys.Contains(id, StringComparer.Ordinal) ||
                !expectedRevisions.TryGetValue(id, out var granted) || granted != revision))
                throw new DataAnalysisException(DataFailure.Conflict);
            _selection[id] = revision;
        }
    }

    internal DataWorkspace Select(IReadOnlyList<string> ids, IReadOnlyDictionary<string, string>? expectedRevisions)
    {
        try { return new DataWorkspace(this, ids, expectedRevisions); }
        catch (DataAnalysisException) { throw; }
        catch (Exception) { throw new DataAnalysisException(DataFailure.Storage); }
    }

    public Task<IReadOnlyList<string>> ListTablesAsync(string sourcePath, CancellationToken cancellationToken = default) =>
        RunAsync<IReadOnlyList<string>>(() =>
        {
            var bytes = DataFiles.Source(sourcePath, DataKind.Sqlite, _root, cancellationToken);
            using var source = new DataDatabase(bytes, false, cancellationToken);
            return SqliteImport.Available(source);
        }, cancellationToken, DataFailure.Import);

    public Task<DataSetInfo> ImportCsvAsync(string id, string sourcePath, string? description = null,
        CancellationToken cancellationToken = default) =>
        ImportAsync(id, sourcePath, DataKind.Csv, [], description, cancellationToken);

    public Task<DataSetInfo> ImportSqliteAsync(string id, string sourcePath, IReadOnlyList<string> tables,
        string? description = null, CancellationToken cancellationToken = default) =>
        ImportAsync(id, sourcePath, DataKind.Sqlite, tables?.Take(Limits.Tables + 1).ToArray() ?? [],
            description, cancellationToken);

    private Task<DataSetInfo> ImportAsync(string id, string sourcePath, DataKind kind, string[] tables,
        string? description, CancellationToken token) => RunAsync(() =>
    {
        string folder = Dataset(id);
        if (_selection != null || description is { Length: > 4096 } || description?.Contains('\0') == true)
            throw new DataAnalysisException(DataFailure.InvalidRequest);
        if (DataFiles.DirectoryValid(folder, allowMissing: true))
            throw new DataAnalysisException(DataFailure.Conflict);
        if (Directories().Length >= 64)
            throw new DataAnalysisException(DataFailure.Limit);

        var input = DataFiles.Source(sourcePath, kind, _root, token);
        var data = kind == DataKind.Csv ? CsvImport.Read(input, token) : SqliteImport.Read(input, tables, token);
        var info = new DataSetInfo(id, kind, description, DateTimeOffset.UtcNow, Guid.NewGuid().ToString("N"),
            Hash(input), data.Tables, data.Relationships);
        var manifest = new Manifest(AgentId, info, Hash(data.Image));
        string temporary = Path.Combine(_directory, "import-" + info.Revision);
        DataFiles.CreateDirectory(temporary);
        try
        {
            DataFiles.Save(Path.Combine(temporary, "tables.qpd"), data.Image, Limits.SnapshotBytes, token);
            DataFiles.Save(Path.Combine(temporary, "schema.qpd"),
                JsonSerializer.SerializeToUtf8Bytes(manifest, Limits.Json), Limits.SchemaBytes, token);
            token.ThrowIfCancellationRequested();
            Directory.Move(temporary, folder);
        }
        catch
        {
            File.Delete(Path.Combine(temporary, "schema.qpd"));
            File.Delete(Path.Combine(temporary, "tables.qpd"));
            Directory.Delete(temporary);
            throw;
        }
        return info;
    }, token, DataFailure.Import);

    public Task<IReadOnlyList<DataSetInfo>> ListAsync(CancellationToken cancellationToken = default) =>
        RunAsync<IReadOnlyList<DataSetInfo>>(() =>
        {
            var ids = _selection?.Keys.ToArray() ?? Directories().Select(path => Path.GetFileName(path)[8..]).ToArray();
            return ids.Order(StringComparer.Ordinal).Select(id => ReadInfo(id, cancellationToken).Info).ToArray();
        }, cancellationToken);

    public Task<DataSetInfo> DescribeAsync(string id, CancellationToken cancellationToken = default) =>
        RunAsync(() => ReadInfo(id, cancellationToken).Info, cancellationToken);

    public Task RemoveAsync(string id, CancellationToken cancellationToken = default) => RunAsync(() =>
    {
        if (_selection != null)
            throw new DataAnalysisException(DataFailure.InvalidRequest);
        var info = ReadInfo(id, cancellationToken).Info;
        string folder = Dataset(id);
        var files = Directory.EnumerateFileSystemEntries(folder).Take(Limits.History + 4).ToArray();
        if (files.Length > Limits.History + 3 || files.Any(path => !DataFiles.Regular(path) ||
            Path.GetFileName(path) is not ("schema.qpd" or "tables.qpd") && !IsResult(path)))
            throw new DataAnalysisException(DataFailure.Storage);
        var retired = Path.Combine(_directory, "removed-" + info.Revision);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.Move(folder, retired);
        foreach (var file in files)
            File.Delete(Path.Combine(retired, Path.GetFileName(file)));
        Directory.Delete(retired);
        return true;
    }, cancellationToken);

    public Task<DataResult> QueryAsync(string id, string sql, int maxRows = 100,
        CancellationToken cancellationToken = default) => RunAsync(() =>
    {
        var manifest = ReadInfo(id, cancellationToken);
        var folder = Dataset(id);
        byte[] image = DataFiles.Stored(Path.Combine(folder, "tables.qpd"), Limits.SnapshotBytes, cancellationToken);
        if (Hash(image) != manifest.ImageHash)
            throw new DataAnalysisException(DataFailure.Storage);
        var result = new Analysis(manifest.Info).Run(image, sql, maxRows, cancellationToken);
        var previous = ResultFiles(folder);
        var path = Path.Combine(folder, result.Id + ".qpr");
        DataFiles.Save(path, JsonSerializer.SerializeToUtf8Bytes(result, Limits.Json), Limits.ResultBytes, cancellationToken);
        foreach (var old in previous.OrderByDescending(File.GetLastWriteTimeUtc).Skip(Limits.History - 1))
            File.Delete(old);
        return result;
    }, cancellationToken, DataFailure.Query);

    public Task<IReadOnlyList<DataTrace>> HistoryAsync(string id, CancellationToken cancellationToken = default) =>
        RunAsync<IReadOnlyList<DataTrace>>(() =>
        {
            var info = ReadInfo(id, cancellationToken).Info;
            return ResultFiles(Dataset(id)).Select(path => ReadResult(info, Path.GetFileNameWithoutExtension(path),
                cancellationToken).Trace).OrderByDescending(item => item.CreatedAt).ToArray();
        }, cancellationToken);

    public Task<DataResult> GetResultAsync(string id, string resultId, CancellationToken cancellationToken = default) =>
        RunAsync(() => ReadResult(ReadInfo(id, cancellationToken).Info, resultId, cancellationToken), cancellationToken);

    private string Dataset(string id)
    {
        if (!Limits.IsId(id))
            throw new DataAnalysisException(DataFailure.InvalidRequest);
        if (_selection != null && !_selection.ContainsKey(id))
            throw new DataAnalysisException(DataFailure.Missing);
        return Path.Combine(_directory, "dataset-" + id);
    }

    private string[] Directories() => Directory.EnumerateDirectories(_directory, "dataset-*").Take(65).ToArray();

    private Manifest ReadInfo(string id, CancellationToken token)
    {
        var directory = Dataset(id);
        if (!DataFiles.DirectoryValid(directory, allowMissing: true))
            throw new DataAnalysisException(DataFailure.Missing);
        var bytes = DataFiles.Stored(Path.Combine(directory, "schema.qpd"), Limits.SchemaBytes, token);
        var manifest = JsonSerializer.Deserialize<Manifest>(bytes, Limits.Json);
        if (manifest == null || manifest.AgentId != AgentId || manifest.Info.Id != id ||
            !Guid.TryParseExact(manifest.Info.Revision, "N", out _))
            throw new DataAnalysisException(DataFailure.Storage);
        if (_selection != null && _selection[id] != manifest.Info.Revision)
            throw new DataAnalysisException(DataFailure.Conflict);
        return manifest;
    }

    private static bool IsResult(string path) => Path.GetExtension(path) == ".qpr" &&
        Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _);

    private static string[] ResultFiles(string folder)
    {
        var files = Directory.EnumerateFiles(folder, "*.qpr").Take(Limits.History + 2).ToArray();
        if (files.Length > Limits.History + 1 || files.Any(path => !IsResult(path) || !DataFiles.Regular(path)))
            throw new DataAnalysisException(DataFailure.Storage);
        return files;
    }

    private DataResult ReadResult(DataSetInfo info, string resultId, CancellationToken token)
    {
        if (resultId is not { Length: 32 } || !Guid.TryParseExact(resultId, "N", out _))
            throw new DataAnalysisException(DataFailure.InvalidRequest);
        string path = Path.Combine(Dataset(info.Id), resultId + ".qpr");
        var bytes = DataFiles.Stored(path, Limits.ResultBytes, token);
        var result = JsonSerializer.Deserialize<DataResult>(bytes, Limits.Json);
        if (result == null || result.Id != resultId || result.Trace.Revision != info.Revision ||
            result.Trace.DatasetId != info.Id || result.Trace.SourceSha256 != info.SourceSha256 ||
            result.Trace.RowCount != result.Rows.Length || result.Rows.Any(row => row.Length != result.Columns.Length))
            throw new DataAnalysisException(DataFailure.Storage);
        return result;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private Task<T> RunAsync<T>(Func<T> operation, CancellationToken token, DataFailure failure = DataFailure.Storage,
        bool validateOnly = false) =>
        Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (validateOnly)
                    return operation();
                DataFiles.CreateDirectory(_root);
                using var lease = DataFiles.Acquire(_directory, token);
                return operation();
            }
            catch (Exception ex)
            {
                token.ThrowIfCancellationRequested();
                if (ex is DataAnalysisException)
                    throw;
                if (ex is SqliteException { SqliteErrorCode: 9 or 13 or 18 })
                    throw new DataAnalysisException(DataFailure.Limit);
                throw new DataAnalysisException(ex is SqliteException or DecoderFallbackException or FormatException
                    ? failure : DataFailure.Storage);
            }
        }, token);
}