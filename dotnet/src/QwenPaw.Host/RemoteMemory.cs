using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using QwenPaw.Core;
using QwenPaw.PowerContext;
using QwenPaw.RemoteMemory;
using QwenPaw.Runtime;
using QwenPaw.Storage;

namespace QwenPaw.Host;

public sealed record RemoteMemoryProfile(RemoteMemoryOptions Options, string KeyVariable)
{
    [JsonIgnore]
    public string Label => Options.Backend == RemoteMemoryBackend.Adbpg ? "ADBPG" : "OpenViking";

    internal RemoteMemoryProfile Validate()
    {
        ArgumentNullException.ThrowIfNull(Options);
        Options.Validate();
        if (string.IsNullOrEmpty(KeyVariable) || ConnectorEnvironment.IsReserved(KeyVariable) ||
            !Regex.IsMatch(KeyVariable, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z"))
            throw new ArgumentException("Supply an environment variable name for a dedicated memory API key.");
        return this;
    }
}

public sealed partial class PawHost
{
    internal Func<string, string?> MemoryKey { get; init; } = ConnectorEnvironment.Read;

    public RemoteMemoryProfile? RemoteMemory(string agentId) =>
        Store.Setting("remote-memory:" + Agent(agentId).Id) is { } json ? ParseRemoteMemory(json) : null;

    private static RemoteMemoryProfile ParseRemoteMemory(string json) =>
        JsonSerializer.Deserialize<RemoteMemoryProfile>(json, Json)?.Validate() ??
            throw new InvalidDataException("Invalid remote memory settings.");

    public string? RemoteMemoryError(string agentId) => Store.Setting("remote-memory-error:" + Agent(agentId).Id);

    private RemoteMemoryService OpenService(string id, string chat, RemoteMemoryProfile profile)
    {
        var key = MemoryKey(profile.KeyVariable);
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException($"Set {profile.KeyVariable} before using {profile.Label}.");
        return new(Root, id, chat, profile.Options, key);
    }

    public void SaveRemoteMemory(string agentId, RemoteMemoryProfile? profile)
    {
        var id = Agent(agentId).Id;
        if (profile != null)
        {
            using var check = OpenService(id, "check", profile.Validate());
        }
        Store.SaveMemoryConnection(id, false, profile == null ? null : JsonSerializer.Serialize(profile, Json));
    }

    public async Task<string> ProbeRemoteMemoryAsync(string agentId, CancellationToken token = default)
    {
        var profile = RemoteMemory(agentId) ?? throw new InvalidOperationException("Select ADBPG or OpenViking first.");
        using var service = OpenService(agentId, "check", profile);
        return await service.ProbeAsync(token).ConfigureAwait(false);
    }

    private IReadOnlyList<ToolDefinition> WorkspaceTools(ChatSpec chat)
    {
        using var memory = chat is { Channel: "console", Source: "chat", UserId: "local" }
            ? OpenTurnMemory(chat, null) : null;
        return memory?.Workspace.Tools ?? Memory(chat.AgentId).Tools;
    }

    private TurnMemory? OpenTurnMemory(ChatSpec chat, RunInfo? run)
    {
        var id = chat.AgentId;
        if (Store.MemoryConnection(id) is not { } connection) return null;
        var files = Workspace(id);
        bool Current() => Store.MemoryConnection(id) == connection;
        TurnMemory Attach(IDisposable owner, IWorkspace workspace, bool autoPersist, Func<string?> error,
            Func<IEnumerable<ChatMessage>, CancellationToken, Task<bool>> persist) =>
            new(new SelectedMemory(workspace, Current), async token =>
            {
                if (run == null || !Current()) return;
                var recallError = error();
                if (autoPersist)
                {
                    var messages = Store.Messages(chat.Id, run.Id, limit: 1001).Select(row => row.Message);
                    await persist(messages, token).ConfigureAwait(false);
                }
                Store.ReportMemoryError(id, connection, error() ?? recallError);
            }, owner);

        try
        {
            if (connection.PowerContext)
            {
                var pc = JsonSerializer.Deserialize<PowerContextProfile>(connection.Settings, Json)?.Validate() ??
                    throw new InvalidDataException("Invalid PowerContext configuration.");
                var power = new PowerContextService(Root, id, pc.Options, pc.Credential());
                return Attach(power, power.Attach(files), pc.Options.AutoPersist, () => power.LastError, power.PersistAsync);
            }
            var profile = ParseRemoteMemory(connection.Settings);
            var service = OpenService(id, chat.Id, profile);
            return Attach(service, service.Attach(files), profile.Options.AutoPersist, () => service.LastError, service.PersistAsync);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or
            InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            Store.ReportMemoryError(id, connection, "Remote memory is unavailable. Check the connection and credential variable.");
            return null;
        }
    }

    // Do not honor an approval for a connection that was changed or removed while the model was running.
    private sealed class SelectedMemory(IWorkspace inner, Func<bool> current) : IWorkspace
    {
        private const string Changed = "The memory connection changed. Review the request in a new turn.";
        public string Root => inner.Root;
        public IReadOnlyList<ToolDefinition> Tools => inner.Tools;
        private bool Revoked(ToolCall call) => call.Name is "memory_search" or "memory_remember" && !current();
        public ToolReview Review(ToolCall call) => Revoked(call) ? new(true, Changed) : inner.Review(call);
        public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken = default) =>
            Revoked(call) ? Task.FromResult(new ChatMessage(Role.Tool, Changed, ToolCallId: call.Id,
                ToolName: call.Name, IsError: true)) : inner.ExecuteAsync(call, cancellationToken);
        public Task<string> BuildContextAsync(string query, CancellationToken cancellationToken = default) =>
            current() ? inner.BuildContextAsync(query, cancellationToken) : Task.FromResult("");
    }
}
