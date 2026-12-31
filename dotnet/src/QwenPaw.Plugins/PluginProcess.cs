using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Plugins;

internal static class PluginProcess
{
    private static long generation;

    private static string DotNet()
    {
        string host = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string current = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", host));
        if (File.Exists(current))
            return current;
        string? selected = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (selected != null && Path.IsPathFullyQualified(selected) && File.Exists(Path.Combine(selected, host)))
            return Path.Combine(selected, host);
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string folder = entry.Trim('"');
            if (Path.IsPathFullyQualified(folder) && File.Exists(Path.Combine(folder, host)))
                return Path.Combine(folder, host);
        }
        throw new FileNotFoundException("A .NET host is required to run this plugin.");
    }

    private static ProcessStartInfo Launch(string stage, string temp, string backend)
    {
        string entry = Path.Combine(stage, backend);
        bool managed = entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var info = new ProcessStartInfo(managed ? DotNet() : entry)
        {
            UseShellExecute = false,
            WorkingDirectory = stage,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (managed)
        {
            info.ArgumentList.Add("exec");
            info.ArgumentList.Add(entry);
        }
        info.Environment.Clear();
        if (OperatingSystem.IsWindows())
            info.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        foreach (string name in new[] { "TEMP", "TMP", "TMPDIR" })
            info.Environment[name] = temp;
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        info.Environment["DOTNET_NOLOGO"] = "1";
        return info;
    }

    internal static async Task<PluginResult> RunAsync(PluginInfo plugin, PluginTool tool, ChatSpec chat,
        string toolCallId, JsonElement arguments, JsonElement config, CancellationToken token)
    {
        var temp = Directory.CreateTempSubdirectory("paw-tool-");
        try
        {
            string stage = temp.CreateSubdirectory("package").FullName;
            string actual = await Task.Run(() => PluginFiles.Digest(plugin.SourcePath, plugin.Backend!,
                destination: stage, token: token), token).ConfigureAwait(false);
            if (actual != plugin.Revision)
                throw new UnauthorizedAccessException("The plugin changed during launch.");
            var identity = new WorkerIdentity(plugin.Id, Guid.NewGuid().ToString("N"), Interlocked.Increment(ref generation));
            var start = Launch(stage, temp.FullName, plugin.Backend!);
            token.ThrowIfCancellationRequested();
            using var worker = Process.Start(start) ?? throw new InvalidOperationException("The plugin worker did not start.");
            var pipe = new PluginPipe(worker.StandardOutput.BaseStream, worker.StandardInput.BaseStream);
            var protocol = new WorkerProtocol(pipe, identity);
            // Drain diagnostics to avoid pipe deadlocks. They may contain private configuration.
            using var drain = new CancellationTokenSource();
            var errors = worker.StandardError.BaseStream.CopyToAsync(Stream.Null, drain.Token);
            try
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
                startup.CancelAfter(TimeSpan.FromSeconds(10));
                await protocol.StartAsync(plugin, stage, config, startup.Token).WaitAsync(startup.Token).ConfigureAwait(false);
                using var call = CancellationTokenSource.CreateLinkedTokenSource(token);
                call.CancelAfter(TimeSpan.FromSeconds(tool.TimeoutSeconds));
                PluginResult result;
                try
                {
                    result = await protocol.InvokeAsync(chat, toolCallId, tool, arguments, call.Token)
                        .WaitAsync(call.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                    try
                    {
                        await protocol.CancelAsync(cancel.Token).WaitAsync(cancel.Token).ConfigureAwait(false);
                        await worker.WaitForExitAsync(cancel.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException) { }
                    throw;
                }
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await protocol.StopAsync(stop.Token).WaitAsync(stop.Token).ConfigureAwait(false);
                await worker.WaitForExitAsync(stop.Token).ConfigureAwait(false);
                if (worker.ExitCode != 0)
                    throw new InvalidDataException("Worker shutdown failed.");
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("The worker exceeded its deadline. The tool may have run.", ex);
            }
            finally
            {
                if (!worker.HasExited)
                {
                    try { worker.Kill(entireProcessTree: true); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await worker.WaitForExitAsync(cleanup.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
                drain.Cancel();
                try { await errors.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException) { }
            }
        }
        finally
        {
            try { temp.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
