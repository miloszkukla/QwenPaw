using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QwenPaw.Coding;

/// <summary>One checked parent directory, pinned across reads and publication on Linux.</summary>
internal sealed class EditorDirectory : IDisposable
{
    private readonly string original;
    private readonly SafeFileHandle? pinned;
    internal string Location { get; }

    internal EditorDirectory(string absolute)
    {
        original = ProjectPaths.DirectoryPath(absolute);
        Location = original;
        if (!OperatingSystem.IsLinux())
            return;
        var current = OpenAt(-100, "/", directory: true);
        try
        {
            foreach (var part in original.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var next = OpenAt((int)current.DangerousGetHandle(), part, directory: true);
                current.Dispose();
                current = next;
            }
            pinned = current;
            Location = $"/proc/self/fd/{current.DangerousGetHandle()}";
            Recheck();
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    internal void Recheck()
    {
        ProjectPaths.DirectoryPath(original);
        if (pinned == null)
            return;
        var saved = Stat((int)pinned.DangerousGetHandle(), "", 0x1000);
        var selected = Stat(-100, original, 0x100);
        if (saved.Inode != selected.Inode || saved.Device != selected.Device)
            throw new ProjectFileConflictException();
    }

    internal bool Regular(FileInfo file)
    {
        if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) != 0)
            return false;
        if (pinned != null)
            return IsRegular(Stat((int)pinned.DangerousGetHandle(), file.Name, 0x100));
        if (OperatingSystem.IsMacOS())
            return RegularDarwin(file.FullName);
        if (OperatingSystem.IsWindows())
        {
            using var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return GetFileInformationByHandle(handle, out var info) && info.LinkCount == 1;
        }
        throw new PlatformNotSupportedException("The editor needs Linux, macOS or Windows file checks.");
    }

    internal byte[] Read(string name, CancellationToken token, byte[]? expected = null)
    {
        token.ThrowIfCancellationRequested();
        var file = new FileInfo(Path.Combine(Location, name));
        ProjectPaths.NoLink(file);
        if (!file.Exists)
            throw new FileNotFoundException("The selected file is unavailable.");
        if (!Regular(file))
            throw Denied();
        using var handle = pinned != null ? OpenAt((int)pinned.DangerousGetHandle(), name, directory: false) :
            OperatingSystem.IsMacOS() ? OpenDarwin(file.FullName) :
            File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (OperatingSystem.IsMacOS() && !RegularDarwin(null, (int)handle.DangerousGetHandle()))
            throw Denied();
        if (pinned != null && !IsRegular(Stat((int)handle.DangerousGetHandle(), "", 0x1000)))
            throw Denied();
        if (OperatingSystem.IsWindows() && (!GetFileInformationByHandle(handle, out var info) || info.LinkCount != 1))
            throw Denied();
        using var stream = new FileStream(handle, FileAccess.Read);
        if (!stream.CanSeek)
            throw Denied();
        var size = stream.Length;
        if (expected != null && size != expected.Length)
            throw new ProjectFileConflictException();
        if (size > GitProject.MaximumTextBytes)
            throw TextFormat.TooLarge();
        var before = File.GetLastWriteTimeUtc(handle);
        byte[] bytes = new byte[(int)size];
        try
        {
            stream.ReadExactly(bytes);
        }
        catch (EndOfStreamException)
        {
            throw new ProjectFileConflictException();
        }
        token.ThrowIfCancellationRequested();
        if (stream.Length != size || File.GetLastWriteTimeUtc(handle) != before ||
            expected != null && !bytes.AsSpan().SequenceEqual(expected))
            throw new ProjectFileConflictException();
        return bytes;
    }

    public void Dispose() => pinned?.Dispose();

    internal readonly record struct DirectoryId(ulong Device, ulong Inode, long Created, long Fraction, ulong High = 0);

    // Keep an open reference to every approved Windows directory. A path can be replaced
    // and a timestamp can change while the original file object remains alive.
    internal sealed class DirectoryLease(SafeFileHandle handle, DirectoryId original) : IDisposable
    {
        internal void Recheck()
        {
            if (handle.IsClosed || WindowsIdentity(handle) != original) throw new ProjectFileConflictException();
        }

        public void Dispose() => handle.Dispose();
    }

    internal static DirectoryId Identify(string absolute, List<DirectoryLease>? retain = null)
    {
        if (OperatingSystem.IsLinux())
        {
            var entry = Stat(-100, absolute, 0x100, 0xfff);
            if ((entry.Mode & 0xF000) == 0x4000 && (entry.Mask & 0x100) != 0 && entry.Inode != 0)
                return new(entry.Device, entry.Inode, entry.BirthSeconds, entry.BirthNanoseconds);
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (DarwinInfo(absolute, -1, out var entry) && (entry.Mode & 0xF000) == 0x4000 && entry.Inode != 0)
                return new(entry.Device, entry.Inode, entry.BirthSeconds, entry.BirthNanoseconds);
        }
        else if (OperatingSystem.IsWindows())
        {
            const uint readAttributes = 0x80, openExisting = 3, directory = 0x02000000, noFollow = 0x00200000;
            var handle = CreateFileW(absolute, readAttributes, FileShare.ReadWrite | FileShare.Delete,
                0, openExisting, directory | noFollow, 0);
            try
            {
                var identity = WindowsIdentity(handle);
                if (retain != null)
                {
                    retain.Add(new(handle, identity));
                    handle = null;
                }
                return identity;
            }
            finally { handle?.Dispose(); }
        }
        else throw new PlatformNotSupportedException("Turn projects require Linux, macOS or Windows directory checks.");
        throw new UnauthorizedAccessException("Could not verify the selected folder's identity.");
    }

