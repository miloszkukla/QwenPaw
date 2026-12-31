using System.Diagnostics;

namespace QwenPaw.Workspace;

public sealed partial class WorkspaceService
{
    private sealed class ShellInput : IDisposable
    {
        private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("paw-sh-");
        public string Path => folder.FullName;
        public void Dispose() => folder.Delete(recursive: true);
    }

    private static string IsolationExecutable()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/bwrap"))
            throw new IOException("Required shell isolation is unavailable. This host needs Linux and Bubblewrap.");
        return "/usr/bin/bwrap";
    }

    /// <summary>Exercise the actual isolation flags with a constant command and an empty disposable workspace.</summary>
    public static async Task<WorkspaceIsolationStatus> CheckIsolationAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var input = new ShellInput();
            var info = IsolatedCommand(input.Path, ".", "printf isolation-ready");
            var result = await RunProcessAsync(info, budget.Token).ConfigureAwait(false);
            if (!result.Error && result.Text == "Exit code 0\nisolation-ready")
                return new(true, "Linux Bubblewrap is available with a private network and read-only workspace snapshot.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or
            InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return new(false, "Required isolation is unavailable. Check Linux Bubblewrap, namespace support and local policy.");
    }

    private static ProcessStartInfo IsolatedCommand(string input, string cwd, string command)
    {
        var info = new ProcessStartInfo(IsolationExecutable())
        {
            WorkingDirectory = input,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            UseShellExecute = false
        };
        info.Environment.Clear();
        void Add(params string[] values)
        {
            foreach (string value in values) info.ArgumentList.Add(value);
        }

        // All required namespaces must succeed. Host paths are never used as writable mounts.
        Add("--unshare-user", "--unshare-ipc", "--unshare-pid", "--unshare-net", "--unshare-uts",
            "--disable-userns", "--assert-userns-disabled", "--die-with-parent", "--new-session", "--cap-drop", "ALL",
            "--clearenv", "--setenv", "HOME", "/tmp", "--setenv", "TMPDIR", "/tmp",
            "--setenv", "PATH", "/usr/bin:/bin", "--setenv", "LANG", "C.UTF-8");
        foreach (var path in new[] { "/bin", "/lib", "/lib64", "/usr/bin", "/usr/lib", "/usr/lib64" })
            if (Directory.Exists(path)) Add("--ro-bind", path, path);
        Add("--dev", "/dev", "--proc", "/proc", "--size", "67108864", "--tmpfs", "/tmp",
            "--ro-bind", input, "/workspace", "--remount-ro", "/", "--chdir",
            cwd == "." ? "/workspace" : "/workspace/" + cwd, "--", "/bin/sh", "-c", command);
        return info;
    }

    private Task<ShellInput> SnapshotAsync(CancellationToken token) => Task.Run(() =>
    {
        IsolationExecutable();
        var input = new ShellInput();
        try
        {
            if (input.Path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new IOException("Shell scratch storage must be outside the workspace.");
            long total = 0;
            const int limit = 128 * 1024 * 1024;
            foreach (var entry in Walk(".", recursive: true, search: false, token))
            {
                string target = Path.Combine(input.Path, entry.Path);
                if (entry.IsDirectory)
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                if (entry.Size > MaxFileBytes || entry.Size + total > limit)
                    throw new IOException("Isolated shell input exceeds 32 MiB per file or 128 MiB total.");
                byte[] bytes;
                try
                {
                    bytes = ReadFile(entry.Path, MaxFileBytes, token);
                    WorkspaceText.CheckDownload(bytes);
                }
                catch (UnauthorizedAccessException) { continue; }
                total += bytes.Length;
                if (total > limit) throw new IOException("Isolated shell input exceeds 128 MiB.");
                token.ThrowIfCancellationRequested();
                File.WriteAllBytes(target, bytes);
            }
            token.ThrowIfCancellationRequested();
            return input;
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }, token);
}
