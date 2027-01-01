using Microsoft.Data.Sqlite;

namespace QwenPaw.AgentImport;

internal sealed partial class SourceTree
{
    /// <summary>SQLite only opens a bounded private copy, including any committed WAL pages.</summary>
    internal void Database(string path, Action<SqliteConnection> inspect)
    {
        _scan.Token.ThrowIfCancellationRequested();
        if (!Exists(path)) return;
        byte[]? main = Read(path, 64 << 20);
        bool hasWal = Exists(path + "-wal");
        byte[]? wal = hasWal ? Read(path + "-wal", 32 << 20) : null;
        if (main == null || !main.AsSpan().StartsWith("SQLite format 3\0"u8) ||
            hasWal && wal == null || Exists(path + "-journal"))
        {
            _scan.Warn("Skipped an unreadable or incomplete optional index.");
            return;
        }
        var temp = Directory.CreateTempSubdirectory("paw-index-");
        try
        {
            string copy = Path.Combine(temp.FullName, "index.db");
            File.WriteAllBytes(copy, main);
            if (wal != null) File.WriteAllBytes(copy + "-wal", wal);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = copy, Pooling = false, Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private, DefaultTimeout = 1
            }.ToString());
            db.Open();
            using var config = db.CreateCommand();
            config.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON; PRAGMA temp_store=MEMORY;";
            config.ExecuteNonQuery();
            int remaining = 20_000;
            SQLitePCL.raw.sqlite3_progress_handler(db.Handle!, 1000,
                _ => --remaining <= 0 || _scan.Token.IsCancellationRequested ? 1 : 0, null);
            inspect(db);
            _scan.Token.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            _scan.Token.ThrowIfCancellationRequested();
            _scan.Warn("Could not read an optional provider index.");
        }
        finally { temp.Delete(true); }
    }
}
