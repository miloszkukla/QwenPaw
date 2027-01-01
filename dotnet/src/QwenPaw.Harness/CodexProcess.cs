using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Harness;

public sealed partial class CodexLoop
{
    private static readonly string[] InheritedVariables =
    [
        "HOME", "PATH", "CODEX_HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "HOMEDRIVE", "HOMEPATH",
        "SystemRoot", "WINDIR", "PATHEXT", "TMP", "TEMP", "TMPDIR", "LANG", "LC_ALL", "LC_CTYPE", "TZ",
        "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_RUNTIME_DIR",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "NO_PROXY", "no_proxy"
    ];

    private static readonly string[] ProxyVariables =
        ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"];

    // Null represents a verified context overflow before any assistant output.
    private async Task<StepResult?> RunStepAsync(ProviderProfile provider, StepInput input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        static bool Invalid(string value) => string.IsNullOrWhiteSpace(value) || value.StartsWith('-') || value.Any(char.IsControl);
        if (Invalid(provider.Model) ||
            (!string.IsNullOrWhiteSpace(provider.ReasoningEffort) && Invalid(provider.ReasoningEffort)) ||
            (!string.IsNullOrWhiteSpace(provider.ServiceTier) && Invalid(provider.ServiceTier)))
            throw new ArgumentException("Invalid Codex model, reasoning effort or service tier.");
        try
        {
            var workingDirectory = Directory.CreateTempSubdirectory("qwenpaw-codex-");
            try
            {
                return await LaunchAsync(provider, input, workingDirectory, token).ConfigureAwait(false);
            }
            finally
            {
                workingDirectory.Delete(recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or Win32Exception or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException or JsonException or OperationCanceledException)
        {
            // Diagnostics may contain the entire request, CLI account details or a local path.
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException(ex switch
            {
                Win32Exception => "Install the Codex CLI or set CODEX_BINARY, then run codex login.",
                OperationCanceledException => "Codex did not close the request in time.",
                InvalidDataException or JsonException => "Codex returned an invalid or oversized response.",
                _ => "Codex could not complete the request. Check codex login status, model and CLI version."
            });
        }
    }

    internal ProcessStartInfo CreateStartInfo(DirectoryInfo workingDirectory)
    {
        var executable = _environment("CODEX_BINARY");
        if (OperatingSystem.IsWindows())
            executable = CodexExecutable.Windows(executable, _environment("PATH"), RuntimeInformation.OSArchitecture)
                ?? throw new Win32Exception(2);
        var start = new ProcessStartInfo(string.IsNullOrEmpty(executable) ? "codex" : executable)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workingDirectory.FullName
        };
        start.Environment.Clear();
        foreach (var name in InheritedVariables)
            if (_environment(name) is { } value)
                start.Environment[name] = value;
        foreach (var name in ProxyVariables)
            if (_environment(name) is { } proxy && Uri.TryCreate(proxy, UriKind.Absolute, out var uri)
                && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.PathAndQuery == "/" && uri.Fragment.Length == 0)
                start.Environment[name] = proxy;

        return start;
    }

    private async Task<StepResult?> LaunchAsync(ProviderProfile provider, StepInput input,
        DirectoryInfo workingDirectory, CancellationToken token)
    {
        var start = CreateStartInfo(workingDirectory);
        var schemaPath = Path.Combine(workingDirectory.FullName, "response.schema.json");
        await File.WriteAllTextAsync(schemaPath, Schema, token).ConfigureAwait(false);
        foreach (var arg in new[] { "exec", "--ephemeral", "--ignore-user-config", "--ignore-rules",
            "--no-read-memories", "--no-subagents", "--web-search", "disabled", "--sandbox", "read-only",
            "--skip-git-repo-check", "--output-schema", schemaPath, "--json", "--model", provider.Model })
            start.ArgumentList.Add(arg);
        foreach (var flag in new[] { "apps", "plugins", "multi_agent_v2", "shell_tool", "unified_exec", "code_mode" })
        {
            start.ArgumentList.Add("--disable");
            start.ArgumentList.Add(flag);
        }
        if (!string.IsNullOrWhiteSpace(provider.ReasoningEffort))
        {
            start.ArgumentList.Add("--effort");
            start.ArgumentList.Add(provider.ReasoningEffort);
        }
        if (!string.IsNullOrWhiteSpace(provider.ServiceTier))
        {
            start.ArgumentList.Add("--service-tier");
            start.ArgumentList.Add(provider.ServiceTier);
        }
        foreach (var image in input.Images)
        {
            var path = Path.Combine(workingDirectory.FullName, $"{Guid.NewGuid():N}.{image.Extension}");
            await File.WriteAllBytesAsync(path, image.Bytes, token).ConfigureAwait(false);
            start.ArgumentList.Add("--image");
            start.ArgumentList.Add(path);
        }
        start.ArgumentList.Add("-");

        using var process = new Process { StartInfo = start };
        token.ThrowIfCancellationRequested();
        process.Start();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var registration = lifetime.Token.Register(() => Stop(process));
        var pending = new List<Task>();
        try
        {
            // Drain both pipes while writing a potentially large prompt. A terminal event or
            // process exit starts a short grace period for remaining pipes and CLI shutdown.
            void Closing() => lifetime.CancelAfter(TimeSpan.FromSeconds(10));
            var exit = process.WaitForExitAsync(CancellationToken.None);
            pending.Add(exit);
            var events = new CodexEvents();
            var output = events.ReadAsync(process.StandardOutput.BaseStream, Closing, lifetime.Token);
            pending.Add(output);
            pending.Add(DiscardErrorsAsync(process.StandardError.BaseStream, lifetime.Token));
            var sent = SendAsync(process.StandardInput.BaseStream, input.Prompt, lifetime.Token);
            pending.Add(sent);
            while (pending.Count != 0)
            {
                var done = await Task.WhenAny(pending).WaitAsync(lifetime.Token).ConfigureAwait(false);
                await done.ConfigureAwait(false);
                pending.Remove(done);
                if (done == exit || done == output) Closing();
            }
            lifetime.Token.ThrowIfCancellationRequested();
            return events.Complete(process.ExitCode, await sent.ConfigureAwait(false));
        }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            try { process.Kill(); }
            catch (Exception retry) when (retry is InvalidOperationException or Win32Exception or NotSupportedException) { }
        }
    }

    private static async Task<bool> SendAsync(Stream stream, byte[] prompt, CancellationToken token)
    {
        try
        {
            await using (stream.ConfigureAwait(false))
                await stream.WriteAsync(prompt, token).ConfigureAwait(false);
            return true;
        }
        catch (IOException)
        {
            // The CLI may reject the request before reading the whole prompt. Such a process
            // can report a failure, but cannot supply an answer or authorize a tool call.
            return false;
        }
    }

    private static async Task DiscardErrorsAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[16384];
        var remaining = 2 * 1024 * 1024;
        while (await stream.ReadAsync(buffer, token).ConfigureAwait(false) is var count && count != 0)
            if ((remaining -= count) < 0)
                throw new InvalidDataException();
    }
}
