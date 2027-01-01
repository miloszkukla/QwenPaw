using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Providers;

namespace QwenPaw.Local;

/// <summary>One isolated llama-server process with an ephemeral loopback port and credential.</summary>
public sealed class LocalModelServer : IAsyncDisposable
{
    private const string ParentSignalTool = "/usr/bin/setpriv";
    private readonly Process _process;
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int> _port = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private LoopbackCredential? _credential;
    private PiccoloTransport? _decision;
    private Task? _shutdown;
    private ProviderProfile? _profile;
    private bool _started;

    private LocalModelServer(ProcessStartInfo start)
    {
        _process = new Process { StartInfo = start, EnableRaisingEvents = true };
        _process.OutputDataReceived += OnOutput;
        _process.ErrorDataReceived += OnOutput;
        _process.Exited += (_, _) =>
        {
            _exited.TrySetResult();
            _port.TrySetResult(0);
            _credential?.Dispose();
            _decision?.Dispose();
        };
    }

    internal PiccoloTransport Decision => _decision ?? throw new InvalidOperationException("The decision service is starting.");
    public ProviderProfile Profile => _profile ?? throw new InvalidOperationException("The local model is starting.");
    public bool IsRunning => _started && _shutdown == null && !_process.HasExited;
    public int ProcessId => _process.Id;
    public int Threads { get; private init; }

    public static int RecommendedThreads()
    {
        int cores = Environment.ProcessorCount;
        int normal = Math.Clamp(cores - 1, 1, 8);
        if (!OperatingSystem.IsLinux()) return normal;
        try
        {
            // More runnable work than cores can make inference threads spend most
            // of their time waiting for one another at synchronization barriers.
            if (double.TryParse(File.ReadAllText("/proc/loadavg").Split(' ')[0], CultureInfo.InvariantCulture,
                out double load) && load >= cores) return Math.Min(normal, 2);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return normal;
    }

    public static Task<LocalModelServer> StartAsync(LocalModelFiles files, LocalModelOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Release?.IsPiccolo == true)
            throw new ArgumentException("Use PiccoloServer for a decision model.", nameof(files));
        if (options == null && files.Registration is { } registered)
            options = new(Model: registered.Entry.Alias);
        return StartCoreAsync(files, options ?? new(), cancellationToken);
    }

