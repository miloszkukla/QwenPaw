using System.Text.Json;
using QwenPaw.Decisions;
using QwenPaw.Local;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    public static DecisionOptions ManagedDecisionDefaults => new(PiccoloServer.Model,
        ReviewTimeoutSeconds: 300, CompactionTimeoutSeconds: 300);

    private static bool ValidRoute(DecisionOptions options) =>
        options.BaseUrl != null || options is { Model: PiccoloServer.Model, KeyVariable: null };

    public DecisionOptions? DecisionModel(string agentId)
    {
        if (Store.Setting("decision-model:" + Agent(agentId).Id) is not { } json) return null;
        var options = JsonSerializer.Deserialize<DecisionOptions>(json, Json)?.Validate();
        if (options == null || !ValidRoute(options)) throw new InvalidDataException("Configure a local decision endpoint.");
        return options;
    }

    public void SaveDecisionModel(string agentId, DecisionOptions? options)
    {
        if (options != null && !ValidRoute(options.Validate()))
            throw new ArgumentException("Choose managed Piccolo or supply an explicit loopback service.");
        if (options is { BaseUrl: null } && !Models.IsPiccoloReady)
            throw new InvalidOperationException("Install Piccolo before selecting the managed decision model.");
        Store.SetSetting("decision-model:" + Agent(agentId).Id,
            options == null ? null : JsonSerializer.Serialize(options, Json));
    }

    public DecisionClient? OpenDecisionClient(string agentId) =>
        DecisionModel(agentId) is { } options ? CreateDecisionClient(options) : null;

    private DecisionClient CreateDecisionClient(DecisionOptions options) =>
        options.BaseUrl == null ? new(options, Models.DecideAsync) : new(options);

    public async Task<ToolReview> TestDecisionAsync(string agentId, CancellationToken token = default)
    {
        var settings = DecisionModel(agentId) ?? throw new InvalidOperationException("Select a decision model first.");
        using var client = CreateDecisionClient(settings with { ReviewEnabled = true });
        return await client.ReviewAsync(new("probe", "read_file", """{"file_path":"reports/weekly.csv"}"""),
            requiresApproval: true, cancellationToken: token).ConfigureAwait(false);
    }
}
