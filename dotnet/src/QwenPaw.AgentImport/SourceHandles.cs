using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QwenPaw.AgentImport;

internal sealed partial class SourceTree
{
    // Reject devices, named pipes, final links and multiply linked files before reading content.
    private static FileStream OpenRegular(string path)
    {
        SafeFileHandle handle;
        if (OperatingSystem.IsWindows())
            handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            // O_RDONLY | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC. Nonblocking prevents a FIFO from hanging discovery.
            int flags = OperatingSystem.IsLinux() ? 0x800 | 0x20000 | 0x80000 : 4 | 0x100 | 0x1000000;
            handle = OpenComponents(path, flags);
        }
        else throw new PlatformNotSupportedException("Import requires Windows, Linux or macOS.");
        try
        {
            if (!Regular(handle)) throw new IOException("Expected a single-link regular source file.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    // Resolve each Unix path component relative to the already checked descriptor.
    private static SafeFileHandle OpenComponents(string path, int flags)
    {
        int directory = OperatingSystem.IsLinux() ? 0x10000 : 0x100000;
        int fd = Open("/", flags | directory);
        if (fd < 0) throw new IOException("Unable to open source root.");
        var parent = new SafeFileHandle(fd, true);
        try
        {
            string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                fd = OpenAt(parent, parts[i], flags | (i == parts.Length - 1 ? 0 : directory));
                if (fd < 0) throw new IOException("Unable to open source component.");
                parent.Dispose();
                parent = new SafeFileHandle(fd, true);
            }
            return parent;
        }
        catch { parent.Dispose(); throw; }
    }

    private static bool Regular(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
            return GetFileInformationByHandle(handle, out var file) && file.WindowsLinks == 1 &&
                (file.Attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) == 0;
        if (OperatingSystem.IsLinux())
            return Statx(handle, "", 0x1000, 0x5, out var info) == 0 && (info.Mask & 0x5) == 0x5 &&
                info.LinuxLinks == 1 && (info.LinuxMode & 0xf000) == 0x8000;
        NativeInfo mac;
        int result = RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? MacStat64(handle, out mac) : MacStat(handle, out mac);
        return result == 0 && mac.MacLinks == 1 && (mac.MacMode & 0xf000) == 0x8000;
    }

    // Only the fixed fields used by BY_HANDLE_FILE_INFORMATION, Linux statx and Darwin stat64.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct NativeInfo
    {
        [FieldOffset(0)] internal FileAttributes Attributes;
        [FieldOffset(40)] internal uint WindowsLinks;
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint LinuxLinks;
        [FieldOffset(28)] internal ushort LinuxMode;
        [FieldOffset(4)] internal ushort MacMode;
        [FieldOffset(6)] internal ushort MacLinks;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out NativeInfo info);
    [DllImport("libc", EntryPoint = "open")]
    private static extern int Open(string path, int flags);
    [DllImport("libc", EntryPoint = "openat")]
    private static extern int OpenAt(SafeFileHandle directory, string name, int flags);
    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(SafeFileHandle fd, string path, int flags, uint mask, out NativeInfo info);
    [DllImport("libc", EntryPoint = "fstat")]
    private static extern int MacStat(SafeFileHandle fd, out NativeInfo info);
    [DllImport("libc", EntryPoint = "fstat$INODE64")]
    private static extern int MacStat64(SafeFileHandle fd, out NativeInfo info);
}
