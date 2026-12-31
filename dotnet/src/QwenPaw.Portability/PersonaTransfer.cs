using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Portability;

internal static class PersonaTransfer
{
    private sealed record Persona(string[]? Files = null, bool AutomaticMemory = false,
        bool Onboarding = false, string Language = "en");

    private static readonly JsonSerializerOptions Json = new(Transfer.Json)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static void Apply(PawStore store, string profile, string agent, bool restricted)
    {
        var key = "persona:" + agent;
        var raw = store.Setting(key);
        if (!restricted && raw == null) return;
        try
        {
            var setting = raw == null ? new Persona() : JsonSerializer.Deserialize<Persona>(raw, Json);
            if (setting?.Language is not ("en" or "zh" or "ru"))
                throw new InvalidDataException("Invalid persona language.");
            if (restricted)
            {
                // Null uses the default documents. An empty list requires the user to select files first.
                store.SetSetting(key, JsonSerializer.Serialize(new Persona([], Language: setting.Language), Json));
            }
            else if (setting.Files is { Length: > 0 })
            {
                var root = Transfer.Workspace(profile, agent);
                if (!Directory.Exists(root)) throw new InvalidDataException("Missing persona workspace.");
                new WorkspaceService(root).ValidatePersonaFiles(setting.Files);
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("Invalid persona settings or workspace document selection.", ex);
        }
    }
}
