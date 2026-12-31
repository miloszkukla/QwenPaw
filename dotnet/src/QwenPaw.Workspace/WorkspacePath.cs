using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace QwenPaw.Workspace;

/// <summary>A checked, workspace-relative location for a single I/O operation.</summary>
internal sealed class WorkspacePath : IDisposable
{
    private static readonly HashSet<string> PrivateNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "config.json", "agent.json", "settings.json", "providers.json", "envs.json", "channels.json",
        "mem_session", "mem_metadata", "plugin-state", "appsettings", "credentials", "keys.json",
        "chats.json", "jobs.json", "mcp.json", "sessions", "checkpoints", "backups", "logs",
        "skills", "skill.json", "secrets", "auth.json", "cookies", "cookies.txt",
        "authorized_keys", "known_hosts", "id_rsa", "id_ed25519", "id_ecdsa", "id_dsa",
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"
    };

    private static readonly Regex PrivateFile = new(
        @"(?:^|[-_.])(?:credentials?|secrets?|tokens?|passwords?|api[-_]?keys?|private[-_]?keys?|env)(?:$|[-_.])" +
        @"|\.(?:pem|pfx|p12|key|jks|keystore|kdbx|sqlite[3]?|db)(?:$|[-.])|^(?:COM|LPT)[0-9¹²³](?:$|\.)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private SafeFileHandle? parent;
    public string Relative { get; }
    public string FullName { get; }

    internal static string Initialize(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        string absolute = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (absolute == Path.GetPathRoot(absolute))
            throw Denied();

        // Check before creating anything below an existing link.
        ValidateRoot(absolute);
        Directory.CreateDirectory(absolute);
        ValidateRoot(absolute);
        return absolute;
    }

    private static void ValidateRoot(string absolute)
    {
        for (var dir = new DirectoryInfo(absolute); dir != null; dir = dir.Parent)
        {
            // macOS maps these system-owned top-level aliases into /private.
            if (OperatingSystem.IsMacOS() && dir.FullName is "/tmp" or "/var")
                continue;
            if (dir.LinkTarget != null || (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw Denied();
        }
    }

    internal static bool AllowedName(string name)
    {
        if (name.Length is 0 or > 255 || name[0] is '.' or '~' || name[^1] is '.' or ' ' ||
            name.Any(char.IsControl) || name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0)
            return false;
        if (OperatingSystem.IsWindows() && name.Contains('~'))
            return false; // Do not admit Windows short aliases for protected files.

        var prefix = name;
        while (true)
        {
            if (PrivateNames.Contains(prefix.TrimEnd()))
                return false;
            int separator = prefix.LastIndexOf('.');
            if (separator <= 0)
                return !PrivateFile.IsMatch(name);
            prefix = prefix[..separator];
        }
    }

    public WorkspacePath(WorkspaceService owner, string path, bool createParents = false, bool skills = false, bool pinDirectory = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string normalized = path.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Length > 4096)
            throw Denied();
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToArray();
        if (parts.Length > 100)
            throw Denied();
        for (int i = 0; i < parts.Length; i++)
        {
            if (skills && i == 0 && parts[i] is "skills" or "skill.json")
                continue;
            if (!AllowedName(parts[i]))
                throw Denied();
        }

        Relative = parts.Length == 0 ? "." : string.Join('/', parts);
        if (owner.IsProtected(Relative)) throw Denied();
        string root = owner.Root;
        ValidateRoot(root);
        string directory = root;
        try
        {
            // On Linux pin each checked parent, so replacing it with a symlink during
            // an operation cannot redirect the subsequent open, rename, or delete.
            if (OperatingSystem.IsLinux())
                directory = PinDirectory(directory);
            for (int i = 0; i < parts.Length - 1; i++)
            {
                directory = Path.Combine(directory, parts[i]);
                CheckEntry(directory);
                if (createParents)
                    Directory.CreateDirectory(directory);
                if (!Directory.Exists(directory))
                    throw new DirectoryNotFoundException("Workspace folder does not exist.");
                if (OperatingSystem.IsLinux())
                    directory = PinDirectory(directory);
            }

            FullName = Path.Combine(directory, parts.Length == 0 ? "." : parts[^1]);
            if (parts.Length != 0)
                CheckEntry(FullName);
            if (pinDirectory && parts.Length != 0 && OperatingSystem.IsLinux())
                FullName = PinDirectory(FullName) + "/.";
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static void CheckEntry(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return;
        }

        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw Denied();
        if (OperatingSystem.IsLinux() && !attributes.HasFlag(FileAttributes.Directory))
            CheckRegularFile(-100, path, 0x100); // AT_FDCWD, AT_SYMLINK_NOFOLLOW
    }

    public FileStream OpenRead()
    {
        if (!OperatingSystem.IsLinux())
            return new FileStream(FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

        var handle = OpenLinux(FullName, directory: false);
        try
        {
            CheckRegularFile((int)handle.DangerousGetHandle(), "", 0x1000); // AT_EMPTY_PATH
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private string PinDirectory(string path)
    {
        var next = OpenLinux(path, directory: true);
        parent?.Dispose();
        parent = next;
        return $"/proc/self/fd/{next.DangerousGetHandle()}";
    }

    private static SafeFileHandle OpenLinux(string path, bool directory)
    {
        const int closeOnExec = 0x80000, nonBlocking = 0x800;
        bool arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
        int noFollow = arm ? 0x8000 : 0x20000;
        int directoryOnly = arm ? 0x4000 : 0x10000;
        int fd = open(path, closeOnExec | nonBlocking | noFollow | (directory ? directoryOnly : 0));
        if (fd < 0)
            throw Marshal.GetLastPInvokeError() == 2 ? new FileNotFoundException("Workspace file does not exist.") : Denied();
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    private static void CheckRegularFile(int fd, string path, int flags)
    {
        // Linux statx has the same layout on all architectures. Block FIFOs,
        // sockets, devices and hard links to files elsewhere on the host.
        if (statx(fd, path, flags, 0x5, out var info) != 0 ||
            (info.Mode & 0xF000) != 0x8000 || info.LinkCount != 1)
            throw Denied();
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(16)] public uint LinkCount;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int fd, string path, int flags, uint mask, out Statx info);

    private static UnauthorizedAccessException Denied() =>
        new("Use a workspace-relative path. Private files, device names, links and parent traversal are blocked.");

    public void Dispose() => parent?.Dispose();
}
