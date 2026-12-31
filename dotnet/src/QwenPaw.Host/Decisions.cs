using System.Text.Json;
using QwenPaw.Decisions;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    public DecisionOptions? DecisionModel(string agentId)
    {
        if (Store.Setting("decision-model:" + Agent(agentId).Id) is not { } json) return null;
        var options = JsonSerializer.Deserialize<DecisionOptions>(json, Json)?.Validate();
        if (options?.BaseUrl == null) throw new InvalidDataException("Configure a local decision endpoint.");
        return options;
    }

    public void SaveDecisionModel(string agentId, DecisionOptions? options)
    {
        if (options != null && options.Validate().BaseUrl == null)
            throw new ArgumentException("Supply an explicit loopback service for Piccolo.");
        Store.SetSetting("decision-model:" + Agent(agentId).Id,
            options == null ? null : JsonSerializer.Serialize(options, Json));
    }
}
