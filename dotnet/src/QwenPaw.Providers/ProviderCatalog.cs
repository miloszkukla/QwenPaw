using System.Collections.ObjectModel;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Providers;

/// <summary>Offline choices from the upstream revision. A catalog entry does not imply account access.</summary>
public static class ProviderCatalog
{
    private static readonly Dictionary<string, IReadOnlyList<string>> ModelIds = new(StringComparer.Ordinal);

    public static IReadOnlyList<ProviderProfile> Presets { get; } = Load();

    public static IReadOnlyList<string> Models(string providerId) => ModelIds.GetValueOrDefault(providerId) ?? [];

    private static ReadOnlyCollection<ProviderProfile> Load()
    {
        using var stream = typeof(ProviderCatalog).Assembly.GetManifestResourceStream("QwenPaw.Providers.Catalog.json")
            ?? throw new InvalidOperationException("The bundled QwenPaw provider catalog is missing.");
        using var data = JsonDocument.Parse(stream);
        var profiles = new List<ProviderProfile>();
        foreach (var record in data.RootElement.GetProperty("providers").EnumerateObject())
        {
            var id = record.Name;
            var url = record.Value.Items("api_urls").FirstOrDefault().GetStringOrDefault();
            var models = record.Value.Field("defaults").Items("default_model_ids")
                .Concat(record.Value.Items("templates"))
                .Select(x => x.GetString()).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            // The chat and Responses endpoints have different model support.
            if (id == "openai")
                models.RemoveAll(m => m.StartsWith("gpt-6", StringComparison.Ordinal));
            ModelIds[id] = models.AsReadOnly();
            if (string.IsNullOrEmpty(url))
                continue; // Deployment-specific URLs such as Azure require manual setup.

            var (name, kind, key) = id switch
            {
                "openai" => ("OpenAI Chat", ProviderKind.OpenAI, "OPENAI_API_KEY"),
                "openai-response" => ("OpenAI Responses", ProviderKind.Responses, "OPENAI_API_KEY"),
                "anthropic" => ("Anthropic", ProviderKind.Anthropic, "ANTHROPIC_API_KEY"),
                "gemini" => ("Google Gemini", ProviderKind.Gemini, "GEMINI_API_KEY"),
                "dashscope" => ("DashScope", ProviderKind.OpenAI, "DASHSCOPE_API_KEY"),
                "minimax" or "minimax-cn" => (id == "minimax" ? "MiniMax" : "MiniMax China", ProviderKind.Anthropic, "MINIMAX_API_KEY"),
                "openrouter" => ("OpenRouter", ProviderKind.OpenAI, "OPENROUTER_API_KEY"),
                "modelscope" => ("ModelScope", ProviderKind.OpenAI, "MODELSCOPE_API_KEY"),
                "deepseek" => ("DeepSeek", ProviderKind.OpenAI, "DEEPSEEK_API_KEY"),
                "kilo" => ("Kilo Code", ProviderKind.OpenAI, null),
                _ => (System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(id.Replace('-', ' ')),
                    ProviderKind.OpenAI, id.ToUpperInvariant().Replace('-', '_') + "_API_KEY")
            };
            profiles.Add(new(id, name, kind, url, models.FirstOrDefault() ?? "", key));
        }
        profiles.Add(new("ollama", "Ollama", ProviderKind.Ollama, "http://127.0.0.1:11434", ""));
        profiles.Add(new("lmstudio", "LM Studio", ProviderKind.OpenAI, "http://127.0.0.1:1234/v1", ""));
        return profiles.AsReadOnly();
    }

    private static string? GetStringOrDefault(this JsonElement value)
        => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
