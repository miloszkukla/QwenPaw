using System.Diagnostics;
using System.Text;

namespace QwenPaw.Coding;

internal static class GitRunner
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static string NullDevice => OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    private static string Executable()
    {
        string binary = OperatingSystem.IsWindows() ? "git.exe" : "git";
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string folder = entry.Trim('"');
            if (!Path.IsPathFullyQualified(folder))
                continue;
            string candidate = Path.Combine(folder, binary);
            if (File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException("Install Git and put its executable on the desktop host's PATH.");
    }

    private static ProcessStartInfo StartInfo(string root, IReadOnlyList<string> args)
    {
        var info = new ProcessStartInfo(Executable())
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            StandardInputEncoding = Utf8,
            CreateNoWindow = true
        };
        // Never inherit a host's repository selection, injected Git options or provider credentials.
        info.Environment.Clear();
        foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TMP", "TEMP", "TMPDIR" })
        {
            if (Environment.GetEnvironmentVariable(key) is { } value)
                info.Environment[key] = value;
        }
        info.Environment["LC_ALL"] = "C";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_ALLOW_PROTOCOL"] = "";
        info.Environment["GIT_PROTOCOL_FROM_USER"] = "0";
        info.Environment["GIT_NO_LAZY_FETCH"] = "1";
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = NullDevice;
        info.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        info.Environment["GIT_LITERAL_PATHSPECS"] = "1";
        info.Environment["GIT_CEILING_DIRECTORIES"] = Directory.GetParent(root)!.FullName;
        info.ArgumentList.Add("--no-pager");
        foreach (var setting in new[]
        {
            "core.fsmonitor=false", "core.quotepath=false", "color.ui=false", "core.bigFileThreshold=16m",
            $"core.hooksPath={NullDevice}", "protocol.allow=never", "submodule.recurse=false",
            "maintenance.auto=false", "gc.auto=0", "commit.gpgsign=false", "log.showSignature=false"
        })
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(setting);
        }
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        return info;
    }

    internal static async Task<string> RunAsync(string root, IReadOnlyList<string> args, CancellationToken token,
        string? input = null, bool allowOne = false)
    {
        token.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(args[0] == "worktree" ? 60 : 30));
        using var process = new Process { StartInfo = StartInfo(root, args) };
        process.Start();
        using var stop = timeout.Token.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });

        var output = ReadAsync(process.StandardOutput.BaseStream, 4 * 1024 * 1024, timeout.Token);
        var errors = ReadAsync(process.StandardError.BaseStream, 64 * 1024, timeout.Token);
        try
        {
            try
            {
                if (input != null)
                    await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (IOException) when (process.HasExited && process.ExitCode != 0) { }
            await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            string stdout = await output.ConfigureAwait(false);
            string stderr = await errors.ConfigureAwait(false);
            if (process.ExitCode == 0 || process.ExitCode == 1 && allowOne)
                return stdout;
            string detail = stderr.Trim();
            if (detail.Length == 0)
                detail = stdout.Trim();
            if (detail.Length == 0)
                detail = $"Git exited with code {process.ExitCode}.";
            throw new GitException(detail.Length <= 4096 ? detail : detail[..4096], process.ExitCode);
        }
        catch (Exception ex) when (timeout.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("The local Git operation timed out.", ex);
        }
        finally
        {
            if (!process.HasExited)
            {
                timeout.Cancel();
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> ReadAsync(Stream stream, int limit, CancellationToken token)
    {
        // Drain both streams concurrently even after the cap. A blocked stderr pipe must
        // never deadlock Git, and a partial status or path list must never be applied.
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[32 * 1024];
        bool overflow = false;
        int read;
        while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) != 0)
        {
            overflow |= read > limit - buffer.Length;
            if (!overflow)
                buffer.Write(chunk, 0, read);
        }
        if (overflow)
            throw new InvalidDataException("Git output exceeded its limit. Select a smaller change set.");
        try
        {
            return Utf8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("This Git output contains non-UTF-8 names or text.", ex);
        }
    }
}
