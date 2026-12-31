using System.Text.Json;
using System.Text.RegularExpressions;
using QwenPaw.Core;
using QwenPaw.PowerContext;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed record PowerContextProfile(PowerContextOptions Options, string? KeyVariable = null)
{
    internal PowerContextProfile Validate()
    {
        ArgumentNullException.ThrowIfNull(Options);
        Options.Validate();
        if (KeyVariable != null && (ConnectorEnvironment.IsReserved(KeyVariable) ||
            !Regex.IsMatch(KeyVariable, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z")))
            throw new ArgumentException("Supply an environment variable name for the PowerContext token.");
        return this;
    }

    internal string? Credential() => KeyVariable == null ? null :
        Environment.GetEnvironmentVariable(KeyVariable) is { Length: > 0 } key ? key :
            throw new InvalidOperationException($"Set {KeyVariable} before using PowerContext.");
}

public sealed partial class PawHost
{
    public PowerContextProfile? PowerContext(string agentId)
    {
        if (Store.Setting("powercontext:" + Agent(agentId).Id) is not { } json) return null;
        return JsonSerializer.Deserialize<PowerContextProfile>(json, Json)?.Validate() ??
            throw new InvalidDataException("Invalid PowerContext configuration.");
    }

    public string? PowerContextError(string agentId) => Store.Setting("powercontext-error:" + Agent(agentId).Id);

    public void SavePowerContext(string agentId, PowerContextProfile? profile)
    {
        var id = Agent(agentId).Id;
        if (profile != null)
        {
            profile.Validate();
            // Validate credentials and the installation identity without sending a request.
            using var check = new PowerContextService(Root, id, profile.Options, profile.Credential());
        }
        Store.SetSetting("powercontext:" + id, profile == null ? null : JsonSerializer.Serialize(profile, Json));
        Store.SetSetting("powercontext-error:" + id, null);
    }

    public async Task<string> ProbePowerContextAsync(string agentId, CancellationToken token = default)
    {
        var profile = PowerContext(agentId) ?? throw new InvalidOperationException("Select PowerContext first.");
        using var service = new PowerContextService(Root, agentId, profile.Options with { AutoRecall = true },
            profile.Credential());
        await service.RecallAsync("QwenPaw connection check", token).ConfigureAwait(false);
        if (service.LastError is { } error) throw new InvalidOperationException(error);
        return service.ScopeId;
    }

    private IReadOnlyList<ToolDefinition> WorkspaceTools(ChatSpec chat)
    {
        if (chat is not { Channel: "console", Source: "chat", UserId: "local" } ||
            PowerContext(chat.AgentId) is not { } profile) return Memory(chat.AgentId).Tools;
        using var service = new PowerContextService(Root, chat.AgentId, profile.Options, profile.Credential());
        return service.Attach(Workspace(chat.AgentId)).Tools;
    }

    private TurnMemory? OpenTurnMemory(ChatSpec chat, RunInfo run)
    {
        if (PowerContext(chat.AgentId) is not { } profile) return null;
        var files = Workspace(chat.AgentId);
        var service = new PowerContextService(Root, chat.AgentId, profile.Options, profile.Credential());
        return new(service.Attach(files), async token =>
        {
            // Do not upload a previous turn, or send a just-finished answer to a newly selected service.
            if (PowerContext(chat.AgentId) != profile) return;
            var recallError = service.LastError;
            if (profile.Options.AutoPersist)
            {
                var messages = Store.Messages(chat.Id, run.Id, limit: 1001).Select(row => row.Message);
                await service.PersistAsync(messages, token).ConfigureAwait(false);
            }
            Store.SetSetting("powercontext-error:" + chat.AgentId, service.LastError ?? recallError);
        }, service);
    }
}
