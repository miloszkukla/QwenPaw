using QwenPaw.Core;

namespace QwenPaw.Workspace;

public sealed record WorkspaceEntry(string Path, string Name, bool IsDirectory, long Size, DateTimeOffset ModifiedAt);

/// <summary>One agent's workspace. The host checks approval before dispatching a mutating tool.</summary>
public sealed partial class WorkspaceService : IWorkspace
{
    public const int MaxFileBytes = 32 * 1024 * 1024;
    private const int MaxTextBytes = 8 * 1024 * 1024;
    private const int MaxEntries = 10_000;
    private readonly bool allowShell;
    private static readonly Lock[] WriteLocks = Enumerable.Range(0, 64).Select(_ => new Lock()).ToArray();

    public WorkspaceService(string root, bool allowShell = false)
        : this(root, allowShell, null) { }

    public string Root { get; }
    public IReadOnlyList<ToolDefinition> Tools { get; }
    public Func<TimeZoneInfo>? DefaultTimeZone { get; init; }

    // Share serialization across service instances without retaining an unbounded
    // set of paths. Atomic replacement also keeps readers off incomplete files.
    private Lock Writer => WriteLocks[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(Root) % WriteLocks.Length];

    public IReadOnlyList<WorkspaceEntry> ListFiles(string path = ".", bool recursive = false) =>
        Walk(path, recursive, search: false, default).ToArray();

    private IEnumerable<WorkspaceEntry> Walk(string path, bool recursive, bool search, CancellationToken token)
    {
        int count = 0;
        var pending = new Queue<string>();
        pending.Enqueue(path);
        while (pending.TryDequeue(out var current))
        {
            token.ThrowIfCancellationRequested();
            using var dir = new WorkspacePath(this, current, pinDirectory: true);
            if (!Directory.Exists(dir.FullName))
                throw new DirectoryNotFoundException("Workspace folder does not exist.");

            var entries = new List<WorkspaceEntry>();
            foreach (var child in new DirectoryInfo(dir.FullName).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (++count > MaxEntries)
                    throw new IOException("Too many entries. Select a smaller workspace folder.");
                if (!WorkspacePath.AllowedName(child.Name) ||
                    child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;

                bool isDirectory = child is DirectoryInfo;
                if (isDirectory && search && SkipSearchDirectories.Contains(child.Name))
                    continue;
                string relative = dir.Relative == "." ? child.Name : $"{dir.Relative}/{child.Name}";
                if (IsProtected(relative)) continue;
                try
                {
                    if (!isDirectory)
                    {
                        using var checkedFile = new WorkspacePath(this, relative);
                    }
                    entries.Add(new(relative, child.Name, isDirectory, child is FileInfo file ? file.Length : 0,
                        child.LastWriteTimeUtc));
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // Ignore a guarded, unreadable or concurrently removed entry.
                }
            }

            foreach (var entry in entries.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.Ordinal))
            {
                yield return entry;
                if (entry.IsDirectory && recursive)
                    pending.Enqueue(entry.Path);
            }
        }
    }