    private static DirectoryId WindowsIdentity(SafeFileHandle handle)
    {
        const int fileIdInfo = 18;
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
            !GetFileInformationByHandleEx(handle, fileIdInfo, out var id, (uint)Marshal.SizeOf<FileIdentifier>()) ||
            (id.Low | id.High) == 0)
            throw new UnauthorizedAccessException("Could not verify the Windows folder's volume and file ID.");
        return new(id.Volume, id.Low, 0, 0, id.High);
    }

    internal static bool RegularPointer(FileInfo file)
    {
        if (OperatingSystem.IsLinux())
            return IsRegular(Stat(-100, file.FullName, 0x100));
        if (OperatingSystem.IsMacOS())
            return RegularDarwin(file.FullName);
        if (!OperatingSystem.IsWindows()) return false;
        using var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return GetFileInformationByHandle(handle, out var info) && info.LinkCount == 1;
    }

    private static bool IsRegular(Statx entry) => (entry.Mode & 0xF000) == 0x8000 && entry.LinkCount == 1;

    private static SafeFileHandle OpenDarwin(string path)
    {
        const int closeOnExec = 0x01000000, nonBlocking = 0x4, noFollow = 0x100;
        var fd = open(path, closeOnExec | nonBlocking | noFollow);
        if (fd < 0)
            throw Marshal.GetLastPInvokeError() == 2 ? new FileNotFoundException("The selected file is unavailable.") : Denied();
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    private static bool RegularDarwin(string? path, int fd = -1) =>
        DarwinInfo(path, fd, out var entry) && (entry.Mode & 0xF000) == 0x8000 && entry.LinkCount == 1;

    private static bool DarwinInfo(string? path, int fd, out DarwinStat entry)
    {
        // Intel uses the suffixed 64-bit inode symbols. Apple Silicon exposes this layout by default.
        var result = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => path == null ? fstat(fd, out entry) : lstat(path, out entry),
            Architecture.X64 => path == null ? fstat64(fd, out entry) : lstat64(path, out entry),
            _ => throw new PlatformNotSupportedException("Unsupported macOS architecture.")
        };
        return result == 0;
    }

    private static SafeFileHandle OpenAt(int parent, string part, bool directory)
    {
        const int closeOnExec = 0x80000, nonBlocking = 0x800;
        var arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
        var noFollow = arm ? 0x8000 : 0x20000;
        var directoryOnly = arm ? 0x4000 : 0x10000;
        var fd = openat(parent, part, closeOnExec | nonBlocking | noFollow | (directory ? directoryOnly : 0));
        if (fd < 0)
            throw Marshal.GetLastPInvokeError() == 2 ? new FileNotFoundException("The selected file is unavailable.") : Denied();
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    private static Statx Stat(int fd, string path, int flags, uint mask = 0x7ff)
    {
        if (statx(fd, path, flags, mask, out var entry) != 0)
            throw Marshal.GetLastPInvokeError() == 2 ? new FileNotFoundException("A project entry changed.") : Denied();
        return entry;
    }

    private static UnauthorizedAccessException Denied() =>
        new("The editor requires a regular local file without symbolic links, hard links or devices.");

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint LinkCount;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(80)] public long BirthSeconds;
        [FieldOffset(88)] public uint BirthNanoseconds;
        [FieldOffset(136)] public ulong Device;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat
    {
        [FieldOffset(0)] public uint Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort LinkCount;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(80)] public long BirthSeconds;
        [FieldOffset(88)] public long BirthNanoseconds;
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct FileInformation
    {
        [FieldOffset(0)] public FileAttributes Attributes;
        [FieldOffset(40)] public uint LinkCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentifier
    {
        internal ulong Volume, Low, High;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int openat(int parent, string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int fd, string path, int flags, uint mask, out Statx entry);

    [DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags);

    [DllImport("libc")]
    private static extern int lstat(string path, out DarwinStat entry);

    [DllImport("libc")]
    private static extern int fstat(int fd, out DarwinStat entry);

    [DllImport("libc", EntryPoint = "lstat$INODE64")]
    private static extern int lstat64(string path, out DarwinStat entry);

    [DllImport("libc", EntryPoint = "fstat$INODE64")]
    private static extern int fstat64(int fd, out DarwinStat entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileIdentifier identifier, uint size);
}
