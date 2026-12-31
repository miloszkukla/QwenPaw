using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    /// <summary>Publish a standalone snapshot of this profile's database to a new file.</summary>
    public void Backup(string destinationPath)
    {
        var path = SnapshotPath(destinationPath);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException("The backup destination already exists.");

        var temporary = Path.Combine(directory, $".qwenpaw-{Guid.NewGuid():N}.tmp");
        CreatePrivateFile(temporary);
        try
        {
            using (var snapshot = Database.Open(temporary, SqliteOpenMode.ReadWrite))
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    _connection.BackupDatabase(snapshot);
                }
                var db = new Database(snapshot);
                if (db.Scalar("PRAGMA journal_mode = DELETE") is not "delete")
                    throw new IOException("Cannot close the backup journal.");
                CheckSnapshot(db);
            }
            File.Move(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
            File.Delete(temporary + "-wal");
            File.Delete(temporary + "-shm");
            File.Delete(temporary + "-journal");
        }
    }

    /// <summary>Replace the idle database from a trusted native backup. No workspace files are modified.</summary>
    public void Restore(string sourcePath)
    {
        var path = SnapshotPath(sourcePath);
        using var snapshot = Database.Open(path, SqliteOpenMode.ReadOnly);
        using var transaction = snapshot.BeginTransaction(deferred: true);
        var source = new Database(snapshot, transaction);
        CheckSnapshot(source);

        // Copy only recognized records. Never install tables, triggers or views from the input file.
        Write(db =>
        {
            if (db.Scalar("SELECT 1 FROM runs WHERE state IN ('Running', 'WaitingForApproval') LIMIT 1") is not null)
                throw new InvalidOperationException("Stop active runs before restoring a backup.");
            const string objects = """
                SELECT type, name, sql FROM sqlite_schema
                WHERE name NOT LIKE 'sqlite_%' ORDER BY type, name
                """;
            static (string, string, string) Definition(SqliteDataReader row) =>
                (row.GetString(0), row.GetString(1), row.GetString(2).ReplaceLineEndings("\n"));
            if (!db.Query(objects, Definition).SequenceEqual(source.Query(objects, Definition)))
                throw new InvalidDataException("This backup's schema does not match the current database.");

            db.Execute("DELETE FROM agents; DELETE FROM providers; DELETE FROM settings");
            Copy<ProviderProfile>("providers");
            Copy<AgentProfile>("agents");
            Copy<ChatSpec>("chats");
            Copy<RunInfo>("runs");
            foreach (var row in source.Query("""
                SELECT seq, chat_id, message_id, run_id, payload FROM messages ORDER BY seq
                """, row => new object[] { row[0], row[1], row[2], row[3], row[4] }))
            {
                Decode<ChatMessage>((string)row[4]);
                db.Execute("""
                    INSERT INTO messages(seq, chat_id, message_id, run_id, payload) VALUES ($1, $2, $3, $4, $5)
                    """, row);
            }
            // Preserve the deleted tail as well as the largest surviving sequence.
            if (source.Scalar("SELECT seq FROM sqlite_sequence WHERE name = 'messages'") is long highWater)
            {
                if (db.Execute("UPDATE sqlite_sequence SET seq = max(seq, $1) WHERE name = 'messages'", highWater) == 0)
                    db.Execute("INSERT INTO sqlite_sequence(name, seq) VALUES ('messages', $1)", highWater);
            }
            foreach (var pair in source.Query("SELECT key, value FROM settings",
                         row => (Key: row.GetString(0), Value: row.GetString(1))))
                db.Execute("INSERT INTO settings(key, value) VALUES ($1, $2)", pair.Key, pair.Value);

            void Copy<T>(string table)
            {
                foreach (var pair in source.Query($"SELECT id, payload FROM {table} ORDER BY rowid",
                             row => (Id: row.GetString(0), Payload: row.GetString(1))))
                    Save(db, table, pair.Id, Decode<T>(pair.Payload));
            }
        });
    }

    private static void CheckSnapshot(Database db)
    {
        Schema.CheckVersion(db);
        if (db.Scalar("PRAGMA integrity_check") is not "ok" || db.Scalar("PRAGMA foreign_key_check") is not null)
            throw new InvalidDataException("The backup failed SQLite integrity checks.");
    }

    private string SnapshotPath(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var path = Path.GetFullPath(value);
        RejectDatabaseLinks(path);
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            if (string.Equals(path, _connection.DataSource + suffix, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a backup file separate from the live database.");
            if (suffix.Length > 0 && File.Exists(path + suffix))
                throw new IOException("Choose a standalone database backup without sidecar files.");
        }
        return path;
    }
}
