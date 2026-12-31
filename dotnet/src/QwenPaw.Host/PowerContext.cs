using System.Text.Json;
using System.Text.RegularExpressions;
using QwenPaw.Core;
using QwenPaw.PowerContext;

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
        Store.SaveMemoryConnection(id, true, profile == null ? null : JsonSerializer.Serialize(profile, Json));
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
}
