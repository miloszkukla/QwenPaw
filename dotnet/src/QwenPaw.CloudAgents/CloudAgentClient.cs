using QwenPaw.Core;

namespace QwenPaw.CloudAgents;

/// <summary>One immutable set of owner-selected registrations for one QwenPaw agent.</summary>
public sealed partial class CloudAgentClient : IDisposable
{
    private readonly object _gate = new();
    private readonly string _agentId;
    private readonly Dictionary<string, CloudAgent> _agents;
    private readonly Dictionary<string, CachedCard> _cards = new(StringComparer.Ordinal);
    private readonly HttpClient _discovery;
    private readonly HttpClient _messages;
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<string, string?> _credential;
    private readonly TimeProvider _clock;
    private int _busy;
    private bool _disposed;

    private sealed record CachedCard(CloudAgentInfo Card, DateTimeOffset ExpiresAt);

    public CloudAgentClient(string agentId, IReadOnlyList<CloudAgent> agents)
        : this(agentId, agents, null, null, ConnectorEnvironment.Read) { }

    internal CloudAgentClient(string agentId, IReadOnlyList<CloudAgent> agents,
        HttpMessageHandler? discovery, HttpMessageHandler? messages, Func<string, string?> credential,
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(agents);
        if (agents.Count > 32 || agents.Any(a => a == null))
            throw new ArgumentException("Choose up to 32 named cloud agents.");
        var selected = agents.Select(agent => agent.Validate()).ToArray();
        if (selected.Select(a => a.Alias).Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Length)
            throw new ArgumentException("Choose a unique alias for each cloud agent.");
        foreach (var group in selected.Where(a => a.KeyVariable != null)
            .GroupBy(a => a.KeyVariable, StringComparer.OrdinalIgnoreCase))
            if (group.Select(a => new Uri(a.RpcUrl).Host).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
                throw new ArgumentException("Use separate credential variables for different cloud origins.");

        _agentId = agentId;
        _agents = selected.OrderBy(a => a.Alias, StringComparer.Ordinal).ToDictionary(a => a.Alias, StringComparer.Ordinal);
        _credential = credential;
        _clock = clock ?? TimeProvider.System;
        _discovery = new(discovery ?? CloudWire.Handler()) { Timeout = Timeout.InfiniteTimeSpan };
        _messages = new(messages ?? CloudWire.Handler()) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private CloudAgent Resolve(string alias)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrEmpty(alias) || !_agents.TryGetValue(alias, out var agent))
            throw new CloudAgentException("Choose a configured cloud agent alias.");
        return agent;
    }

    private bool Local(ChatSpec chat) =>
        chat is { Channel: "console", Source: "chat", UserId: "local", Archived: false }
        && chat.AgentId == _agentId && !string.IsNullOrWhiteSpace(chat.Id)
        && !string.IsNullOrWhiteSpace(chat.StorageId) && !string.IsNullOrWhiteSpace(chat.SessionId);

    private async Task<T> BoundedAsync<T>(int seconds, Func<CancellationToken, Task<T>> operation, CancellationToken caller)
    {
        caller.ThrowIfCancellationRequested();
        CancellationTokenSource lifetime;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, caller);
        }
        using (lifetime)
        {
            lifetime.CancelAfter(TimeSpan.FromSeconds(seconds));
            try
            {
                var result = await operation(lifetime.Token).ConfigureAwait(false);
                lifetime.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception) when (caller.IsCancellationRequested || _stop.IsCancellationRequested)
            {
                throw new OperationCanceledException("Cloud agent operation cancelled.", caller);
            }
            catch (Exception) when (lifetime.IsCancellationRequested)
            {
                throw new TimeoutException("The cloud agent deadline expired. Check remote status before retrying.");
            }
            catch (CloudAgentException) { throw; }
            catch (Exception)
            {
                // Transport, JSON, credential resolver and UI exception messages can contain private values.
                throw new CloudAgentException("The cloud agent exchange failed. Check remote status before retrying.");
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _cards.Clear();
            _contexts.Clear();
        }
        try { _stop.Cancel(); }
        catch (AggregateException) { } // External cancellation callbacks can throw private details.
        _stop.Dispose();
        _discovery.Dispose();
        _messages.Dispose();
    }
}