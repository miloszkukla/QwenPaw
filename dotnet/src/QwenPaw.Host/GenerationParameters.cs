using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Core;
using QwenPaw.Providers;

namespace QwenPaw.Host;

/// <summary>Only these sampling controls may be patched. The request body and transport remain host-owned.</summary>
public static class GenerationParameters
{
    private static readonly JsonSerializerOptions Wire = new()
    {
        AllowDuplicateProperties = false, MaxDepth = 4,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record Values(int? MaxTokens, double? Temperature, double? TopP, int? TopK,
        double? FrequencyPenalty, double? PresencePenalty, int? Seed, string[]? Stop);

    public static string Describe(ProviderProfile profile) =>
        JsonSerializer.Serialize(new Values(profile.MaxTokens, profile.Temperature, profile.TopP, profile.TopK,
            profile.FrequencyPenalty, profile.PresencePenalty, profile.Seed, profile.Stop), Wire);

    public static ProviderProfile Apply(ProviderProfile profile, string json)
    {
        if (profile.Kind == ProviderKind.Codex || profile.Id == ModelRouter.Local.Id)
            throw new ArgumentException("Choose a configurable HTTP model.");
        if (string.IsNullOrWhiteSpace(json) || json.Length > 16384)
            throw new ArgumentException("Enter a JSON object up to 16,384 characters.");
        try
        {
            var fields = JsonElement.Parse(json, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            var values = fields.Deserialize<Values>(Wire) ?? throw new ArgumentException("Provide generation parameters.");
            bool Has(string key) => fields.TryGetProperty(key, out _);
            if (Has("max_tokens") && (values.MaxTokens is not > 0 || values.MaxTokens >= profile.ContextSize))
                throw new ArgumentException("Choose a positive output limit below the context size.");
            return ProviderGeneration.Validate(profile with
            {
                MaxTokens = values.MaxTokens ?? profile.MaxTokens,
                Temperature = Has("temperature") ? values.Temperature : profile.Temperature,
                TopP = Has("top_p") ? values.TopP : profile.TopP,
                TopK = Has("top_k") ? values.TopK : profile.TopK,
                FrequencyPenalty = Has("frequency_penalty") ? values.FrequencyPenalty : profile.FrequencyPenalty,
                PresencePenalty = Has("presence_penalty") ? values.PresencePenalty : profile.PresencePenalty,
                Seed = Has("seed") ? values.Seed : profile.Seed,
                Stop = Has("stop") ? values.Stop : profile.Stop
            });
        }
        catch (JsonException)
        {
            throw new ArgumentException("Use one JSON object with supported generation parameters and no duplicate names.");
        }
    }
}
