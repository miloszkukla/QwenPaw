using System.Collections.Concurrent;
using System.Text.Json;
using QwenPaw.Acp;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed record RunnerSettings(string Revision, IReadOnlyList<AcpRunner> Runners);

public sealed partial class PawHost
{
    private readonly ConcurrentDictionary<string, RunnerConnection> _acp = new();
    private readonly Lock _runnerGate = new();

    private sealed class RunnerConnection(string raw, AcpRunner[] runners, AcpDelegation service)
    {
        public string Raw { get; } = raw;
        public AcpDelegation Service { get; } = service;
        public IReadOnlyList<string> Names { get; } = Array.AsReadOnly(runners.Select(r => r.Name).ToArray());
        public ConcurrentDictionary<string, ChatSpec> Chats { get; } = new();
        public CancellationTokenSource Stop { get; } = new();
        public Task Monitor { get; set; } = Task.CompletedTask;
    }

    private static RunnerSettings DecodeRunners(string? raw)
    {
        if (raw == null) return new("", []);
        if (JsonSerializer.Deserialize<RunnerSettings>(raw, Json) is not { Runners.Count: <= 32 } settings ||
            !Guid.TryParseExact(settings.Revision, "N", out _) ||
            settings.Runners.Any(r => r == null || string.IsNullOrEmpty(r.Name) || r.Launch == null))
            throw new InvalidDataException("Invalid ACP runner settings.");
        return settings;
    }

    public RunnerSettings Runners(string agentId) => DecodeRunners(Store.Setting("acp:" + Agent(agentId).Id));

    public void SaveRunners(string agentId, string revision, IReadOnlyList<AcpRunner> runners)
    {
        ArgumentNullException.ThrowIfNull(runners);
        if (runners.Count > 32 || runners.Any(r => r == null) ||
            runners.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != runners.Count)
            throw new ArgumentException("Choose up to 32 uniquely named ACP runners.");
        using var lease = WorkspaceLease.Acquire(Root, agentId);
        string key = "acp:" + Agent(agentId).Id;
        lock (_runnerGate)
        {
            if (_acp.ContainsKey(agentId)) throw new InvalidOperationException("Disconnect ACP before editing runners.");
            string? old = Store.Setting(key);
            var prior = DecodeRunners(old);
            if (prior.Revision != revision) throw ChangedRunners();
            // An uninstalled program must not prevent removing another obsolete entry.
            var entries = runners.Select(r => prior.Runners.Any(p => JsonSerializer.Serialize(p, Json) ==
                JsonSerializer.Serialize(r, Json)) ? r : r.Validate()).ToArray();
            string json = JsonSerializer.Serialize(new RunnerSettings(Guid.NewGuid().ToString("N"), entries), Json);
            if (!Store.ReplaceSetting(key, old, json)) throw ChangedRunners();
        }
    }

    private static InvalidOperationException ChangedRunners() =>
        new("The runner configuration changed. Review the current settings first.");

    public IReadOnlyList<string> ConnectedRunners(string agentId) =>
        _acp.TryGetValue(agentId, out var current) ? current.Names : [];

    public void ConnectRunners(string agentId, string revision, IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        using var lease = WorkspaceLease.Acquire(Root, agentId);
        var id = Agent(agentId).Id;
        lock (_runnerGate)
        {
            _stop.Token.ThrowIfCancellationRequested();
            string raw = Store.Setting("acp:" + id) ?? throw new InvalidOperationException("Register an ACP runner first.");
            var settings = DecodeRunners(raw);
            if (revision != settings.Revision) throw ChangedRunners();
            if (_acp.ContainsKey(id)) throw new InvalidOperationException("Disconnect the current runners first.");
            var selected = names.Select(name => settings.Runners.SingleOrDefault(r => r.Name == name)
                ?? throw new ArgumentException("Choose a saved ACP runner.")).ToArray();
            var connection = new RunnerConnection(raw, selected, new(id, selected));
            _acp[id] = connection;
            connection.Monitor = MonitorRunnersAsync(id, connection);
        }
    }

    private static bool SameLocalSession(ChatSpec chat, ChatSpec? current) =>
        current is { Channel: "console", Source: "chat", UserId: "local", Archived: false } &&
        current.AgentId == chat.AgentId && current.StorageId == chat.StorageId && current.SessionId == chat.SessionId;

    private ToolBinding? ExternalAgentTool(ChatSpec chat)
    {
        if (!SameLocalSession(chat, chat) || !_acp.TryGetValue(chat.AgentId, out var connection)) return null;
        bool Current() => _acp.GetValueOrDefault(chat.AgentId) == connection &&
            connection.Raw == Store.Setting("acp:" + chat.AgentId) && SameLocalSession(chat, Store.GetChat(chat.Id));
        if (!Current()) return null;
        ToolBinding binding;
        try { binding = connection.Service.Bind(chat); }
        catch (ObjectDisposedException) { return null; }
        connection.Chats[chat.Id] = chat;
        const string changed = "The external agent connection changed. Review it before trying again.";
        return binding with
        {
            Review = call => Current() ? binding.Review!(call) : new(true, changed),
            Execute = (call, token) => Current() ? binding.Execute(call, token) :
                Task.FromResult(new ChatMessage(Role.Tool, changed, IsError: true))
        };
    }

    private async Task MonitorRunnersAsync(string id, RunnerConnection current)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(current.Stop.Token).ConfigureAwait(false))
            {
                if (current.Raw != Store.Setting("acp:" + id)) break;
                foreach (var (chatId, chat) in current.Chats)
                    if (!SameLocalSession(chat, Store.GetChat(chatId)))
                    {
                        current.Chats.TryRemove(chatId, out _);
                        await current.Service.CloseChatAsync(chatId).ConfigureAwait(false);
                    }
            }
        }
        catch (OperationCanceledException) when (current.Stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* Stop the processes if ownership cannot be checked. */ }
        finally
        {
            try { await current.Service.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                lock (_runnerGate)
                {
                    _acp.TryRemove(new KeyValuePair<string, RunnerConnection>(id, current));
                    current.Stop.Dispose();
                }
            }
        }
    }

    public Task DisconnectRunnersAsync(string agentId)
    {
        lock (_runnerGate)
        {
            if (!_acp.TryGetValue(agentId, out var current)) return Task.CompletedTask;
            current.Stop.Cancel();
            return current.Monitor;
        }
    }

    private async Task CloseExternalSessionsAsync(ChatSpec chat)
    {
        await DisconnectCloudAsync(chat.Id).ConfigureAwait(false);
        if (!_acp.TryGetValue(chat.AgentId, out var connection)) return;
        connection.Chats.TryRemove(chat.Id, out _);
        await connection.Service.CloseChatAsync(chat.Id).ConfigureAwait(false);
    }

    public async Task<ChatSpec> ArchiveConversationAsync(string chatId, bool archived)
    {
        using var lease = Runtime.ReserveIdle(chatId);
        var chat = Chat(chatId);
        if (archived) await CloseExternalSessionsAsync(chat).ConfigureAwait(false);
        var update = chat with { Archived = archived, UpdatedAt = DateTimeOffset.UtcNow };
        Store.SaveChat(update);
        return update;
    }
}
