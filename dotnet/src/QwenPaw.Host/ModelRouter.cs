using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Harness;
using QwenPaw.Local;
using QwenPaw.Providers;

namespace QwenPaw.Host;

public sealed partial class ModelRouter : IAgentLoop, IAsyncDisposable
{
    private readonly CodexLoop _codex = new();
    private readonly SemaphoreSlim _start = new(1, 1);
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(30),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { Timeout = TimeSpan.FromMinutes(10) };
    private readonly HttpClient _downloads = new() { Timeout = TimeSpan.FromHours(2) };
    private readonly AgentLoop _remote;
    private readonly AccountAccess? _accounts;
    private readonly LocalModelFiles? _custom;
    private readonly Func<int>? _localThreads;
    private LocalModelServer? _server;
    private volatile bool _disposed;

    public static ProviderProfile Local { get; } = new("qwenpaw-local", "QwenPaw Local", ProviderKind.OpenAI,
        "local://qwenpaw", "QwenPaw-Flash-2B", MaxTokens: 1024, ContextSize: 8192);
    public static ProviderProfile Codex { get; } = new("codex", "Codex", ProviderKind.Codex,
        "codex://local", "gpt-6.3-astra", MaxTokens: 8192, ContextSize: 128000, ReasoningEffort: "max",
        ServiceTier: "fast");
    public static IReadOnlyList<ProviderProfile> Templates { get; } = [Local, Codex, .. ProviderCatalog.Presets];

    public LocalModelInstaller Installer { get; }
    public bool IsReady => _custom != null
        ? File.Exists(_custom.ServerPath) && File.Exists(_custom.ModelPath)
        : Installer.IsInstalled;
    public bool IsRunning => _server?.IsRunning == true;
    public bool HasCustomFiles => _custom != null;
    public int? RunningThreads => IsRunning ? _server?.Threads : null;

    public Task<CodexLoginStatus> CheckCodexLoginAsync(CancellationToken token = default) =>
        _codex.CheckLoginStatusAsync(token);

    public ModelRouter(string root, LocalModelFiles? custom = null, AccountAccess? accounts = null,
        Func<int>? localThreads = null)
    {
        _accounts = accounts;
        _profileRoot = root;
        _localThreads = localThreads;
        _remote = new(_http);
        Installer = new(Path.Combine(root, "models"), _downloads);
        Library = new(Installer);
        Piccolo = new(Path.Combine(root, "models", "piccolo"), _downloads);
        _custom = custom;
        if (_custom is null && Environment.GetEnvironmentVariable("QWENPAW_LLAMA_SERVER") is { Length: > 0 } server &&
            Environment.GetEnvironmentVariable("QWENPAW_GGUF") is { Length: > 0 } model)
            _custom = new(server, model);
    }

    internal async Task<ProviderProfile> ResolveAsync(ProviderProfile profile, CancellationToken ct)
    {
        using var model = await UseLocalAsync(profile, ct).ConfigureAwait(false);
        return model?.Profile ?? profile;
    }

    public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (request.Provider.ManagedLocal && request.Fallback?.ManagedLocal == true)
            throw new InvalidOperationException("Two managed CPU models cannot share a fallback pair.");
        if (request.Provider.ManagedLocal && (!IsRunning || _runningKey != request.Provider.BaseUrl))
            yield return new(TurnEventKind.Status, "Starting the local model…");
        using var primary = await UseLocalAsync(request.Provider, cancellationToken).ConfigureAwait(false);
        var profile = primary?.Profile ?? request.Provider;
        IAgentLoop transport = profile.Kind == ProviderKind.Codex ? _codex : _remote;
        if (request.Fallback?.Kind == ProviderKind.Codex || profile.Kind == ProviderKind.Codex && request.Fallback != null)
            throw new InvalidOperationException("Codex uses a separate login. Select it directly without an HTTP fallback.");
        var fallback = request.Fallback;
        if (fallback != null && !IsReadyFor(fallback)) fallback = null;
        using var alternate = await UseLocalAsync(fallback, cancellationToken).ConfigureAwait(false);
        fallback = alternate?.Profile ?? fallback;
        using var primaryClient = _accounts?.ProviderClient(request.AgentId, profile);
        using var fallbackClient = _accounts?.ProviderClient(request.AgentId, fallback);
        if (primaryClient != null || fallbackClient != null)
        {
            if (primaryClient != null) profile = profile with { KeyVariable = null };
            if (fallbackClient != null) fallback = fallback! with { KeyVariable = null };
            transport = new AgentLoop(_http, selected => selected == profile ? primaryClient ?? _http :
                selected == fallback ? fallbackClient ?? _http : throw new InvalidOperationException("Unexpected fallback provider."));
        }
        var turn = request with { Provider = profile, Fallback = fallback };
        await foreach (var ev in transport.RunAsync(turn, execute, cancellationToken).ConfigureAwait(false))
            yield return ev.ActiveProvider == null ? ev :
                ev with { ActiveProvider = ev.ActiveProvider == profile ? request.Provider : request.Fallback };
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(string agentId, ProviderProfile provider, CancellationToken token)
    {
        using var client = _accounts?.ProviderClient(agentId, provider);
        return client == null ? await ListModelsAsync(provider, token).ConfigureAwait(false) :
            await new AgentLoop(client).ListModelsAsync(provider with { KeyVariable = null }, token).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken = default) =>
        provider.ManagedLocal ? Task.FromResult<IReadOnlyList<string>>([provider.Model]) :
        provider.Kind == ProviderKind.Codex ? _codex.ListModelsAsync(provider, cancellationToken) :
        _remote.ListModelsAsync(provider, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _start.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            await _decisionsClosed.CancelAsync().ConfigureAwait(false);
            await StopPiccoloAsync().ConfigureAwait(false);
            if (_server != null) await _server.DisposeAsync().ConfigureAwait(false);
            _downloads.Dispose();
            _http.Dispose();
        }
        finally { _start.Release(); }
    }
}
