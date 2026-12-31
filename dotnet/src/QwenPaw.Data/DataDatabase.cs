using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace QwenPaw.Data;

/// <summary>Source files are deserialized from bounded bytes. SQLite receives no user-supplied filename.</summary>
internal sealed class DataDatabase : IDisposable
{
    internal SqliteConnection Connection { get; } = new("Data Source=:memory:;Pooling=False;Cache=Private;Default Timeout=1");
    internal sqlite3 Native => Connection.Handle!;
    private readonly CancellationToken _token;
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly long _memory;
    private readonly TimeSpan _timeout;
    private int _remaining;
    internal bool Interrupted { get; private set; }

    internal DataDatabase(byte[]? image, bool analysis, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _token = token;
        _remaining = analysis ? 2_000_000 : 25_000_000;
        _timeout = TimeSpan.FromSeconds(analysis ? 3 : 20);
        try
        {
            Connection.Open();
            _memory = raw.sqlite3_memory_used();
            if (image != null)
                Load(image);
            Configure(raw.SQLITE_DBCONFIG_DEFENSIVE, 1);
            Configure(raw.SQLITE_DBCONFIG_ENABLE_LOAD_EXTENSION, 0);
            Configure(raw.SQLITE_DBCONFIG_ENABLE_TRIGGER, 0);
            Configure(raw.SQLITE_DBCONFIG_ENABLE_VIEW, 0);
            Configure(raw.SQLITE_DBCONFIG_TRUSTED_SCHEMA, 0);
            Configure(raw.SQLITE_DBCONFIG_DQS_DML, 0);
            Configure(raw.SQLITE_DBCONFIG_DQS_DDL, 0);
            raw.sqlite3_limit(Native, raw.SQLITE_LIMIT_ATTACHED, 0);
            raw.sqlite3_limit(Native, raw.SQLITE_LIMIT_COLUMN, Limits.Columns);
            raw.sqlite3_limit(Native, raw.SQLITE_LIMIT_COMPOUND_SELECT, 8);
            raw.sqlite3_limit(Native, raw.SQLITE_LIMIT_EXPR_DEPTH, 32);
            raw.sqlite3_limit(Native, raw.SQLITE_LIMIT_FUNCTION_ARG, 16);
            raw.sqlite3_limit(Native, raw.SQLITE_LIMIT_LENGTH, analysis ? 65536 : 262144);
            raw.sqlite3_limit(Native, raw.SQLITE_LIMIT_LIKE_PATTERN_LENGTH, 256);
            raw.sqlite3_limit(Native, raw.SQLITE_LIMIT_SQL_LENGTH, 32768);
            raw.sqlite3_limit(Native, raw.SQLITE_LIMIT_TRIGGER_DEPTH, 0);
            raw.sqlite3_limit(Native, raw.SQLITE_LIMIT_VARIABLE_NUMBER, analysis ? 0 : Limits.Columns);
            raw.sqlite3_limit(Native, raw.SQLITE_LIMIT_VDBE_OP, 25000);
            raw.sqlite3_limit(Native, raw.SQLITE_LIMIT_WORKER_THREADS, 0);
            raw.sqlite3_progress_handler(Native, 256, static state => ((DataDatabase)state).Progress(), this);
            Execute("PRAGMA temp_store=MEMORY; PRAGMA mmap_size=0; PRAGMA automatic_index=OFF;");
            if (image != null)
                Execute("PRAGMA query_only=ON;");
            else
                Execute("PRAGMA page_size=4096; PRAGMA max_page_count=8192;");
        }
        catch
        {
            Connection.Dispose();
            throw;
        }
    }

    private int Progress()
    {
        _remaining -= 256;
        Interrupted = _token.IsCancellationRequested || _remaining <= 0 ||
            Stopwatch.GetElapsedTime(_started) > _timeout || raw.sqlite3_memory_used() - _memory > 64L * 1024 * 1024;
        return Interrupted ? 1 : 0;
    }

    internal void Check()
    {
        _token.ThrowIfCancellationRequested();
        if (Interrupted || Stopwatch.GetElapsedTime(_started) > _timeout)
            throw new DataAnalysisException(DataFailure.Limit);
    }

    private void Configure(int setting, int value)
    {
        if (raw.sqlite3_db_config(Native, setting, value, out int actual) != raw.SQLITE_OK || actual != value)
            throw new DataAnalysisException(DataFailure.Storage);
    }

    private void Load(byte[] image)
    {
        if (image.Length is < 512 or > Limits.SnapshotBytes || !image.AsSpan().StartsWith("SQLite format 3\0"u8) ||
            image[18] != 1 || image[19] != 1)
            throw new DataAnalysisException(DataFailure.Import, "Use a closed SQLite database in rollback journal mode.");
        IntPtr memory = raw.sqlite3_malloc(image.Length);
        if (memory == IntPtr.Zero)
            throw new DataAnalysisException(DataFailure.Limit);
        int result;
        try
        {
            Marshal.Copy(image, 0, memory, image.Length);
            // SQLite owns the allocation after this call, including on an error return.
            result = raw.sqlite3_deserialize(Native, "main", memory, image.Length, image.Length,
                raw.SQLITE_DESERIALIZE_FREEONCLOSE | raw.SQLITE_DESERIALIZE_READONLY);
        }
        catch
        {
            raw.sqlite3_free(memory);
            throw;
        }
        if (result != raw.SQLITE_OK)
            throw new DataAnalysisException(DataFailure.Import);
    }

    internal byte[] Snapshot()
    {
        Check();
        IntPtr memory = raw.sqlite3_serialize(Native, "main", out long length, 0);
        if (memory == IntPtr.Zero)
            throw new DataAnalysisException(DataFailure.Limit);
        try
        {
            if (length is < 512 or > Limits.SnapshotBytes)
                throw new DataAnalysisException(DataFailure.Limit);
            byte[] image = new byte[length];
            Marshal.Copy(memory, image, 0, image.Length);
            return image;
        }
        finally
        {
            raw.sqlite3_free(memory);
        }
    }

    internal void Execute(string sql)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose() => Connection.Dispose();
}