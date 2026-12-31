using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using QwenPaw.Core;

namespace QwenPaw.Portability;

internal static class Transfer
{
    internal const int MaxMembers = 100_000;
    internal const long MaxFile = 8L * 1024 * 1024 * 1024;
    internal const long MaxTotal = 16L * 1024 * 1024 * 1024;
    internal const int MaxManifest = 32 * 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 32
    };

    internal static readonly ProviderProfile Local = new("qwenpaw-local", "QwenPaw Local", ProviderKind.OpenAI,
        "local://qwenpaw", "QwenPaw-Flash-2B", MaxTokens: 1024, ContextSize: 8192);

    internal static string Hash(string data) => Hash(Encoding.UTF8.GetBytes(data));
    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
    internal static string Workspace(string root, string id) => Path.Combine(root, "workspaces", Hash(id));

    internal static void RequireFingerprint(string actual, string expected)
    {
        if (string.IsNullOrWhiteSpace(expected) || !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This input differs from the reviewed fingerprint.");
    }

    internal static string Root(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (path == Path.GetPathRoot(path) || !Directory.Exists(path))
            throw new DirectoryNotFoundException("Choose an existing, dedicated profile directory.");
        CheckParents(path);
        return path;
    }

    internal static bool Within(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static string Destination(string path, string? outside = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var absolute = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.GetDirectoryName(absolute);
        if (parent is null || !Directory.Exists(parent))
            throw new DirectoryNotFoundException("The output directory's parent must exist.");
        CheckParents(parent);
        CheckLink(absolute);
        if (Path.Exists(absolute) || outside is not null && Within(outside, absolute))
            throw new IOException("Choose a new path outside the source profile.");
        return absolute;
    }

    internal static void CheckParents(string directory)
    {
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
        {
            if (OperatingSystem.IsMacOS() && current.FullName is "/tmp" or "/var") continue;
            CheckLink(current.FullName);
        }
    }

    internal static void CheckLink(string path)
    {
        if (new FileInfo(path).LinkTarget is not null ||
            Path.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Profile paths must not traverse symbolic links or reparse points.");
    }

    internal static void DirectoryPrivate(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal static FileStream Create(string path)
    {
        DirectoryPrivate(Path.GetDirectoryName(path)!);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    internal static void ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 2048 || path.Split('/').Length > 48 ||
            !path.IsNormalized(NormalizationForm.FormC))
            throw new InvalidDataException("Invalid relative path.");
        foreach (var part in path.Split('/'))
        {
            if (part.Length is 0 or > 255 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
                part.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || part.Any(char.IsControl) ||
                part.Contains('~') && OperatingSystem.IsWindows())
                throw new InvalidDataException("Invalid path segment.");
            var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (stem is "CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$" ||
                stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                "0123456789¹²³".Contains(stem[3]))
                throw new InvalidDataException("Device names are not portable.");
        }
    }

    internal static void RequireRegular(string path)
    {
        CheckParents(Path.GetDirectoryName(Path.GetFullPath(path))!);
        CheckLink(path);
        if (!File.Exists(path) || OperatingSystem.IsLinux() &&
            (Stat(-100, path, 0x100, 0x5, out var state) != 0 ||
                (state.Mode & 0xF000) != 0x8000 || state.Links != 1))
            throw new InvalidDataException("Expected a regular database file with one link.");
    }

    internal static FileStream Open(string path)
    {
        CheckParents(Path.GetDirectoryName(Path.GetFullPath(path))!);
        CheckLink(path);
        if (!OperatingSystem.IsLinux())
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        // A FIFO can block before an ordinary managed read. Pin every ancestor,
        // refuse symlink traversal and examine the actual opened handle.
        var arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
        var flags = 0x80000 | (arm ? 0x8000 : 0x20000); // O_CLOEXEC | O_NOFOLLOW
        var directory = 0x200000 | (arm ? 0x4000 : 0x10000);
        var anchor = "/";
        SafeFileHandle? parent = null;
        try
        {
            var absolute = Path.GetFullPath(path);
            foreach (var part in Path.GetDirectoryName(absolute)!.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var next = Handle(Path.Combine(anchor, part), flags | directory);
                parent?.Dispose();
                parent = next;
                anchor = "/proc/self/fd/" + parent.DangerousGetHandle();
            }
            var file = Handle(Path.Combine(anchor, Path.GetFileName(absolute)), flags | 0x800);
            try
            {
                if (Stat((int)file.DangerousGetHandle(), "", 0x1000, 0x5, out var state) != 0 ||
                    (state.Mode & 0xF000) != 0x8000 || state.Links != 1)
                    throw new InvalidDataException("Expected a regular file with one link.");
                return new FileStream(file, FileAccess.Read);
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }
        finally
        {
            parent?.Dispose();
        }
    }

    private static SafeFileHandle Handle(string path, int flags)
    {
        var fd = OpenFile(path, flags);
        if (fd < 0) throw new IOException("Could not open a profile path.", Marshal.GetLastPInvokeError());
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenFile(string path, int flags);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Stat(int fd, string path, int flags, uint mask, out Statx state);

    internal static string Copy(Stream source, Stream target, long expected, CancellationToken token, long limit = MaxFile)
    {
        if (expected < 0 || expected > limit) throw new InvalidDataException("File exceeds the transfer limit.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long read = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var size = source.Read(buffer);
            if (size == 0) break;
            read += size;
            if (read > expected) throw new InvalidDataException("File exceeds its declared length.");
            hash.AppendData(buffer, 0, size);
            target.Write(buffer, 0, size);
        }
        if (read != expected) throw new InvalidDataException("File length changed during transfer.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}

internal sealed class Stage : IDisposable
{
    private readonly string _root;
    internal string Content { get; }
    internal string Scratch { get; }

    internal Stage(string? destination = null)
    {
        var parent = destination is null ? Path.GetTempPath() : Path.GetDirectoryName(destination)!;
        Transfer.CheckParents(parent);
        _root = Path.Combine(parent, $".qwenpaw-transfer-{Guid.NewGuid():N}");
        Content = Path.Combine(_root, "content");
        Scratch = Path.Combine(_root, "scratch");
        Transfer.DirectoryPrivate(Content);
        Transfer.DirectoryPrivate(Scratch);
    }

    internal void Publish(string destination)
    {
        Transfer.Destination(destination);
        Directory.Move(Content, destination);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
