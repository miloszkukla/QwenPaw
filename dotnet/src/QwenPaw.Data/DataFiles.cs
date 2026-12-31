using System.Diagnostics;
using System.Security.Cryptography;

namespace QwenPaw.Data;

internal static class DataFiles
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal static string Local(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            throw new DataAnalysisException(DataFailure.UnsafeSource);
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full == Path.GetPathRoot(full) || new Uri(full).IsUnc ||
            full.AsSpan(Path.GetPathRoot(full)!.Length).Contains(':'))
            throw new DataAnalysisException(DataFailure.UnsafeSource);
        return full;
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static bool DirectoryValid(string path, bool allowMissing = false)
    {
        bool exists = true;
        for (var item = new DirectoryInfo(path); item != null; item = item.Parent)
        {
            var attributes = Attributes(item.FullName);
            if (attributes == null && allowMissing)
            {
                exists = false;
                continue;
            }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new DataAnalysisException(DataFailure.UnsafeSource);
        }
        return exists;
    }

    internal static void CreateDirectory(string path)
    {
        if (!DirectoryValid(path, allowMissing: true))
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(path);
            else
                Directory.CreateDirectory(path, Private | UnixFileMode.UserExecute);
        }
        DirectoryValid(path);
        if (!OperatingSystem.IsWindows() &&
            (File.GetUnixFileMode(path) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new DataAnalysisException(DataFailure.UnsafeSource);
    }

    internal static bool Regular(string path, bool storage = true)
    {
        var attributes = Attributes(path);
        if (attributes == null)
            return false;
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0 ||
            storage && !OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & ~Private) != 0)
            throw new DataAnalysisException(DataFailure.UnsafeSource);
        return true;
    }

    internal static byte[] Source(string path, DataKind kind, string root, CancellationToken token)
    {
        try
        {
            path = Local(path);
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if ((kind == DataKind.Csv ? extension != ".csv" : extension is not (".sqlite" or ".sqlite3" or ".db" or ".db3")) ||
                path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new DataAnalysisException(DataFailure.UnsafeSource);
            DirectoryValid(Path.GetDirectoryName(path)!);
            if (!Regular(path, storage: false))
                throw new DataAnalysisException(DataFailure.UnsafeSource);
            if (kind == DataKind.Sqlite)
                RejectSidecars(path);
            var modified = File.GetLastWriteTimeUtc(path);
            var input = Read(path, Limits.SourceBytes, token);
            if (File.GetLastWriteTimeUtc(path) != modified)
                throw new DataAnalysisException(DataFailure.UnsafeSource);
            if (kind == DataKind.Sqlite)
                RejectSidecars(path);
            return input;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new DataAnalysisException(DataFailure.UnsafeSource);
        }
    }

    private static void RejectSidecars(string path)
    {
        if (Attributes(path + "-journal") != null || Attributes(path + "-wal") != null || Attributes(path + "-shm") != null)
            throw new DataAnalysisException(DataFailure.UnsafeSource);
    }

    private static byte[] Read(string path, int maxBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long length = new FileInfo(path).Length;
        if (length <= 0 || length > maxBytes)
            throw new DataAnalysisException(DataFailure.Limit);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!input.CanSeek || input.Length != length)
            throw new DataAnalysisException(DataFailure.UnsafeSource);
        byte[] bytes = new byte[length];
        for (int position = 0; position < length;)
        {
            token.ThrowIfCancellationRequested();
            int amount = Math.Min(65536, bytes.Length - position);
            input.ReadExactly(bytes.AsSpan(position, amount));
            position += amount;
        }
        if (input.Length != length)
            throw new DataAnalysisException(DataFailure.UnsafeSource);
        return bytes;
    }

    internal static byte[] Stored(string path, int limit, CancellationToken token)
    {
        DirectoryValid(Path.GetDirectoryName(path)!);
        if (!Regular(path))
            throw new DataAnalysisException(DataFailure.Missing);
        byte[] entry = Read(path, limit + 32, token);
        if (entry.Length <= 32 || !SHA256.HashData(entry.AsSpan(32)).AsSpan().SequenceEqual(entry.AsSpan(0, 32)))
            throw new DataAnalysisException(DataFailure.Storage);
        return entry[32..];
    }

    private static FileStream OpenPrivate(string path, FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = Private;
        return new FileStream(path, options);
    }

    internal static FileStream Acquire(string directory, CancellationToken token)
    {
        CreateDirectory(directory);
        string path = Path.Combine(directory, "workspace.lock");
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Regular(path);
            try
            {
                var lease = OpenPrivate(path, FileMode.OpenOrCreate);
                if (lease.CanSeek && lease.Length == 0)
                    return lease;
                lease.Dispose();
                throw new DataAnalysisException(DataFailure.Storage);
            }
            catch (IOException) when (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(15))
            {
                token.WaitHandle.WaitOne(20);
            }
        }
    }

    internal static void Save(string path, byte[] payload, int limit, CancellationToken token)
    {
        if (payload.Length > limit)
            throw new DataAnalysisException(DataFailure.Limit);
        token.ThrowIfCancellationRequested();
        string folder = Path.GetDirectoryName(path)!;
        DirectoryValid(folder);
        string temporary = Path.Combine(folder, Path.GetRandomFileName());
        var output = OpenPrivate(temporary, FileMode.CreateNew);
        try
        {
            using (output)
            {
                output.Write(SHA256.HashData(payload));
                output.Write(payload);
                output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}