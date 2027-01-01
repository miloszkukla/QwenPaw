using System.Diagnostics;
using System.Text;
using QwenPaw.Variables;

namespace QwenPaw.Workspace;

public sealed partial class WorkspaceService
{
    private async Task<(string Text, bool Error)> ShellAsync(string command, string cwd,
        double timeout, ShellVariables? variables, CancellationToken token, bool forScroll)
    {
        if (!allowShell)
            throw new UnauthorizedAccessException("Shell commands are disabled.");
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        if (command.Length > 16_000 || command.Contains('\0'))
            throw new ArgumentException("Enter a command of at most 16,000 characters.");
        if (!double.IsFinite(timeout) || timeout <= 0 || timeout > 120)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Choose a timeout between 0 and 120 seconds.");
        using var directory = new WorkspacePath(this, cwd);
        if (!Directory.Exists(directory.FullName))
            throw new DirectoryNotFoundException("Choose a workspace folder for the command.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
        try
        {
            using var input = Isolation == WorkspaceIsolation.Required
                ? await SnapshotAsync(deadline.Token).ConfigureAwait(false) : null;
            var info = input == null
                ? HostCommand(command, directory.Relative)
                : IsolatedCommand(input.Path, directory.Relative, command);
            if (variables is { Count: > 0 })
            {
                // Bubblewrap inherits only this prepared, empty environment plus selected
                // names. Never place private values in --setenv or other process arguments.
                if (input != null) info.ArgumentList.Remove("--clearenv");
                variables.ApplyTo(info);
            }
            return await RunProcessAsync(info, deadline.Token, variables, forScroll).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return ($"Command timed out after {timeout} seconds.", true);
        }
    }

    private ProcessStartInfo HostCommand(string command, string relative)
    {
        bool windows = OperatingSystem.IsWindows();
        var info = new ProcessStartInfo
        {
            FileName = windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh",
            WorkingDirectory = Path.Combine(Root, relative),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            UseShellExecute = false
        };
        info.Environment.Clear();
        if (windows)
        {
            info.Arguments = $"/d /s /c \"{command}\"";
            info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            info.Environment["PATH"] = Environment.SystemDirectory;
            info.Environment["USERPROFILE"] = Root;
            info.Environment["COMSPEC"] = info.FileName;
        }
        else
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(command);
            info.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
            info.Environment["HOME"] = Root;
            info.Environment["LANG"] = "C.UTF-8";
        }

        return info;
    }

    private static async Task<(string Text, bool Error)> RunProcessAsync(ProcessStartInfo info, CancellationToken token,
        ShellVariables? variables = null, bool forScroll = false)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException("The host shell did not start.");
        process.StandardInput.Close();
        try
        {
            if (forScroll && variables == null) return await CaptureScrollAsync(process, token).ConfigureAwait(false);
            var stdout = DrainAsync(process.StandardOutput, token);
            var stderr = DrainAsync(process.StandardError, token);
            await Task.WhenAll(process.WaitForExitAsync(token), stdout, stderr).ConfigureAwait(false);
            string text = await stdout.ConfigureAwait(false);
            string errors = await stderr.ConfigureAwait(false);
            if (variables != null)
            {
                text = variables.Redact(text);
                errors = variables.Redact(errors);
            }
            string output = $"Exit code {process.ExitCode}\n{text}";
            if (errors.Length != 0)
                output += "\nStandard error\n" + errors;
            if (WorkspaceText.ContainsCredentials(output))
                return ("Command output appears to contain credentials and was withheld.", true);
            return (output, process.ExitCode != 0);
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
        }
    }

    private static async Task<string> DrainAsync(StreamReader reader, CancellationToken token)
    {
        const int cap = MaxToolChars / 2 - 100;
        var output = new StringBuilder();
        var buffer = new char[4096];
        bool truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            int take = Math.Min(cap - output.Length, count);
            output.Append(buffer, 0, take);
            truncated |= take != count;
        }
        if (truncated)
            output.Append("\n[Output truncated.]");
        return output.ToString();
    }
}
