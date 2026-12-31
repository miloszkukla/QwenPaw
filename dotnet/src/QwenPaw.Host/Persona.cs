using System.Text.Json;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed record AgentPersona(string[]? Files = null, bool AutomaticMemory = false,
    bool Onboarding = false, string Language = "en");

public sealed partial class PawHost
{
    private static AgentPersona ReadPersona(string? value) => value == null ? new() :
        JsonSerializer.Deserialize<AgentPersona>(value, Json) ?? throw new InvalidDataException("Invalid persona settings.");

    public AgentPersona Persona(string agentId) => ReadPersona(Store.Setting("persona:" + Agent(agentId).Id));

    public void SavePersona(string agentId, AgentPersona settings)
    {
        if (settings.Language is not ("en" or "zh" or "ru"))
            throw new ArgumentException("Choose en, zh or ru for the template language.");
        using var lease = WorkspaceLease.Acquire(Root, agentId, exclusive: true);
        var current = Persona(agentId);
        var files = Workspace(agentId);
        if (settings.Files != null)
            settings = settings with { Files = files.ValidatePersonaFiles(settings.Files) };
        if (current.Language != settings.Language || settings.Onboarding && !current.Onboarding)
            files.ApplyAgentTemplates(settings.Language, settings.Onboarding, replaceUnmodified: current.Language != settings.Language);
        Store.SetSetting("persona:" + agentId, JsonSerializer.Serialize(settings, Json));
    }
}
