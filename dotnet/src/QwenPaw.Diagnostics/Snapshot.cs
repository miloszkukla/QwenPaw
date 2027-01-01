using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;
using SQLitePCL;

namespace QwenPaw.Diagnostics;

// A read-only SQLite connection can still touch sidecars in a WAL directory.
// Use immutable mode for closed profiles. Committed WAL frames need a separate,
// private snapshot so SQLite can build a fresh WAL index away from the profile.
internal sealed class Snapshot : IDisposable
{
    internal sealed class Busy : IOException;
    internal sealed class TooLarge : IOException;

    private const long SnapshotLimit = 512L * 1024 * 1024;
    private readonly CancellationToken _token;
    private readonly SqliteConnection _connection;
    private readonly DirectoryInfo? _temporary;
    private readonly Func<bool>? _unchanged;
    private readonly Stopwatch _timer = Stopwatch.StartNew();

    internal Snapshot(string root, string source, bool inbox, CancellationToken token)
    {
        _token = token;
        var before = Stamp(source);
        if (before.Length < 100) throw new InvalidDataException();
        if (before.Length > SnapshotLimit || before.Wal > SnapshotLimit - before.Length) throw new TooLarge();
        try
        {
            string file;
            if (before.Wal > 0)
            {
                var temp = Path.GetFullPath(Path.GetTempPath());
                LocalFiles.RequireUnlinkedDirectory(temp);
                var relative = Path.GetRelativePath(root, temp);
                if (relative != ".." &&
                    !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                    !Path.IsPathFullyQualified(relative))
                    throw new Busy();
                _temporary = Directory.CreateTempSubdirectory("paw-doctor-");
                file = Path.Combine(_temporary.FullName, "snapshot.db");
                Copy(source, file, before.Length);
                Copy(source + "-wal", file + "-wal", before.Wal);
            }
            else
            {
                file = new Uri(source).AbsoluteUri + "?immutable=1";
                _unchanged = () => before == Stamp(source);
            }

            if (before != Stamp(source)) throw new Busy();
            _connection = new(new SqliteConnectionStringBuilder
            {
                DataSource = file,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 1
            }.ToString());
            _connection.Open();
            var handle = _connection.Handle!;
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_ATTACHED, 0);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_LENGTH, 64 * 1024 * 1024);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_SQL_LENGTH, 64 * 1024);
            raw.sqlite3_progress_handler(handle, 4096, static state =>
            {
                var snapshot = (Snapshot)state;
                return snapshot._token.IsCancellationRequested || snapshot._timer.Elapsed.TotalSeconds > 12 ? 1 : 0;
            }, this);
            Scalar("PRAGMA query_only=ON; PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY;");
            Validate(inbox);
            VerifyUnchanged();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void VerifyUnchanged()
    {
        if (_unchanged?.Invoke() == false) throw new Busy();
    }

    private void Validate(bool inbox)
    {
        long app = inbox ? 0x5150494E : 0x51504E54;
        string[] tables = inbox ? ["inbox", "notifications", "traces", "tasks", "artifacts"]
            : ["agents", "providers", "chats", "messages", "runs", "settings"];
        if (!Equals(Scalar("PRAGMA application_id"), app) || !Equals(Scalar("PRAGMA user_version"), 1L))
            throw new InvalidDataException();
        foreach (var table in tables)
            if (Scalar("SELECT type FROM pragma_table_list WHERE schema='main' AND name=$id", table) is not "table")
                throw new InvalidDataException();
        if (Scalar("PRAGMA quick_check(1)") is not "ok" || Scalar("PRAGMA foreign_key_check") != null)
            throw new InvalidDataException();
    }

    private static (long Length, DateTime Write, long Wal, DateTime WalWrite) Stamp(string path)
    {
        var file = LocalFiles.FileAt(path) ?? throw new FileNotFoundException();
        var wal = LocalFiles.FileAt(path + "-wal");
        _ = LocalFiles.FileAt(path + "-shm");
        if (LocalFiles.FileAt(path + "-journal") is { Length: > 0 }) throw new Busy();
        return (file.Length, file.LastWriteTimeUtc, wal?.Length ?? 0, wal?.LastWriteTimeUtc ?? default);
    }

    private void Copy(string source, string destination, long length)
    {
        using var input = LocalFiles.Open(source);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var output = new FileStream(destination, options);
        var buffer = new byte[65536];
        while (length > 0)
        {
            _token.ThrowIfCancellationRequested();
            var bytes = input.Read(buffer.AsSpan(0, (int)Math.Min(length, buffer.Length)));
            if (bytes == 0) throw new Busy();
            output.Write(buffer, 0, bytes);
            length -= bytes;
        }
        if (input.ReadByte() != -1) throw new Busy();
    }

    private object? Scalar(string sql, string? id = null, string? agent = null, long? seq = null)
    {
        _token.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        if (id != null) command.Parameters.AddWithValue("$id", id);
        if (agent != null) command.Parameters.AddWithValue("$agent", agent);
        if (seq != null) command.Parameters.AddWithValue("$seq", seq);
        try { return command.ExecuteScalar(); }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 9)
        {
            _token.ThrowIfCancellationRequested();
            throw new Busy();
        }
    }

    internal string? Read(string sql, string? id = null, string? agent = null) =>
        Scalar(sql, id, agent) switch
        {
            null => null,
            string { Length: <= 4 * 1024 * 1024 } text => text,
            _ => throw new InvalidDataException()
        };

    internal T Record<T>(string sql, string id, string? agent = null) where T : class =>
        JsonSerializer.Deserialize<T>(Read(sql, id, agent) ?? throw new InvalidDataException(), Inspection.Records)
        ?? throw new InvalidDataException();

    internal string? Setting(string name) => Read("SELECT value FROM settings WHERE key=$id", name);

    internal bool HasMessage(string chat, long seq) =>
        Scalar("SELECT 1 FROM messages WHERE chat_id=$id AND seq=$seq", chat, seq: seq) != null;

    internal bool HasRequestAfter(string chat, long seq)
    {
        // IsRequest is computed and intentionally excluded from serialized messages.
        // Project just the tag and reuse the native classification without loading any user text.
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT json_extract(payload,'$.ContextTag') FROM messages
            WHERE chat_id=$id AND seq>$seq AND json_extract(payload,'$.Role')='User'
              AND coalesce(json_extract(payload,'$.IsPartial'),0)=0
            """;
        command.Parameters.AddWithValue("$id", chat);
        command.Parameters.AddWithValue("$seq", seq);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            _token.ThrowIfCancellationRequested();
            string? tag = rows.IsDBNull(0) ? null : rows.GetString(0);
            if (new ChatMessage(Role.User, "") { ContextTag = tag }.IsRequest) return true;
        }
        return false;
    }

    public void Dispose()
    {
        try { _connection?.Dispose(); }
        finally { _temporary?.Delete(true); }
    }
}

internal sealed partial class Inspection
{
    private void CheckDatabase(string root, bool inbox, Action<Snapshot>? inspect)
    {
        string code = inbox ? "storage.inbox" : "storage.history";
        string name = inbox ? "inbox" : "history";
        string path = Path.Combine(root, inbox ? "inbox.db" : "qwenpaw.db");
        Check(code, "Storage", $"The {name} database is unreadable, unsupported or damaged.",
            "Close other hosts and check permissions and backups before reopening.", () =>
            {
                if (LocalFiles.FileAt(path) == null)
                {
                    if (inbox) Skip(code, "Storage", "The inbox has not been initialized.");
                    else Error(code, "Storage", "The history database is missing.", "Check the profile location or initialize a new profile.");
                    return;
                }
                if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0 ||
                    !OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & UnixFileMode.UserWrite) == 0)
                    Warn(code + ".permissions", "Storage", $"The {name} database appears read-only.",
                        "Check file ownership and allow the profile owner to save changes.");
                int start = _findings.Count;
                try
                {
                    using var db = new Snapshot(root, path, inbox, Token);
                    Pass(code, "Storage", $"The {name} database passed SQLite and ownership checks.");
                    inspect?.Invoke(db);
                    db.VerifyUnchanged();
                }
                catch (Snapshot.Busy)
                {
                    _findings.RemoveRange(start, _findings.Count - start);
                    Warn(code, "Storage", $"The {name} database could not be inspected consistently.",
                        "Retry after closing active hosts and check local temporary storage.");
                }
                catch (Snapshot.TooLarge)
                {
                    Warn(code, "Storage", $"The {name} database exceeds the 512 MiB inspection limit.",
                        "Verify a full backup separately before making changes.");
                }
            });
    }
}
