using System.Runtime.CompilerServices;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Workspace;

[assembly: InternalsVisibleTo("QwenPaw.RemoteMemory.Tests")]

namespace QwenPaw.RemoteMemory;

public sealed partial class RemoteMemoryService : IDisposable
{
    private readonly RemoteMemoryOptions _options;
    private readonly PluginState _state;
    private readonly MemoryHttp _http;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _stopping;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private string? _lastError;
    private int _disposed;

    public RemoteMemoryService(string profileRoot, string agentId, string chatId, RemoteMemoryOptions options, string apiKey)
        : this(profileRoot, agentId, chatId, options, apiKey, null) { }

    internal RemoteMemoryService(string profileRoot, string agentId, string chatId, RemoteMemoryOptions options,
        string apiKey, HttpMessageHandler? transport, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length > 8192 || apiKey.Any(c => c is < '!' or > '~'))
            throw new ArgumentException("Supply a valid remote memory API key.");
        _options = options;
        _state = new(profileRoot, agentId, chatId, options);
        _http = new(options, apiKey, transport);
        _delay = delay ?? Task.Delay;
        _stopping = _shutdown.Token;
        Tools = Array.AsReadOnly(new ToolBinding[]
        {
            new(Definition(options), (call, token) => ExecuteAsync(call, null, token))
        });
    }

    public string? LastError => Volatile.Read(ref _lastError);
    public IReadOnlyList<ToolBinding> Tools { get; }

    public IWorkspace Attach(IWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace is AttachedWorkspace || workspace.Tools.Any(t => t.Name == "memory_remember"))
            throw new InvalidOperationException("Attach remote memory once to a local workspace.");
        return new AttachedWorkspace(this, workspace);
    }

    public async Task<string> ProbeAsync(CancellationToken cancellationToken = default)
    {
        using var stop = Start(cancellationToken);
        try
        {
            string identity;
            if (_options.Backend == RemoteMemoryBackend.Adbpg)
            {
                await QueryAdbpgAsync("QwenPaw connection check", 1, 0, stop.Token).ConfigureAwait(false);
                identity = _state.Session(_state.User);
            }
            else identity = await VikingSessionAsync(stop.Token).ConfigureAwait(false);
            Volatile.Write(ref _lastError, null);
            return identity;
        }
        catch (Exception ex) when (IsServiceFailure(ex))
        {
            string reason = Diagnostic(ex);
            Volatile.Write(ref _lastError, reason);
            throw new InvalidOperationException(reason);
        }
    }

    public Task<string> RecallAsync(string query, CancellationToken cancellationToken = default) =>
        RecallAsync(query, null, 0, cancellationToken);

    private async Task<string> RecallAsync(string query, WorkspaceService? local, int overhead, CancellationToken token)
    {
        using var stop = Start(token);
        if (!_options.AutoRecall || string.IsNullOrWhiteSpace(query)) return "";
        try
        {
            CheckQuery(query);
            var result = _options.Backend == RemoteMemoryBackend.Adbpg
                ? await SearchAdbpgAsync(query, _options.MaxResults, 0.1, local, overhead, stop.Token).ConfigureAwait(false)
                : await RecallVikingAsync(query, overhead, stop.Token).ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
            Volatile.Write(ref _lastError, result.Warning);
            return result.Text;
        }
        catch (Exception ex) when (IsServiceFailure(ex))
        {
            Volatile.Write(ref _lastError, Diagnostic(ex));
            return "";
        }
    }

    public async Task<bool> PersistAsync(IEnumerable<ChatMessage> messages, CancellationToken cancellationToken = default)
    {
        using var stop = Start(cancellationToken);
        if (!_options.AutoPersist) return false;
        try
        {
            var batch = MemoryText.Collect(messages, _options.Backend, _http, stop.Token);
            if (batch.Length == 0) return false;
            bool stored = _options.Backend == RemoteMemoryBackend.Adbpg
                ? await SaveAdbpgAsync(batch, stop.Token).ConfigureAwait(false)
                : await SaveVikingAsync(batch, stop.Token).ConfigureAwait(false);
            Volatile.Write(ref _lastError, null);
            return stored;
        }
        catch (Exception ex) when (IsServiceFailure(ex))
        {
            Volatile.Write(ref _lastError, Diagnostic(ex));
            return false;
        }
    }

    private CancellationTokenSource Start(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _stopping.ThrowIfCancellationRequested();
        return CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
    }

    private static bool IsServiceFailure(Exception ex) =>
        ex is RemoteError or JsonException or InvalidOperationException or FormatException or IOException
            or InvalidDataException or UnauthorizedAccessException;

    private string Diagnostic(Exception ex) => ex switch
    {
        RemoteError error => error.Message,
        JsonException or InvalidOperationException or FormatException => _http.InvalidResponse().Message,
        _ => $"{_options.Label} could not access private memory state."
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        _http.Dispose();
        _shutdown.Dispose();
    }
}
