using System.Security.Cryptography;
using System.Text;

namespace QwenPaw.Coding;

public sealed partial class GitProject
{
    public const int MaximumTextBytes = 1024 * 1024;
    public const int MaximumDirectoryEntries = 512;
    private const int MaximumScannedEntries = 2048;

    /// <summary>List one selected directory. No Git command, recursive descent or file content reads.</summary>
    public Task<ProjectListing> BrowseAsync(string directory = "", CancellationToken cancellationToken = default) =>
        WithEditorAsync(policy =>
        {
            ArgumentNullException.ThrowIfNull(directory);
            var relative = directory == "." ? "" : directory;
            policy.Check(relative, directory: true);
            using var folder = new EditorDirectory(Path.Combine(Root, relative));
            var entries = new List<ProjectEntry>();
            var truncated = false;
            var scanned = 0;
            foreach (var item in new DirectoryInfo(folder.Location).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++scanned > MaximumScannedEntries)
                {
                    truncated = true;
                    break;
                }
                var path = relative.Length == 0 ? item.Name : $"{relative}/{item.Name}";
                try
                {
                    var isDirectory = item is DirectoryInfo;
                    policy.Check(path, isDirectory);
                    ProjectPaths.NoLink(item);
                    if (item is FileInfo file && !folder.Regular(file))
                        continue;
                    entries.Add(new ProjectEntry(item.Name, path, isDirectory, item is FileInfo leaf ? leaf.Length : 0));
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // Protected, inaccessible and concurrently removed entries are omitted.
                }
            }
            folder.Recheck();
            if (Turn != null) policy.CheckSelection();
            cancellationToken.ThrowIfCancellationRequested();
            var children = entries.OrderByDescending(item => item.IsDirectory)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Name, StringComparer.Ordinal)
                .Take(MaximumDirectoryEntries).ToList().AsReadOnly();
            return new ProjectListing(relative, relative == "" ? null : ParentOf(relative), children,
                truncated || entries.Count > MaximumDirectoryEntries);
        }, cancellationToken);

    /// <summary>Open a strict Unicode snapshot. Hold on to this instance for conflict-checked saving.</summary>
    public Task<ProjectTextFile> OpenTextAsync(string path, CancellationToken cancellationToken = default) =>
        WithEditorAsync(policy =>
        {
            policy.Check(path, directory: false);
            using var folder = new EditorDirectory(Path.Combine(Root, ParentOf(path)));
            var bytes = folder.Read(Path.GetFileName(path), cancellationToken);
            folder.Recheck();
            policy.Check(path, directory: false);
            if (Turn != null) policy.CheckSelection();
            return new ProjectTextFile(policy.Scope, path, bytes);
        }, cancellationToken);

    /// <summary>Replace only the selected snapshot, preserving its encoding, preamble and line endings.</summary>
    public Task<ProjectTextFile> SaveTextAsync(ProjectTextFile original, string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(original);
        return WithEditorAsync(policy =>
        {
            if (original.Scope != policy.Scope)
                throw new ProjectFileConflictException();
            var bytes = original.Format.Edit(original.Text, text);
            try
            {
                return WriteEditorFile(policy, original.Path, bytes, original, cancellationToken);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new ProjectFileConflictException();
            }
        }, cancellationToken);
    }

    /// <summary>Create one UTF-8 file in an existing folder. An existing entry is never replaced.</summary>
    public Task<ProjectTextFile> CreateTextAsync(string path, string text, CancellationToken cancellationToken = default) =>
        WithEditorAsync(policy => WriteEditorFile(policy, path, TextFormat.New(text), null, cancellationToken),
            cancellationToken);

    private Task<T> WithEditorAsync<T>(Func<EditorPolicy, T> action, CancellationToken token) =>
        Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            var common = EditorMetadata();
            var key = common ?? Path.Combine(Root, ".git");
            var gate = Gates[ProjectPaths.Comparer.GetHashCode(key) & (Gates.Length - 1)];
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var policy = new EditorPolicy(this, common);
                policy.CheckSelection();
                token.ThrowIfCancellationRequested();
                return action(policy);
            }
            finally
            {
                gate.Release();
            }
        }, token);

    private ProjectTextFile WriteEditorFile(EditorPolicy policy, string path, byte[] bytes, ProjectTextFile? original,
        CancellationToken token)
    {
        policy.Check(path, directory: false);
        var result = new ProjectTextFile(policy.Scope, path, bytes);
        var full = Path.Combine(Root, path);
        var key = OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        using var mutex = new Mutex(false, "QwenPaw.Editor." + id);
        var started = Environment.TickCount64;
        try
        {
            while (!mutex.WaitOne(50))
            {
                token.ThrowIfCancellationRequested();
                if (Environment.TickCount64 - started >= 5000)
                    throw new IOException("Another editor is updating this file. Try again.");
            }
        }
        catch (AbandonedMutexException)
        {
            // The thread now owns the mutex. Recheck the file just as for a normal acquisition.
        }
        try
        {
            token.ThrowIfCancellationRequested();
            policy.CheckSelection();
            policy.Check(path, directory: false);
            using var folder = new EditorDirectory(Path.GetDirectoryName(full)!);
            var name = Path.GetFileName(path);
            var destination = Path.Combine(folder.Location, name);
            if (original is null)
            {
                if (File.Exists(destination) || Directory.Exists(destination))
                    throw new IOException("A project entry already exists at that path.");
            }
            else
            {
                folder.Read(name, token, original.Original);
                if (bytes.AsSpan().SequenceEqual(original.Original))
                    return original;
                if (File.GetAttributes(destination).HasFlag(FileAttributes.ReadOnly))
                    throw new UnauthorizedAccessException("This project file is read-only.");
            }

            var temporary = Path.Combine(folder.Location, $".qwenpaw-edit-{Guid.NewGuid():N}.tmp");
            var created = false;
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var stream = new FileStream(temporary, options))
                {
                    created = true;
                    stream.Write(bytes);
                    if (original != null && !OperatingSystem.IsWindows())
                    {
                        var mode = File.GetUnixFileMode(destination);
                        if ((mode & (UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit)) != 0)
                            throw new UnauthorizedAccessException("This file has special permission bits.");
                        File.SetUnixFileMode(stream.SafeFileHandle, mode);
                    }
                    stream.Flush(flushToDisk: true);
                }

                policy.CheckSelection();
                policy.Check(path, directory: false);
                folder.Recheck();
                if (original != null)
                    folder.Read(name, token, original.Original);
                if (Turn != null) policy.CheckSelection();
                token.ThrowIfCancellationRequested();
                File.Move(temporary, destination, overwrite: original != null);
                created = false;
                return result;
            }
            finally
            {
                if (created)
                    File.Delete(temporary);
            }
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static string ParentOf(string path)
    {
        var index = path.LastIndexOf('/');
        return index < 0 ? "" : path[..index];
    }
}
