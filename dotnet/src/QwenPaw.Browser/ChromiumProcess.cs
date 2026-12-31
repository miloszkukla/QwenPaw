using System.Diagnostics;
using System.IO.Pipes;

namespace QwenPaw.Browser;

/// <summary>One guest profile and a pair of private pipes. No existing browser, socket or extension is attached.</summary>
internal sealed class ChromiumProcess : IAsyncDisposable
{
    private readonly DirectoryInfo profile;
    private readonly Process process;
    private readonly Task diagnostics;
    private readonly CancellationTokenSource stop = new();
    internal Stream Commands { get; }
    internal Stream Responses { get; }
    internal bool Exited => process.HasExited;

    private ChromiumProcess(DirectoryInfo profile, Process process, Stream commands, Stream responses)
    {
        this.profile = profile;
        this.process = process;
        Commands = commands;
        Responses = responses;
        diagnostics = process.StandardError.BaseStream.CopyToAsync(Stream.Null, stop.Token);
    }

    internal static string? Locate()
    {
        string[] candidates;
        if (OperatingSystem.IsWindows())
        {
            candidates = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.LocalApplicationData }.SelectMany(folder =>
                new[] { @"Google\Chrome\Application\chrome.exe", @"Microsoft\Edge\Application\msedge.exe",
                    @"Chromium\Application\chrome.exe" }.Select(file => Path.Combine(Environment.GetFolderPath(folder), file))).ToArray();
        }
        else if (OperatingSystem.IsMacOS())
        {
            candidates = ["/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
                "/Applications/Chromium.app/Contents/MacOS/Chromium",
                "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"];
        }
        else
        {
            candidates = ["/opt/google/chrome/chrome", "/usr/lib/chromium/chromium", "/usr/lib/chromium-browser/chromium-browser",
                "/usr/bin/chromium", "/usr/bin/chromium-browser", "/usr/bin/google-chrome", "/opt/microsoft/msedge/msedge"];
        }
        return candidates.FirstOrDefault(x => Path.IsPathFullyQualified(x) && File.Exists(x));
    }

    internal static ChromiumProcess Launch(BrowserPolicy policy)
    {
        var options = policy.Options;
        string executable = options.ExecutablePath ?? Locate() ??
            throw new FileNotFoundException("Install Chromium or choose its local executable in browser settings.");
        var temp = Directory.CreateTempSubdirectory("paw-web-");
        AnonymousPipeServerStream? commands = null, responses = null;
        Process? process = null;
        try
        {
            bool windows = OperatingSystem.IsWindows();
            var info = new ProcessStartInfo(windows ? executable : "/bin/sh")
            {
                UseShellExecute = false,
                RedirectStandardInput = !windows,
                RedirectStandardOutput = !windows,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = temp.FullName
            };
            info.Environment.Clear();
            if (windows)
            {
                commands = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
                responses = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                info.ArgumentList.Add($"--remote-debugging-io-pipes={commands.GetClientHandleAsString()},{responses.GetClientHandleAsString()}");
                info.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
                info.Environment["USERPROFILE"] = temp.FullName;
                info.Environment["LOCALAPPDATA"] = temp.FullName;
                info.Environment["APPDATA"] = temp.FullName;
            }
            else
            {
                // POSIX Chromium reads descriptor 3 and writes descriptor 4. Only this
                // constant descriptor mapping is shell syntax. All values are literal argv.
                info.ArgumentList.Add("-c");
                info.ArgumentList.Add("exec \"$@\" 3<&0 4>&1 </dev/null >/dev/null");
                info.ArgumentList.Add("qwenpaw-chromium");
                info.ArgumentList.Add(executable);
                info.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
                info.Environment["HOME"] = temp.FullName;
                info.Environment["XDG_CONFIG_HOME"] = temp.FullName;
                info.Environment["XDG_CACHE_HOME"] = temp.FullName;
                if (!options.Headless)
                {
                    foreach (string key in new[] { "DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY", "XDG_RUNTIME_DIR" })
                        if (Environment.GetEnvironmentVariable(key) is { } value)
                            info.Environment[key] = value;
                }
            }

            foreach (string key in new[] { "TMPDIR", "TEMP", "TMP" })
                info.Environment[key] = temp.FullName;
            foreach (string arg in new[]
            {
                "--remote-debugging-pipe", $"--user-data-dir={Path.Combine(temp.FullName, "profile")}",
                "--disable-background-networking", "--disable-component-update", "--disable-default-apps", "--disable-sync",
                "--disable-extensions", "--disable-dev-shm-usage", "--disable-quic", "--no-first-run",
                "--no-default-browser-check", "--disable-breakpad", "--no-pings",
                "--password-store=basic", "--use-mock-keychain", "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
                "--disable-features=OptimizationHints,MediaRouter,OptimizationGuideModelDownloading,AutofillServerCommunication",
                "--window-size=1280,800"
            })
                info.ArgumentList.Add(arg);
            if (policy.Options.AllowedOrigins is { } origins)
            {
                // A failed proxy for all URLs except exact grants also covers the interval
                // before a new target's request interception is installed. No listener runs.
                info.ArgumentList.Add("--proxy-server=http://qwenpaw-denied.invalid:9");
                info.ArgumentList.Add("--proxy-bypass-list=<-loopback>;" + string.Join(';', origins.Select(url =>
                {
                    var uri = new Uri(url);
                    return $"{uri.Scheme}://{uri.Host}:{uri.Port}";
                })));
                info.ArgumentList.Add(policy.NumericOriginsOnly
                    ? "--host-resolver-rules=MAP * ~NOTFOUND," +
                      string.Join(',', origins.Select(url => $"EXCLUDE {new Uri(url).Host}"))
                    : "--host-resolver-rules=MAP qwenpaw-denied.invalid ~NOTFOUND");
            }
            if (options.Headless)
                info.ArgumentList.Add("--headless=new");
            info.ArgumentList.Add("about:blank");
            process = Process.Start(info) ?? throw new InvalidOperationException("Chromium failed to start.");
            if (!windows)
                return new(temp, process, process.StandardInput.BaseStream, process.StandardOutput.BaseStream);
            commands!.DisposeLocalCopyOfClientHandle();
            responses!.DisposeLocalCopyOfClientHandle();
            return new(temp, process, commands, responses);
        }
        catch
        {
            if (process != null)
            {
                Kill(process);
                process.Dispose();
            }
            commands?.Dispose();
            responses?.Dispose();
            Delete(temp);
            throw;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static bool Delete(DirectoryInfo profile)
    {
        try { profile.Delete(recursive: true); return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (!process.HasExited)
                Kill(process);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            stop.Cancel();
            Commands.Dispose();
            Responses.Dispose();
            try { await diagnostics.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException) { }
            stop.Dispose();
            process.Dispose();
            for (int attempt = 0; attempt < 6 && !Delete(profile); attempt++)
                await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1))).ConfigureAwait(false);
        }
    }
}
