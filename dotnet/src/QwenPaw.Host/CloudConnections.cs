using System.Collections.Concurrent;
using System.Text.Json;
using QwenPaw.CloudAgents;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed record CloudSettings(string Revision, IReadOnlyList<CloudAgent> Agents);

public sealed partial class PawHost
{
    private readonly ConcurrentDictionary<string, CloudConnection> _cloud = new();
    private readonly Lock _cloudGate = new();

    private sealed class CloudConnection(ChatSpec chat, string settings, string epoch, CloudAgentClient client)
    {
        public ChatSpec Chat { get; } = chat;
        public string Settings { get; } = settings;
        public string Epoch { get; } = epoch;
        public CloudAgentClient Client { get; } = client;
        public CancellationTokenSource Stop { get; } = new();
        public Task Monitor { get; set; } = Task.CompletedTask;
    }

    private static CloudSettings DecodeCloud(string? raw)
    {
        if (raw == null) return new("", []);
        if (JsonSerializer.Deserialize<CloudSettings>(raw, Json) is not { Agents.Count: <= 32 } settings ||
            !Guid.TryParseExact(settings.Revision, "N", out _) || settings.Agents.Any(a => a == null))
            throw new InvalidDataException("Invalid cloud agent settings.");
        return settings with { Agents = settings.Agents.Select(a => a.Validate()).ToArray() };
    }

    public CloudSettings CloudRegistry(string agentId) => DecodeCloud(Store.Setting("cloud-agents:" + Agent(agentId).Id));

    public void SaveCloudAgents(string agentId, string revision, IReadOnlyList<CloudAgent> agents)
    {
        using var lease = WorkspaceLease.Acquire(Root, agentId);
        string key = "cloud-agents:" + Agent(agentId).Id;
        using var validated = new CloudAgentClient(agentId, agents);
        var next = new CloudSettings(Guid.NewGuid().ToString("N"), agents.Select(a => a.Validate()).ToArray());
        lock (_cloudGate)
        {
            var raw = Store.Setting(key);
            if (DecodeCloud(raw).Revision != revision || !Store.ReplaceSetting(key, raw, JsonSerializer.Serialize(next, Json)))
                throw new InvalidOperationException("The cloud agent list changed. Reload and review the current destinations.");
            foreach (var active in _cloud.Values.Where(c => c.Chat.AgentId == agentId)) active.Stop.Cancel();
        }
    }

    public void ConnectCloud(string chatId, string revision, IReadOnlyList<string> aliases)
    {
        using var idle = Runtime.ReserveIdle(chatId);
        var chat = Chat(chatId);
        if (!SameLocalSession(chat, chat)) throw new InvalidOperationException("Choose an active local chat.");
        using var lease = WorkspaceLease.Acquire(Root, chat.AgentId);
        var key = "cloud-agents:" + chat.AgentId;
        lock (_cloudGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var raw = Store.Setting(key);
            var registry = DecodeCloud(raw);
            if (raw == null || registry.Revision != revision)
                throw new InvalidOperationException("Reload and review the current cloud agent list.");
            var selected = registry.Agents.Where(a => aliases.Contains(a.Alias, StringComparer.Ordinal)).ToArray();
            if (selected.Length == 0 || selected.Length != aliases.Count)
                throw new ArgumentException("Select one or more distinct registered cloud agent aliases.");
            if (_cloud.ContainsKey(chat.Id)) throw new InvalidOperationException("Disconnect this chat’s cloud agents first.");
            string epoch = Guid.NewGuid().ToString("N");
            var client = new CloudAgentClient(chat.AgentId, selected);
            try
            {
                // A marker can invalidate an older process but never restore access after a restart.
                string marker = "cloud-session:" + chatId;
                if (!Store.ReplaceLocalChatSetting(chat, marker, Store.Setting(marker), epoch, new(key, raw)))
                    throw new InvalidOperationException("The chat or its cloud agent settings changed.");
                var connection = new CloudConnection(chat, raw, epoch, client);
                _cloud[chat.Id] = connection;
                connection.Monitor = MonitorCloudAsync(connection);
            }
            catch { client.Dispose(); throw; }
        }
    }

    private bool CurrentCloud(CloudConnection connection) =>
        !connection.Stop.IsCancellationRequested && _cloud.GetValueOrDefault(connection.Chat.Id) == connection &&
        Store.Setting("cloud-agents:" + connection.Chat.AgentId) == connection.Settings &&
        Store.Setting("cloud-session:" + connection.Chat.Id) == connection.Epoch &&
        SameLocalSession(connection.Chat, Store.GetChat(connection.Chat.Id));

    public IReadOnlyList<CloudAgentInfo> ConnectedCloud(string chatId)
    {
        if (!_cloud.TryGetValue(chatId, out var current) || !CurrentCloud(current)) return [];
        try { return current.Client.List(); }
        catch (ObjectDisposedException) { return []; }
    }

    private IEnumerable<ToolBinding> CloudTools(ChatSpec chat)
    {
        if (!_cloud.TryGetValue(chat.Id, out var current) || !CurrentCloud(current)) yield break;
        const string changed = "Cloud agent access changed. Stop and review the destination again.";
        foreach (var tool in current.Client.BindTools(chat))
            yield return tool with
            {
                Review = call => CurrentCloud(current) ? tool.Review?.Invoke(call) ?? new() : new(true, changed),
                Execute = (call, token) => CurrentCloud(current) ? tool.Execute(call, token) :
                    Task.FromResult(new ChatMessage(Role.Tool, changed, IsError: true))
            };
    }

    private async Task MonitorCloudAsync(CloudConnection connection)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(connection.Stop.Token).ConfigureAwait(false))
                if (!CurrentCloud(connection)) break;
        }
        catch (OperationCanceledException) when (connection.Stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* Stop on unverifiable ownership. */ }
        finally
        {
            try { connection.Client.Dispose(); }
            finally
            {
                lock (_cloudGate)
                {
                    _cloud.TryRemove(new KeyValuePair<string, CloudConnection>(connection.Chat.Id, connection));
                    connection.Stop.Dispose();
                }
            }
        }
    }

    public Task DisconnectCloudAsync(string chatId)
    {
        lock (_cloudGate)
        {
            if (!_cloud.TryGetValue(chatId, out var current)) return Task.CompletedTask;
            current.Stop.Cancel();
            return current.Monitor;
        }
    }
}
