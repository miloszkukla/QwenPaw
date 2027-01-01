namespace QwenPaw.Core;

/// <summary>A single conversation's choice, keyed by exact provider, model and transport.</summary>
public sealed record ChatReasoningPreference(string ProviderId, string Model, ProviderKind Kind, string Effort)
{
    public bool Matches(ProviderProfile profile) =>
        ProviderId == profile.Id && Model == profile.Model && Kind == profile.Kind;
}

/// <summary>Project a conversation override onto one already selected provider, leaving profile defaults intact.</summary>
public static class ChatReasoning
{
    public const int MaxPreferences = 32;
    private static readonly IReadOnlyList<string> Basic = ["low", "medium", "high"];
    private static readonly IReadOnlyList<string> Extended = [.. Basic, "xhigh"];
    private static readonly IReadOnlyList<string> Maximum = [.. Extended, "max"];

    /// <summary>Explicit effort values. A null preference always inherits the profile's own setting.</summary>
    public static IReadOnlyList<string> Options(ProviderProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!Label(profile.Id, 128) || !Label(profile.Model, 256) || profile.ManagedLocal ||
            profile.BaseUrl?.StartsWith("local://", StringComparison.OrdinalIgnoreCase) == true ||
            profile.KeyVariable?.StartsWith("QWENPAW_LOCAL_SESSION_", StringComparison.Ordinal) == true)
            return [];
        if (profile.Kind == ProviderKind.Codex) return Maximum;
        if (!Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            return [];
        // The native Ollama adapter has no effort parameter. Its /v1 route uses OpenAI Chat.
        var kind = profile.Kind == ProviderKind.Ollama && url.AbsoluteUri.TrimEnd('/').EndsWith("/v1", StringComparison.Ordinal)
            ? ProviderKind.OpenAI : profile.Kind;
        if (kind is not (ProviderKind.OpenAI or ProviderKind.Responses)) return [];

        var model = profile.Model.ToLowerInvariant();
        if (kind == ProviderKind.OpenAI && url.Host.EndsWith(".aliyuncs.com", StringComparison.Ordinal))
            return DashScope(model);
        model = model[(model.LastIndexOf('/') + 1)..];
        if (model.StartsWith("gpt-4", StringComparison.Ordinal) || model.StartsWith("gpt-3", StringComparison.Ordinal) ||
            model.StartsWith("text-embedding-", StringComparison.Ordinal) || model.StartsWith("gpt-image-", StringComparison.Ordinal))
            return [];
        // Preserve the model-card distinctions between Chat and Responses in the bundled catalog.
        return model switch
        {
            "gpt-6.3-astra" when kind == ProviderKind.OpenAI => Extended,
            "gpt-6.3-astra" or "gpt-6.2-sol" or "gpt-6.2-astra" or "gpt-6.1-sol" or "gpt-6-astra" => Maximum,
            "gpt-6.1-terra" or "gpt-6-luna" or "gpt-6-sol" or "gpt-5.6" or "gpt-5.6-sol"
                or "gpt-5.6-luna" or "gpt-5.6-terra" => ["none", .. Maximum],
            "gpt-5.2" or "gpt-5.5" or "gpt-5.5-2026-04-23" => ["none", .. Extended],
            "gpt-5" or "gpt-5-mini" or "gpt-5-nano" => ["minimal", .. Basic],
            "deepseek-v4-pro" or "deepseek-flash" => ["low", "high", "max"],
            _ when model.StartsWith("gpt-5.", StringComparison.Ordinal) => Extended,
            _ => Basic
        };
    }

    private static IReadOnlyList<string> DashScope(string model) => model switch
    {
        "qwen4-max" => ["off", "low", "high", "xhigh"],
        "deepseek-v4.1-flash-1214" or "deepseek-v4-pro-0813" or "deepseek-v4-flash-0731"
            or "deepseek-v4.1-flash" => ["off", "low", "high", "max"],
        "deepseek-v4-pro" or "deepseek-v4-flash" or "glm-5" or "glm-5.1" or "glm-5.2" => ["off", "high", "max"],
        "glm-5.3" or "glm-5.4" => ["low", "high", "max"],
        "kimi-k3.1-pro" => ["off", .. Basic, "max"],
        "kimi/kimi-k3.1-pro" or "kimi/kimi-k3.1-pro-highspeed" => ["max"],
        // Budget models can be disabled through the existing enable_thinking switch.
        "qwen3.8-max" or "qwen3.8-flash" or "qwen3.7-max" or "qwen3.7-plus" or "qwen3.6-plus"
            or "qwen3.8-max-0902" or "qwen3.8-2.4t-a95b" or "qwen3.8-27b" => ["off"],
        _ => []
    };

    public static string? Preference(ChatSpec chat, ProviderProfile profile)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(profile);
        var entry = chat.ReasoningPreferences?.FirstOrDefault(p => p.Matches(profile));
        return entry != null && Options(profile).Contains(entry.Effort, StringComparer.Ordinal) ? entry.Effort : null;
    }

    public static ProviderProfile Resolve(ChatSpec chat, ProviderProfile profile) =>
        Preference(chat, profile) is { } effort && effort != profile.ReasoningEffort
            ? profile with { ReasoningEffort = effort } : profile;

    /// <summary>Validate stored metadata independently of whether a previously selected profile still exists.</summary>
    public static void Validate(ChatSpec chat)
    {
        ArgumentNullException.ThrowIfNull(chat);
        if (chat.ReasoningPreferences is { } values) ValidateEntries(values);
    }

    internal static void ValidateEntries(ChatReasoningPreference[] values)
    {
        if (values.Length > MaxPreferences) throw new InvalidDataException("Too many conversation reasoning preferences.");
        var keys = new HashSet<(string, string, ProviderKind)>();
        foreach (var value in values)
        {
            if (value == null || !Label(value.ProviderId, 128) || !Label(value.Model, 256) ||
                !keys.Add((value.ProviderId, value.Model, value.Kind)) || value.Kind switch
                {
                    ProviderKind.Codex => !Maximum.Contains(value.Effort, StringComparer.Ordinal),
                    ProviderKind.OpenAI or ProviderKind.Ollama => value.Effort is not
                        ("off" or "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max"),
                    ProviderKind.Responses => value.Effort is not
                        ("none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max"),
                    _ => true
                })
                throw new InvalidDataException("Invalid or duplicate conversation reasoning preference.");
        }
    }

    private static bool Label(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > limit || value.Trim() != value) return false;
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i])) return false;
            if (!char.IsSurrogate(value[i])) continue;
            if (!char.IsSurrogatePair(value, i)) return false;
            i++;
        }
        return true;
    }
}
