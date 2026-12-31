using Microsoft.Data.Sqlite;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    // Opening a WAL database read-only can still create SQLite sidecars. Stage
    // a stable copy first so importing never creates files in the old workspace.
    private sealed class SourceDatabase : IDisposable
    {
        private readonly DirectoryInfo _temporary;
        private readonly SqliteConnection _connection;
        public Database Db => new(_connection);

        public SourceDatabase(string path)
        {
            RejectDatabaseLinks(path);
            _temporary = Directory.CreateTempSubdirectory("paw-import-");
            try
            {
                var copy = Path.Combine(_temporary.FullName, "source.db");
                var before = Stamp(path);
                if (before.JournalLength > 0)
                    throw new IOException("Close the upstream workspace before importing an active rollback journal.");
                Copy(path, copy);
                if (before.WalLength > 0)
                    Copy(path + "-wal", copy + "-wal");
                if (before != Stamp(path))
                    throw new IOException("The upstream database changed during import. Close it and retry.");
                _connection = Database.Open(copy, SqliteOpenMode.ReadOnly);
                if (Db.Scalar("PRAGMA quick_check") is not "ok")
                    throw new InvalidDataException("A source database failed its SQLite integrity check.");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static void Copy(string source, string target)
        {
            using var input = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = File.Open(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
        }

        private static (long Length, DateTime Write, long WalLength, DateTime WalWrite, long JournalLength) Stamp(string path)
        {
            var database = new FileInfo(path);
            var wal = new FileInfo(path + "-wal");
            var journal = new FileInfo(path + "-journal");
            return (database.Length, database.LastWriteTimeUtc, wal.Exists ? wal.Length : 0,
                wal.LastWriteTimeUtc, journal.Exists ? journal.Length : 0);
        }

        public void Dispose()
        {
            _connection?.Dispose();
            _temporary.Delete(true);
        }
    }
}
