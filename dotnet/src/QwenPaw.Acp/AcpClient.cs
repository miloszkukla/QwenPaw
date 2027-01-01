using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace QwenPaw.Acp;

/// <summary>ACP v1 client for a trusted stdio agent. No filesystem or terminal services are exposed.</summary>
public sealed partial class AcpClient : IAsyncDisposable
{
    private readonly RpcPeer _peer;
    private readonly Process? _process;
    private readonly Task _stderr;
    private readonly Task _reader;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, PendingTurn> _turns = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private Task? _shutdown;

    public AcpCapabilities Capabilities { get; private set; } = null!;

    internal bool IsConnected => !_reader.IsCompleted && !_stop.IsCancellationRequested;
    internal Task Disconnected => _reader;

    private AcpClient(Stream input, Stream output, Process? process)
    {
        _process = process;
        _stderr = process?.StandardError.BaseStream.CopyToAsync(Stream.Null, _stop.Token) ?? Task.CompletedTask;
        _peer = new(input, output, HandleAsync);
        _reader = _peer.RunAsync(_stop.Token);
    }

    /// <summary>Connect over caller-owned streams. The agent's stdout is input and stdin is output.</summary>
    public static Task<AcpClient> ConnectAsync(Stream input, Stream output, CancellationToken cancellationToken = default) =>
        InitializeAsync(new(input, output, null), cancellationToken);

    public static Task<AcpClient> StartAsync(AcpLaunch launch, CancellationToken cancellationToken = default) =>
        StartProcessAsync(launch, cancellationToken, null);

    internal static Task<AcpClient> StartProcessAsync(AcpLaunch launch, CancellationToken cancellationToken,
        Action<string[]>? capture)
    {
        ArgumentNullException.ThrowIfNull(launch);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(launch.Executable) || !File.Exists(launch.Executable))
            throw new ArgumentException("Choose an existing, trusted executable by absolute path.", nameof(launch));
        if (!Path.IsPathFullyQualified(launch.WorkingDirectory) || !Directory.Exists(launch.WorkingDirectory))
            throw new ArgumentException("Choose an existing absolute working directory.", nameof(launch));

        var start = new ProcessStartInfo(Path.GetFullPath(launch.Executable))
        {
            WorkingDirectory = Path.GetFullPath(launch.WorkingDirectory),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.Environment.Clear();
        string[] basic = ["PATH", "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE",
            "LOCALAPPDATA", "APPDATA", "LANG", "DOTNET_ROOT"];
        foreach (var name in basic.Concat(launch.EnvironmentVariables ?? []))
        {
            if (string.IsNullOrEmpty(name) || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                throw new ArgumentException("Pass environment variable names only.", nameof(launch));
            if (Core.ConnectorEnvironment.Read(name) is { } value)
                start.Environment[name] = value;
        }
        // Snapshot the exact child environment once, including during host credential rotation.
        capture?.Invoke((launch.EnvironmentVariables ?? []).Select(name => start.Environment.TryGetValue(name, out var value) ? value : null)
            .OfType<string>().Where(value => value.Length > 0).ToArray());
        foreach (var arg in launch.Arguments ?? [])
            start.ArgumentList.Add(arg);

        var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Could not start the ACP agent.");
            start.Environment.Clear();
            return InitializeAsync(new(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, process),
                cancellationToken);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            process.Dispose();
            throw;
        }
    }

    private static async Task<AcpClient> InitializeAsync(AcpClient client, CancellationToken token)
    {
        try
        {
            var response = await client.RequestAsync("initialize", new
            {
                protocolVersion = 1,
                clientInfo = new { name = "qwenpaw", title = "QwenPaw", version = "1.0" },
                clientCapabilities = new { fs = new { readTextFile = false, writeTextFile = false }, terminal = false }
            }, token).ConfigureAwait(false);
            if (response.Field("protocolVersion") is not { ValueKind: JsonValueKind.Number } number ||
                !number.TryGetInt32(out int version) || version != 1)
                throw new AcpException(-32602, "The agent does not support ACP version 1.");

            var agent = response.Field("agentCapabilities");
            var sessions = agent.Field("sessionCapabilities");
            var prompts = agent.Field("promptCapabilities");
            client.Capabilities = new(response.Field("agentInfo").Text("name"), agent.Flag("loadSession"),
                sessions.HasObject("list"), sessions.HasObject("resume"), sessions.HasObject("close"),
                prompts.Flag("image"), prompts.Flag("audio"), prompts.Flag("embeddedContext"),
                response.Items("authMethods").Select(item => item.Required("id")).ToArray());
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            return await _peer.CallAsync(method, parameters, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !_stop.IsCancellationRequested)
        {
            throw new TimeoutException("The ACP agent did not respond.");
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new(_shutdown ??= ShutdownAsync());
    }

    private async Task ShutdownAsync()
    {
        // Stop replies before permission handlers can signal cancellation to the agent.
        await _peer.CloseAsync().ConfigureAwait(false);
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_process != null)
            {
                try { _process.StandardInput.Close(); }
                catch (IOException) { }
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await _process.WaitForExitAsync(grace.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    if (!_process.HasExited)
                        _process.Kill(entireProcessTree: true);
                    await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            try { await Task.WhenAll(_reader, _stderr).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        finally
        {
            _process?.Dispose();
        }
    }
}
