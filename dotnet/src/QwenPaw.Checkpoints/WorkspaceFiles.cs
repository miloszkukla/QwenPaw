using System.Runtime.InteropServices;

namespace QwenPaw.Checkpoints;

internal static class WorkspaceFiles
{
    // Match the file-only scope of src/qwenpaw/checkpoints/policy.py.
    private static readonly HashSet<string> State = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bootstrap_completed", ".reme_store_v1", ".skill.json.lock", ".synced.json",
        ".qwenpaw", ".qwenpaw-checkpoint", ".scroll", ".pawgit", "access_control.json",
        "active_skills", "agent.json", "AGENTS.md", "backup", "BOOTSTRAP.md", "browser",
        "chats.json", "checkpoints", "copaw_file_metadata.json", "credentials.yaml",
        "customized_skills", "dialog", "digest", "dingtalk_session_webhooks.json", "drivers",
        "embedding_cache", "feishu_receive_ids.json", "file_store", "HEARTBEAT.md", "history.db",
        "jobs.json", "jobs_history", "matrix_auth_state.json", "matrix_crypto_store",
        "matrix_sync_token", "media", "mem_agent", "mem_metadata", "mem_session", "memory",
        "MEMORY.md", "memory_file_metadata.json", "missions", "PROFILE.md", "ralph_loops",
        "resource", "sessions", "skill.json", "skills", "SOUL.md", "tool_result", "tool_results",
        "transcript_catalog.db", "transcripts", "yuanbao_sessions.json", "config.json",
        "settings.json", "providers.json", "envs.json", "channels.json", "mcp.json", "backups", "logs"
    };

    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".gitignore", ".venv", "venv", "env", ".env", ".DS_Store", "node_modules",
        "__pycache__", "dist", "build", "bin", "obj", ".ssh", ".aws", ".gnupg", ".npmrc",
        "credentials.yaml", "credentials.json", "id_rsa", "id_ed25519", "id_dsa", "id_ecdsa",
        "authorized_keys", "auth.json", "cookies.txt", "secrets", "credentials"
    };

    private static readonly string[] Suffixes =
        [".log", ".pyc", ".pyo", ".pyd", ".egg-info", ".key", ".pem", ".pfx", ".p12",
         ".jks", ".keystore", ".kdbx", ".sqlite", ".sqlite3", ".db", ".db-shm", ".db-wal"];

    private static readonly System.Text.RegularExpressions.Regex PrivateName = new(
        @"(?:^|[-_.])(?:credentials?|secrets?|passwords?|api[-_]?keys?|private[-_]?keys?)(?:$|[-_.])" +
        @"|^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³]) *(?:$|\.)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsExcluded(string part, bool root) =>
        (root && (State.Contains(part) ||
                  part.EndsWith(".json.tmp", StringComparison.OrdinalIgnoreCase) ||
                  part.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
                  part.EndsWith(".weixin-migrate.bak", StringComparison.OrdinalIgnoreCase))) ||
        Excluded.Contains(part) || PrivateName.IsMatch(part) || (OperatingSystem.IsWindows() && part.Contains('~')) ||
        part.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) ||
        part.StartsWith(".qwenpaw-restore-", StringComparison.OrdinalIgnoreCase) ||
        Suffixes.Any(suffix => part.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

    internal static void Validate(string relative)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relative);
        var root = true;
        foreach (var part in relative.Split('/'))
        {
            if (part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
                part.Any(char.IsControl) || IsExcluded(part, root))
                throw new InvalidDataException($"Invalid or protected workspace path '{relative}'.");
            root = false;
        }
    }

    internal static IEnumerable<(string Relative, string Source)> Enumerate(string workspace, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(workspace);
        while (pending.TryPop(out var folder))
        {
            using var directory = new CheckedDirectory(folder);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory.Anchor))
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (IsExcluded(name, folder == workspace))
                    continue;

                var original = Path.Combine(folder, name);
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    pending.Push(original);
                    continue;
                }

                var relative = Path.GetRelativePath(workspace, original).Replace(Path.DirectorySeparatorChar, '/');
                Validate(relative);
                if (IsRegular(path))
                    yield return (relative, path);
            }
        }
    }

    // Check ancestors as well as the final component, including dangling links.
    internal static void CheckDirectory(string path, bool create = false)
    {
        using var directory = new CheckedDirectory(path, create);
    }

    internal static bool CheckFile(string path)
    {
        var attributes = Attributes(path);
        if (attributes is null)
            return false;
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0 ||
            !IsRegular(path))
            throw new IOException($"Refusing non-regular file '{path}'.");
        return true;
    }

    private static FileAttributes? Attributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    // FileAttributes alone doesn't identify Linux pipes (which can block on open),
    // sockets or files hard-linked outside the workspace. See linux/stat.h.
    private static bool IsRegular(string path, int fd = -100)
    {
        if (!OperatingSystem.IsLinux())
            return true;

        const int atSymlinkNoFollow = 0x100, atEmptyPath = 0x1000;
        const uint typeAndLinks = 0x5;
        if (Statx(fd, path, path.Length == 0 ? atEmptyPath : atSymlinkNoFollow, typeAndLinks, out var stat) != 0 ||
            (stat.Mask & typeAndLinks) != typeAndLinks)
            throw new IOException($"Could not inspect '{path}'.");
        return (stat.Mode & 0xF000) == 0x8000 && stat.Links == 1;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Stat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(int directory, string path, int flags, uint mask, out Stat stat);

    internal static FileStream OpenRead(string path)
    {
        if (!OperatingSystem.IsLinux())
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);

        var handle = CheckedDirectory.OpenLinux(path, directory: false);
        try
        {
            if (!IsRegular("", (int)handle.DangerousGetHandle()))
                throw new IOException($"Refusing non-regular file '{path}'.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenLock(string path, int flags, uint permissions);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int LockFile(int fd, int operation);

    internal static void ReleaseLock(FileStream gate)
    {
        using (gate)
        {
            if (!OperatingSystem.IsLinux() || !gate.CanWrite) return;
            // A concurrent fork retains the open file description until exec. Closing
            // just our descriptor would leave the next checkpoint spuriously blocked.
            const int unlock = 8, interrupted = 4;
            int fd = (int)gate.SafeFileHandle.DangerousGetHandle();
            while (LockFile(fd, unlock) != 0)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error != interrupted) throw new IOException("Cannot release the checkpoint lock.", error);
            }
        }
    }

    internal static FileStream AcquireLock(string path)
    {
        CheckFile(path);
        if (!OperatingSystem.IsLinux()) return CreatePrivateFile(path, FileMode.OpenOrCreate);

        const int writeOnly = 1, create = 0x40, nonBlocking = 0x800, closeOnExec = 0x80000;
        const int exclusive = 2, noWait = 4;
        bool arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
        int noFollow = arm ? 0x8000 : 0x20000;
        int fd = OpenLock(path, writeOnly | create | nonBlocking | closeOnExec | noFollow, 0x180);
        if (fd < 0) throw new IOException("Cannot open the checkpoint lock.", Marshal.GetLastPInvokeError());
        var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(fd, ownsHandle: true);
        try
        {
            if (!IsRegular("", fd)) throw new IOException("The checkpoint lock must be a regular file.");
            if (LockFile(fd, exclusive | noWait) != 0)
                throw new IOException("Cannot acquire this workspace's checkpoint lock.", Marshal.GetLastPInvokeError());
            return new FileStream(handle, FileAccess.Write);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static FileStream CreatePrivateFile(string path, FileMode mode = FileMode.CreateNew)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }
}