    internal static async Task<LocalModelServer> StartCoreAsync(LocalModelFiles files, LocalModelOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool decision = files.Release?.IsPiccolo == true;
        if (string.IsNullOrWhiteSpace(options.Model) || options.Model[0] == '-'
            || options.Model.Any(c => c == ',' || char.IsControl(c)))
            throw new ArgumentException("Choose a single model alias.", nameof(options));
        if (options.ContextSize < 512 || options.MaxTokens < 1 || options.MaxTokens >= options.ContextSize || options.Threads < 0)
            throw new ArgumentException("Use a positive token budget smaller than the model context and a nonnegative thread count.", nameof(options));
        if (options.ReasoningBudget is { } budget && (!options.Thinking || budget < 1 || budget >= options.MaxTokens))
            throw new ArgumentException("A reasoning budget requires thinking and must leave room for the reply.", nameof(options));

        files.Registration?.Check(files);
        var executable = Path.GetFullPath(files.ServerPath);
        var model = Path.GetFullPath(files.ModelPath);
        if (!File.Exists(executable))
            throw new FileNotFoundException("The llama-server executable is missing.", executable);
        if (!File.Exists(model))
            throw new FileNotFoundException("The local model is missing.", model);
        using var verified = files.Registration is { } registration
            ? await registration.OpenAsync(files, cancellationToken).ConfigureAwait(false) : null;
        if (files.Release is { } release && (Path.GetFileName(executable) != release.Executable
            || !await RuntimeArchive.VerifyAsync(release, Path.GetDirectoryName(executable)!, cancellationToken).ConfigureAwait(false)))
            throw new InvalidDataException("Local runtime verification failed. Reinstall llama.cpp.");
        var pinned = files.Release?.DecisionModel ?? (files.VerifyFlash ? RuntimeRelease.Flash : null);
        if (pinned != null && !await LocalModelInstaller.IsVerifiedAsync(model, pinned, cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("Local model verification failed. Reinstall the pinned model.");

        await using (var stream = File.OpenRead(model))
        {
            var header = new byte[8];
            if (stream.Length < 24)
                throw new InvalidDataException("The selected GGUF file is incomplete.");
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            if (!header.AsSpan(0, 4).SequenceEqual("GGUF"u8) || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)) is not (2 or 3))
                throw new InvalidDataException("Select a GGUF v2 or v3 model.");
        }

        var key = RandomNumberGenerator.GetHexString(64);
        if (options.Threads == 0) options = options with { Threads = RecommendedThreads() };
        var start = CreateStartInfo(executable, model, options, decision);
        var server = new LocalModelServer(start) { Threads = options.Threads };
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            files.Registration?.Check(files);
            verified?.CheckCurrent();
            start.Environment["LLAMA_API_KEY"] = key;
            await StartChildAsync(server._process, server._exited.Task).ConfigureAwait(false);
            server._started = true;
            AppDomain.CurrentDomain.ProcessExit += server.OnHostExit;
            server._process.BeginOutputReadLine();
            server._process.BeginErrorReadLine();
            await server.WaitForModelAsync(options, key, decision, cancellationToken).ConfigureAwait(false);
            files.Registration?.Check(files);
            verified?.CheckCurrent();
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            start.Environment.Remove("LLAMA_API_KEY");
        }
    }

    internal static Task StartChildAsync(Process process, Task exited)
    {
        void Launch()
        {
            if (!process.Start())
                throw new InvalidOperationException("Could not start llama-server.");
        }

        if (process.StartInfo.FileName != ParentSignalTool)
        {
            Launch();
            return Task.CompletedTask;
        }

        // Linux's PR_SET_PDEATHSIG watches the creating thread. A pool worker can retire
        // during prompt evaluation, so keep a dedicated creator alive until this child exits.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new Thread(() =>
        {
            try
            {
                Launch();
            }
            catch (Exception ex)
            {
                started.TrySetException(ex);
                return;
            }
            started.TrySetResult();
            exited.GetAwaiter().GetResult();
        }) { IsBackground = true, Name = "QwenPaw local model" };
        owner.UnsafeStart();
        return started.Task;
    }

    private static ProcessStartInfo CreateStartInfo(string executable, string model, LocalModelOptions options, bool decision)
    {
        // setpriv arms Linux's parent-death signal before exec. Other platforms still
        // get explicit process-tree cleanup on normal host exit and disposal.
        var useParentSignal = OperatingSystem.IsLinux() && File.Exists(ParentSignalTool);
        var start = new ProcessStartInfo(useParentSignal ? ParentSignalTool : executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        // Avoid inherited LLAMA_ARG_*, cloud tokens, proxy or library search overrides.
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE", "LOCALAPPDATA", "LANG" })
            if (Environment.GetEnvironmentVariable(name) is { } value)
                start.Environment[name] = value;

        if (useParentSignal)
        {
            start.ArgumentList.Add("--pdeathsig=TERM");
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(executable);
        }
        var threads = options.Threads.ToString(CultureInfo.InvariantCulture);
        foreach (var argument in new[]
        {
            "--host", "127.0.0.1", "--port", "0", "--model", model, "--alias", options.Model,
            "--ctx-size", options.ContextSize.ToString(CultureInfo.InvariantCulture),
            "--threads", threads, "--threads-batch", threads, "--parallel", "1",
            "--poll", "0", "--poll-batch", "0",
            "--offline",
            "--no-webui", "--no-agent", "--no-slots", "--no-webui-mcp-proxy", "--no-warmup"
        })
            start.ArgumentList.Add(argument);
        if (decision)
        {
            // Piccolo needs one full, bidirectional attention pass with no truncation or prompt reuse.
            var context = options.ContextSize.ToString(CultureInfo.InvariantCulture);
            foreach (var argument in new[]
            {
                "--batch-size", context, "--ubatch-size", context, "--no-cache-prompt", "--cache-ram", "0",
                "--no-context-shift", "--gpu-layers", OperatingSystem.IsMacOS() ? "auto" : "0"
            })
                start.ArgumentList.Add(argument);
            return start;
        }
        start.ArgumentList.Add("--reasoning");
        start.ArgumentList.Add(options.Thinking ? "on" : "off");
        start.ArgumentList.Add("--jinja");
        if (options.ReasoningBudget is { } budget)
        {
            start.ArgumentList.Add("--reasoning-format");
            start.ArgumentList.Add("deepseek");
            start.ArgumentList.Add("--reasoning-budget");
            start.ArgumentList.Add(budget.ToString(CultureInfo.InvariantCulture));
        }
        return start;
    }

    private void OnOutput(object sender, DataReceivedEventArgs args)
    {
        // Let llama-server bind port zero itself. Never parse ports from model metadata
        // or persist the server log, which may contain model prompts and paths.
        const string marker = "listening on http://";
        if (args.Data is not { } line || _port.Task.IsCompleted)
            return;
        var index = line.IndexOf(marker, StringComparison.Ordinal);
        if (index >= 0 && Uri.TryCreate(line[(index + "listening on ".Length)..].Trim(), UriKind.Absolute, out var address)
            && address.Host is "127.0.0.1" or "localhost" && address.Port > 0)
            _port.TrySetResult(address.Port);
    }

    private async Task WaitForModelAsync(LocalModelOptions options, string key, bool decision, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var port = await _port.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (port == 0 || _process.HasExited)
                throw new InvalidOperationException("llama-server stopped during startup. Check the runtime, GGUF and available memory.");
            var url = $"http://127.0.0.1:{port}/v1";
            using var anonymous = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseProxy = false, UseCookies = false, MaxResponseHeadersLength = 16
            }) { MaxResponseContentBufferSize = 65536 };
            while (true)
            {
                if (_process.HasExited)
                    throw new InvalidOperationException("llama-server stopped while loading the model.");
                using var health = await anonymous.GetAsync(url + "/health", timeout.Token).ConfigureAwait(false);
                if (health.IsSuccessStatusCode)
                    break;
                if (health.StatusCode != HttpStatusCode.ServiceUnavailable)
                    throw new InvalidOperationException("The local model health check failed.");
                await Task.Delay(150, timeout.Token).ConfigureAwait(false);
            }
            using var denied = await anonymous.GetAsync(url + "/models", timeout.Token).ConfigureAwait(false);
            if (denied.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
                throw new InvalidOperationException("llama-server did not require authentication. The server was stopped.");

            if (decision)
            {
                _decision = new PiccoloTransport(port, key);
                await _decision.VerifyAsync(timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                if (_process.HasExited)
                    throw new InvalidOperationException("The local decision runtime stopped during startup.");
                return;
            }

            _credential = new LoopbackCredential(port, key, options.ReasoningBudget.HasValue);
            using var authorized = await _credential.Client.GetAsync(url + "/models", timeout.Token).ConfigureAwait(false);
            if (!authorized.IsSuccessStatusCode)
                throw new InvalidOperationException("The local model did not accept its session credential.");
            using var models = JsonDocument.Parse(await authorized.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
            if (!models.RootElement.GetProperty("data").EnumerateArray().Any(m => m.GetProperty("id").GetString() == options.Model))
                throw new InvalidOperationException("The local runtime did not load the requested model.");
            token.ThrowIfCancellationRequested();
            _profile = new("qwenpaw-local", "QwenPaw Local", ProviderKind.OpenAI, url,
                options.Model, _credential.Name, options.MaxTokens, ContextSize: options.ContextSize);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out while starting the local model.");
        }
    }

    private void OnHostExit(object? sender, EventArgs args) => Kill();

    private void Kill()
    {
        try
        {
            if (_started && !_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { } // The child exited concurrently.
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new(_shutdown ??= StopAsync());
    }

    private async Task StopAsync()
    {
        AppDomain.CurrentDomain.ProcessExit -= OnHostExit;
        _credential?.Dispose();
        _decision?.Dispose();
        try
        {
            Kill();
            if (_started)
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
        }
        finally
        {
            _exited.TrySetResult();
            _process.Dispose();
        }
    }
}
