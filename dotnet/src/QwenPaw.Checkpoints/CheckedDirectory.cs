using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QwenPaw.Checkpoints;

/// <summary>On Linux anchor I/O to an open directory, even if a parent is replaced by a link.</summary>
internal sealed class CheckedDirectory : IDisposable
{
    private SafeFileHandle? handle;
    internal string Anchor { get; private set; }

    internal CheckedDirectory(string path, bool create = false)
    {
        Anchor = Path.GetPathRoot(path)!;
        try
        {
            foreach (var part in path[Anchor.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                Descend(part, create);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal CheckedDirectory(CheckedDirectory parent, string scope, bool create)
    {
        if (!CheckpointArchive.IsDigest(scope)) throw new ArgumentException("Invalid checkpoint scope.");
        Anchor = parent.Anchor;
        Descend(scope, create);
    }

    private void Descend(string part, bool create)
    {
        var current = Path.Combine(Anchor, part);
        if (OperatingSystem.IsMacOS() && current is "/tmp" or "/var")
            current = "/private" + current;
        if (create && !Directory.Exists(current))
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(current);
            else
                Directory.CreateDirectory(current, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var attributes = File.GetAttributes(current);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException($"Refusing to traverse '{current}'.");

        if (OperatingSystem.IsLinux())
        {
            var child = OpenLinux(current, directory: true);
            handle?.Dispose();
            handle = child;
            Anchor = $"/proc/self/fd/{handle.DangerousGetHandle()}";
        }
        else
        {
            Anchor = current;
        }
    }

    internal static SafeFileHandle OpenLinux(string path, bool directory)
    {
        const int closeOnExec = 0x80000, nonBlocking = 0x800, pathOnly = 0x200000;
        var arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
        var noFollow = arm ? 0x8000 : 0x20000;
        var directoryOnly = arm ? 0x4000 : 0x10000;
        var flags = closeOnExec | noFollow | (directory ? directoryOnly | pathOnly : nonBlocking);
        var fd = Open(path, flags);
        if (fd < 0)
            throw new IOException($"Cannot open checked path '{path}'.", Marshal.GetLastPInvokeError());
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags);

    public void Dispose() => handle?.Dispose();
}
