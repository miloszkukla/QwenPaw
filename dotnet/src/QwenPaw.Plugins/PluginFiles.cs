using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace QwenPaw.Plugins;

internal static class PluginFiles
{
    private const int MaxPackage = 64 * 1024 * 1024;
    internal const int MaxManifest = 256 * 1024;

    internal static string Root(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.Any(char.IsControl))
            throw new ArgumentException("Choose an absolute local plugin directory.");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full == Path.GetPathRoot(full))
            throw new UnauthorizedAccessException("A plugin directory cannot be the filesystem root.");
        for (var dir = new DirectoryInfo(full); dir != null; dir = dir.Parent)
        {
            if (OperatingSystem.IsMacOS() && dir.FullName is "/tmp" or "/var")
                continue;
            Check(dir);
        }
        if (File.Exists(full))
            throw new InvalidDataException("A file blocks the plugin directory.");
        return full;
    }

    internal static void Check(FileSystemInfo entry)
    {
        if (entry.LinkTarget != null || entry.Exists && (entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new UnauthorizedAccessException("Linked paths and devices cannot be used in a plugin.");
        if (entry is FileInfo && entry.Exists && OperatingSystem.IsLinux())
            CheckRegular(-100, entry.FullName, 0x100);
    }

    private static void CheckRegular(int fd, string path, int flags)
    {
        if (statx(fd, path, flags, 0x5, out var item) != 0 || item.LinkCount != 1 || (item.Mode & 0xF000) != 0x8000)
            throw new UnauthorizedAccessException("Select single-link regular plugin files.");
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(16)] public uint LinkCount;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int fd, string path, int flags, uint mask, out Statx item);

    internal static byte[] Read(string path, int limit)
    {
        var file = new FileInfo(path);
        Check(file);
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (OperatingSystem.IsLinux())
            CheckRegular((int)stream.SafeFileHandle.DangerousGetHandle(), "", 0x1000);
        if (stream.Length > limit)
            throw new InvalidDataException("Plugin data exceeds its size limit.");
        var data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("A plugin file changed during inspection.");
        return data;
    }

    internal static string Relative(string path)
    {
        string[] fields = path.Split('/');
        if (path.Length > 512 || fields.Length > 16 || fields.Any(x =>
            x is "" or "." or ".." || x.Any(char.IsControl) || x.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
            x.EndsWith('.') || x.EndsWith(' ')))
            throw new InvalidDataException("Plugin paths must be canonical relative file names.");
        return path;
    }

    internal static string Key(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>Upstream's length-prefixed relative names and content, covering every native package file.</summary>
    internal static string Digest(string source, string backend, byte[]? manifest = null,
        string? destination = null, CancellationToken token = default)
    {
        Root(source);
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(DirectoryInfo folder)
        {
            foreach (var item in folder.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                Check(item);
                string relative = Relative(Path.GetRelativePath(source, item.FullName).Replace(Path.DirectorySeparatorChar, '/'));
                if (!seen.Add(relative.Normalize()) || seen.Count > 1024)
                    throw new InvalidDataException("Duplicate paths or too many plugin entries.");
                if (item is DirectoryInfo directory)
                    Walk(directory);
                else
                    files.Add(relative, item.FullName);
            }
        }
        Walk(new DirectoryInfo(source));
        if (!files.ContainsKey("plugin.json") || !files.ContainsKey(Relative(backend)))
            throw new InvalidDataException("Missing package manifest or executable.");

        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> size = stackalloc byte[8];
        int remaining = MaxPackage;
        foreach (var (relative, path) in files)
        {
            token.ThrowIfCancellationRequested();
            byte[] name = Encoding.UTF8.GetBytes(relative);
            byte[] content = Read(path, remaining);
            remaining -= content.Length;
            if (relative == "plugin.json" && manifest != null && !manifest.AsSpan().SequenceEqual(content))
                throw new InvalidDataException("The plugin manifest changed during inspection.");
            BinaryPrimitives.WriteInt64BigEndian(size, name.Length);
            digest.AppendData(size);
            digest.AppendData(name);
            BinaryPrimitives.WriteInt64BigEndian(size, content.Length);
            digest.AppendData(size);
            digest.AppendData(content);

            if (destination == null)
                continue;
            string target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            output.Write(content);
            if (!OperatingSystem.IsWindows() && relative == backend)
                File.SetUnixFileMode(output.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        return Convert.ToHexStringLower(digest.GetHashAndReset());
    }
}
