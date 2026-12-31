using Microsoft.Data.Sqlite;

namespace QwenPaw.Hub;

public sealed class HubException(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>One Hub owns the control database and its runtime generations.</summary>
public sealed class HubDatabase : IDisposable
{
    private readonly FileStream _owner;
    private readonly string _connection;
    private bool _disposed;

    public string Root { get; }
    public TimeProvider Clock { get; }

    public HubDatabase(string root, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        Clock = clock ?? TimeProvider.System;
        if (Path.GetPathRoot(Root) == Root)
            throw new ArgumentException("Choose a dedicated Hub directory.", nameof(root));

        for (DirectoryInfo? dir = new(Root); dir is not null; dir = dir.Parent)
            RejectLink(dir);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(Root);
        else
        {
            Directory.CreateDirectory(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if ((File.GetUnixFileMode(Root) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                throw new IOException("The Hub directory must only be writable by its owner.");
        }

        string path = Path.Combine(Root, "control.db");
        string owner = Path.Combine(Root, "hub.lock");
        foreach (var file in new[] { owner, path, path + "-wal", path + "-shm", path + "-journal" })
            RejectLink(new FileInfo(file));

        _connection = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 5
        }.ToString();
        _owner = new FileStream(owner, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (!OperatingSystem.IsWindows() && !File.Exists(path))
            {
                using var file = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
            }
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL";
            command.ExecuteNonQuery();
        }
        catch
        {
            _owner.Dispose();
            throw;
        }
    }

    private static void RejectLink(FileSystemInfo path)
    {
        if (path.LinkTarget is not null || (path.Exists && path.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException("Hub storage cannot use symbolic links or reparse points.");
    }

    internal SqliteConnection Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var db = new SqliteConnection(_connection);
        try
        {
            db.Open();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _owner.Dispose();
    }
}
