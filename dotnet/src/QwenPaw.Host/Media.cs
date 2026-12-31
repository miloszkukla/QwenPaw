using System.Text.Json;
using QwenPaw.Media;
using QwenPaw.Memory;
using QwenPaw.Workspace;

namespace QwenPaw.Host;

public sealed record VoiceProfile(TranscriptionOptions? Remote = null, WhisperOptions? Local = null)
{
    public TranscriptionClient CreateClient() => (Remote, Local) switch
    {
        ({ } remote, null) => new(remote),
        (null, { } local) => new(local),
        _ => throw new ArgumentException("Choose one speech backend.")
    };
}

public sealed partial class PawHost
{
    private readonly Lock _memoryGate = new();
    private readonly Dictionary<string, (WorkspaceService Files, EmbeddingOptions? Options, MemoryService Service)> _memory = [];

    public EmbeddingOptions? Embeddings(string agentId) =>
        JsonSerializer.Deserialize<EmbeddingOptions>(Store.Setting("embeddings:" + agentId) ?? "null", Json);

    public void SaveEmbeddings(string agentId, EmbeddingOptions? options)
    {
        if (options != null)
        {
            if (options.Dimensions > 8192) throw new ArgumentException("Memory supports vectors of up to 8192 dimensions.");
            _ = new EmbeddingClient(options);
        }
        Store.SetSetting("embeddings:" + Agent(agentId).Id, options == null ? null : JsonSerializer.Serialize(options, Json));
    }

    public VoiceProfile? Voice(string agentId) =>
        JsonSerializer.Deserialize<VoiceProfile>(Store.Setting("voice:" + agentId) ?? "null", Json);

    public void SaveVoice(string agentId, VoiceProfile? profile)
    {
        profile?.CreateClient();
        Store.SetSetting("voice:" + Agent(agentId).Id, profile == null ? null : JsonSerializer.Serialize(profile, Json));
    }

    public MemoryService Memory(string id, bool summarize = false)
    {
        var agent = Agent(id);
        var files = Workspace(id);
        if (summarize) return new(files, (prompt, token) =>
            Runtime.GenerateTextAsync(Provider(agent.ProviderId), prompt, token, agentId: agent.Id));

        lock (_memoryGate)
        {
            var options = Embeddings(id);
            if (_memory.TryGetValue(id, out var cached) && cached.Files == files && cached.Options == options)
                return cached.Service;
            // Each model gets its own vector space. A configuration change
            // also refreshes the approval policy for new memory_search calls.
            var service = new MemoryService(files, embed: options == null ? null : new EmbeddingClient(options).EmbedAsync);
            _memory[id] = (files, options, service);
            return service;
        }
    }
}