    public Task<byte[]> ReadBytesAsync(string path, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var bytes = ReadFile(path, MaxFileBytes, cancellationToken);
            WorkspaceText.CheckDownload(bytes);
            cancellationToken.ThrowIfCancellationRequested();
            return bytes;
        }, cancellationToken);

    public Task<string> ReadTextAsync(string path, CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadText(path, cancellationToken), cancellationToken);

    private string ReadText(string path, CancellationToken token, int limit = MaxTextBytes, bool skills = false) =>
        WorkspaceText.Decode(ReadFile(path, limit, token, skills)).Content;

    private byte[] ReadFile(string path, int limit, CancellationToken token, bool skills = false)
    {
        using var target = new WorkspacePath(this, path, skills: skills);
        using var stream = target.OpenRead();
        long length = stream.Length;
        if (length > limit)
            throw new IOException($"Workspace file exceeds the {limit:N0} byte limit.");
        var data = new byte[(int)length];
        for (int offset = 0; offset < data.Length; offset += 64 * 1024)
        {
            token.ThrowIfCancellationRequested();
            stream.ReadExactly(data.AsSpan(offset, Math.Min(data.Length - offset, 64 * 1024)));
        }
        token.ThrowIfCancellationRequested();
        return data;
    }

    /// <summary>Create one workspace file atomically, preserving any existing destination.</summary>
    public Task CreateBytesAsync(string path, byte[] data, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            lock (Writer)
                WriteFile(path, data, cancellationToken, overwrite: false);
        }, cancellationToken);

    public Task WriteBytesAsync(string path, byte[] data, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            lock (Writer)
                WriteFile(path, data, cancellationToken);
        }, cancellationToken);

    public Task WriteTextAsync(string path, string content, CancellationToken cancellationToken = default) =>
        TransformTextAsync(path, _ => content, create: true, cancellationToken);

    public Task AppendTextAsync(string path, string content, CancellationToken cancellationToken = default) =>
        TransformTextAsync(path, existing => existing + content, create: true, cancellationToken);

    public Task EditTextAsync(string path, string oldText, string newText, CancellationToken cancellationToken = default) =>
        TransformTextAsync(path, existing => WorkspaceText.Replace(existing, oldText, newText, MaxTextBytes),
            create: false, cancellationToken);

    private Task TransformTextAsync(string path, Func<string, string> transform, bool create, CancellationToken token) =>
        Task.Run(() =>
        {
            lock (Writer)
            {
                token.ThrowIfCancellationRequested();
                WorkspaceText document;
                try
                {
                    document = WorkspaceText.Decode(ReadFile(path, MaxTextBytes, token));
                }
                catch (IOException ex) when (create && ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    document = WorkspaceText.New(path);
                }

                byte[] bytes = document.Encode(transform(document.Content));
                if (bytes.Length > MaxTextBytes)
                    throw new IOException("The edited text file would exceed 8 MiB.");
                WriteFile(path, bytes, token);
            }
        }, token);

    private void WriteFile(string path, byte[] data, CancellationToken token, bool skills = false, bool overwrite = true)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length > MaxFileBytes)
            throw new IOException("Workspace files cannot exceed 32 MiB.");

        using var target = new WorkspacePath(this, path, createParents: true, skills);
        if (target.Relative == "." || Directory.Exists(target.FullName))
            throw new IOException("Choose a file name, not a folder.");
        string temporary = Path.Combine(Path.GetDirectoryName(target.FullName)!, $".paw-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(temporary, options))
            {
                for (int offset = 0; offset < data.Length; offset += 64 * 1024)
                {
                    token.ThrowIfCancellationRequested();
                    stream.Write(data.AsSpan(offset, Math.Min(data.Length - offset, 64 * 1024)));
                }
                if (!OperatingSystem.IsWindows() && File.Exists(target.FullName))
                    File.SetUnixFileMode(stream.SafeFileHandle, File.GetUnixFileMode(target.FullName) & (UnixFileMode)0x1FF);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target.FullName, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void DeleteFile(string path)
    {
        lock (Writer)
        {
            using var target = new WorkspacePath(this, path);
            if (!File.Exists(target.FullName))
                throw new FileNotFoundException("Workspace file does not exist.");
            File.Delete(target.FullName);
        }
    }

    public void MoveFile(string path, string destination)
    {
        lock (Writer)
        {
            using var source = new WorkspacePath(this, path);
            if (!File.Exists(source.FullName))
                throw new FileNotFoundException("Workspace file does not exist.");
            using var target = new WorkspacePath(this, destination, createParents: true);
            File.Move(source.FullName, target.FullName);
        }
    }

    public void CreateDirectory(string path)
    {
        lock (Writer)
        {
            using var target = new WorkspacePath(this, path, createParents: true);
            Directory.CreateDirectory(target.FullName);
        }
    }
}
