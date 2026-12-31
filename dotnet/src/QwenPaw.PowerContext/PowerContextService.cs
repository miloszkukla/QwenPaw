using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Runtime;

[assembly: InternalsVisibleTo("QwenPaw.PowerContext.Tests")]

namespace QwenPaw.PowerContext;

public sealed partial class PowerContextService : IDisposable
{
    private readonly PowerContextOptions _options;
    private readonly PowerContextClient _client;
    private readonly string _destination;
    private string? _lastError;

    public PowerContextService(string profileRoot, string agentId, PowerContextOptions options, string? token = null)
        : this(profileRoot, agentId, options, token, null) { }

    internal PowerContextService(string profileRoot, string agentId, PowerContextOptions options, string? token,
        HttpMessageHandler? transport)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (token != null && (token.Length > 8192 || token.Any(c => c is < '!' or > '~')))
            throw new ArgumentException("PowerContext needs a valid bearer token or an empty token.");
        _options = options;
        _destination = new Uri(options.BaseUrl).GetLeftPart(UriPartial.Authority);
        ScopeId = Installation.Scope(profileRoot, agentId, options.ScopeId);
        _client = new(options, ScopeId, token, transport);
        Tools = Array.AsReadOnly(new ToolBinding[]
        {
            new(Search, (call, ct) => ExecuteAsync(call, Search, ct)),
            new(Remember, (call, ct) => ExecuteAsync(call, Remember, ct))
        });
    }

    public string ScopeId { get; }
    public IReadOnlyList<ToolBinding> Tools { get; }
    public string? LastError => Volatile.Read(ref _lastError);

    public IWorkspace Attach(IWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace is AttachedWorkspace) throw new InvalidOperationException("PowerContext is already attached.");
        return new AttachedWorkspace(this, workspace);
    }

    public Task<string> RecallAsync(string query, CancellationToken cancellationToken = default) =>
        RecallAsync(query, 0, cancellationToken);

    private async Task<string> RecallAsync(string query, int overhead, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_options.AutoRecall || string.IsNullOrWhiteSpace(query)) return "";
        try
        {
            var result = await SearchAsync(query, _options.MaxResults, 0, overhead, token).ConfigureAwait(false);
            Volatile.Write(ref _lastError, null);
            return result;
        }
        catch (PowerContextException ex)
        {
            Volatile.Write(ref _lastError, ex.Message);
            return "";
        }
    }

    public async Task<bool> PersistAsync(IEnumerable<ChatMessage> messages, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_options.AutoPersist) return false;
        string text = MemoryText.TaskState(messages, cancellationToken);
        if (text.Length == 0) return false;
        try
        {
            await _client.RememberAsync("task_state", text, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _lastError, null);
            return true;
        }
        catch (PowerContextException ex)
        {
            Volatile.Write(ref _lastError, ex.Message);
            return false;
        }
    }

    private async Task<string> SearchAsync(string query, int limit, double minimum, int overhead, CancellationToken token)
    {
        CheckQuery(query);
        var hits = await _client.SearchAsync(query, limit, token).ConfigureAwait(false);
        var result = MemoryText.Render(hits, ScopeId, minimum, _options.MaxContextBytes - overhead);
        token.ThrowIfCancellationRequested();
        return result;
    }

    public void Dispose() => _client.Dispose();

    private sealed class AttachedWorkspace(PowerContextService service, IWorkspace inner) : IWorkspace
    {
        public string Root => inner.Root;
        public IReadOnlyList<ToolDefinition> Tools { get; } = Array.AsReadOnly(inner.Tools
            .Where(t => t.Name != Search.Name && t.Name != Remember.Name).Append(Search).Append(Remember).ToArray());

        public ToolReview Review(ToolCall call) => call.Name == Search.Name || call.Name == Remember.Name
            ? service.Review(call) : inner.Review(call);

        public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken = default)
        {
            if (call.Name == Search.Name) return service.ExecuteAsync(call, Search, cancellationToken);
            if (call.Name == Remember.Name) return service.ExecuteAsync(call, Remember, cancellationToken);
            return inner.ExecuteAsync(call, cancellationToken);
        }

        public async Task<string> BuildContextAsync(string query, CancellationToken cancellationToken = default)
        {
            string context = await inner.BuildContextAsync("", cancellationToken).ConfigureAwait(false);
            string separator = context.Length == 0 ? "" : "\n\n";
            string recall = await service.RecallAsync(query, separator.Length, cancellationToken).ConfigureAwait(false);
            return recall.Length == 0 ? context : context + separator + recall;
        }
    }
}
