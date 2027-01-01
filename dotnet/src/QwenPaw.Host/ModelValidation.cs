using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.ModelChecks;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    /// <summary>One explicitly requested check. No saved transcript, fallback, agent tools or cached access claim.</summary>
    public async Task<ModelReport> CheckModelAsync(string agentId, ProviderProfile selected,
        ModelProbe probes = ModelProbe.Text, int timeoutSeconds = 120, Action<ModelObservation>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        linked.Token.ThrowIfCancellationRequested();
        using var lease = WorkspaceLease.Acquire(Root, Agent(agentId).Id);
        var profile = Provider(selected.Id);
        if (JsonSerializer.Serialize(profile) != JsonSerializer.Serialize(selected))
            throw new InvalidOperationException("The selected model changed. Review the current destination first.");
        return await new ModelChecker(_inference, agentId).CheckAsync(profile, probes, timeoutSeconds,
            progress, linked.Token).ConfigureAwait(false);
    }
}
