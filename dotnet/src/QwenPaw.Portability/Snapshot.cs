using System.Text.Json;

namespace QwenPaw.Portability;

/// <summary>Stages only selected ordinary files. SQLite opens upstream history only on the private staged copies.</summary>
internal sealed class Snapshot(string root)
{
    private sealed record Source(string Path, bool IsDirectory, long Size, DateTime WriteTime);

    private readonly Dictionary<string, Source> _entries = new(StringComparer.OrdinalIgnoreCase);
    private long _total;
    internal List<string> Excluded { get; } = [];

    internal void Include(string path, bool directory = false)
    {
        Transfer.ValidatePath(path);
        var full = Path.Combine(root, path);
        Transfer.CheckLink(full);
        FileSystemInfo file = directory ? new DirectoryInfo(full) : new FileInfo(full);
        if (!file.Exists)
            throw new InvalidDataException("A profile entry disappeared or changed type.");
        var length = file is FileInfo item ? item.Length : 0;
        if (_entries.Count >= Transfer.MaxMembers || length > ProfileArchive.FileLimit(path) || (_total += length) > Transfer.MaxTotal)
            throw new InvalidDataException("Profile exceeds the transfer limits.");
        if (!_entries.TryAdd(path, new Source(path, directory, length, file.LastWriteTimeUtc)))
            throw new InvalidDataException("Two profile entries have the same portable name.");
    }

    internal void Optional(string path)
    {
        var full = Path.Combine(root, path);
        Transfer.CheckLink(full);
        if (File.Exists(full)) Include(path);
    }

    internal void Database(string path)
    {
        Optional(path);
        Optional(path + "-wal");
        var journal = Path.Combine(root, path + "-journal");
        Transfer.CheckLink(journal);
        if (File.Exists(journal) && new FileInfo(journal).Length != 0)
            throw new InvalidOperationException("Close the source application and finish pending database recovery.");
    }

    internal void Tree(string path, Func<string, bool, bool> allowed, CancellationToken token)
    {
        var folder = Path.Combine(root, path);
        Transfer.CheckLink(folder);
        if (!Directory.Exists(folder)) return;
        Include(path, directory: true);
        foreach (var child in Directory.EnumerateFileSystemEntries(folder).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var relative = path + "/" + Path.GetFileName(child);
            Transfer.CheckLink(child);
            var directory = Directory.Exists(child);
            if (!allowed(relative, directory))
            {
                Excluded.Add(relative);
                continue;
            }
            if (directory) Tree(relative, allowed, token);
            else Include(relative);
        }
    }

    internal string Capture(string target, CancellationToken token, bool native = false)
    {
        var members = new List<Member>();
        foreach (var item in _entries.Values.OrderBy(e => e.Path, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var output = Path.Combine(target, item.Path);
            if (item.IsDirectory)
            {
                Transfer.DirectoryPrivate(output);
                members.Add(new Member(item.Path + "/", 0, ""));
                continue;
            }
            if (native && item.Path is "qwenpaw.db-wal" or "inbox.db-wal")
                continue;
            if (native && item.Path is "qwenpaw.db" or "inbox.db")
            {
                NativeState.Snapshot(Path.Combine(root, item.Path), output);
                continue;
            }
            using var input = Transfer.Open(Path.Combine(root, item.Path));
            using var file = Transfer.Create(output);
            var hash = Transfer.Copy(input, file, item.Size, token);
            members.Add(new Member(item.Path, item.Size, hash));
        }
        foreach (var item in _entries.Values)
        {
            var path = Path.Combine(root, item.Path);
            Transfer.CheckLink(path);
            FileSystemInfo info = item.IsDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            if (!info.Exists || info.LastWriteTimeUtc != item.WriteTime || info is FileInfo file && file.Length != item.Size)
                throw new IOException("The source changed during transfer. Close active writers and retry.");
            if (item.Path.EndsWith(".db", StringComparison.OrdinalIgnoreCase) &&
                !_entries.ContainsKey(item.Path + "-wal") && File.Exists(path + "-wal"))
                throw new IOException("The source database changed during transfer.");
        }
        return Transfer.Hash(JsonSerializer.SerializeToUtf8Bytes(members));
    }
}
