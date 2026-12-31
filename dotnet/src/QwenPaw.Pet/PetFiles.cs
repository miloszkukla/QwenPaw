using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QwenPaw.Pet;

internal static class PetFiles
{
    internal static string LocalPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Length > 4096 || path.Any(char.IsControl) || path.StartsWith('\\') ||
            path.StartsWith("//", StringComparison.Ordinal) || path.Contains("://", StringComparison.Ordinal) ||
            (!OperatingSystem.IsWindows() && path.Contains(':')))
            throw Denied();
        var absolute = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(absolute)!;
        if (absolute == root || root.StartsWith('\\') || absolute.AsSpan(root.Length).Contains(':'))
            throw Denied();
        if (OperatingSystem.IsWindows() && new DriveInfo(root).DriveType == DriveType.Network)
            throw Denied();
        return absolute;
    }

    internal static async Task<byte[]> ReadAsync(string path, int maximum, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = OperatingSystem.IsLinux() ? OpenLinux(path) : OpenPortable(path);
        var length = stream.Length;
        if (!stream.CanSeek || length < 1 || length > maximum)
            throw new InvalidDataException("A pet package file is empty or too large.");
        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (stream.Length != length)
            throw new InvalidDataException("Pet package file changed during the read.");
        return bytes;
    }

    private static FileStream OpenPortable(string path)
    {
        CheckPath(path);
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            CheckPath(path);
            if ((File.GetAttributes(file.SafeFileHandle) &
                (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                throw Denied();
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static void CheckPath(string path)
    {
        var file = new FileInfo(path);
        for (var directory = file.Directory; directory is not null; directory = directory.Parent)
        {
            if (OperatingSystem.IsMacOS() &&
                ((directory.FullName == "/tmp" && directory.LinkTarget is "private/tmp" or "/private/tmp") ||
                 (directory.FullName == "/var" && directory.LinkTarget is "private/var" or "/private/var")))
                continue;
            if (directory.LinkTarget is not null || !directory.Exists ||
                directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw Denied();
        }
        if (file.LinkTarget is not null || !file.Exists ||
            (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 || file.Length == 0)
            throw Denied();
    }

    // On Linux open each component relative to the preceding pinned directory. O_NOFOLLOW
    // and O_NONBLOCK also prevent following a swapped symlink or blocking on a FIFO.
    private static FileStream OpenLinux(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is 0 or > 128)
            throw Denied();
        var handle = OpenAt(-100, "/", true);
        try
        {
            for (var i = 0; i < parts.Length; i++)
            {
                var next = OpenAt((int)handle.DangerousGetHandle(), parts[i], i < parts.Length - 1);
                handle.Dispose();
                handle = next;
            }
            if (statx((int)handle.DangerousGetHandle(), "", 0x1000, 0x5, out var info) != 0 ||
                (info.Mode & 0xF000) != 0x8000 || info.LinkCount != 1)
                throw Denied();
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenAt(int parent, string name, bool directory)
    {
        const int closeOnExec = 0x80000, nonBlocking = 0x800;
        var arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
        var noFollow = arm ? 0x8000 : 0x20000;
        var directoryOnly = arm ? 0x4000 : 0x10000;
        var fd = openat(parent, name, closeOnExec | nonBlocking | noFollow | (directory ? directoryOnly : 0));
        if (fd < 0)
            throw Marshal.GetLastPInvokeError() == 2 ? new FileNotFoundException("Missing local pet package file.") : Denied();
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(16)] public uint LinkCount;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int openat(int fd, string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int fd, string path, int flags, uint mask, out Statx info);

    private static UnauthorizedAccessException Denied() =>
        new("Select a regular local pet package without links, devices or network paths.");
}
