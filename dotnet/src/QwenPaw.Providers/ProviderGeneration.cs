using System.Text;
using QwenPaw.Core;

namespace QwenPaw.Providers;

/// <summary>Fields accepted by the wire protocol. Individual models may impose narrower limits.</summary>
public sealed record GenerationCapabilities(bool Temperature = false, bool TopP = false, bool TopK = false,
    bool FrequencyPenalty = false, bool PresencePenalty = false, bool Seed = false, int MaxStopSequences = 0)
{
    public bool Stop => MaxStopSequences > 0;
}

public static class ProviderGeneration
{
    public const int MaxStopLength = 256;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static GenerationCapabilities Capabilities(ProviderProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Kind == ProviderKind.Codex)
            return new();
        if (profile.KeyVariable?.StartsWith(LoopbackCredential.Prefix, StringComparison.Ordinal) == true)
            return new(Temperature: true);
        if (profile.Id == "qwenpaw-local" || profile.BaseUrl?.StartsWith("local://", StringComparison.Ordinal) == true)
            return new();

        var protocol = Endpoint.ProtocolFor(profile);
        bool dashScope = protocol == ProviderKind.OpenAI && Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var uri)
            && uri.Host.EndsWith(".aliyuncs.com", StringComparison.Ordinal)
            && uri.Host.Split('.').Any(part => part == "dashscope" || part.StartsWith("dashscope-", StringComparison.Ordinal));
        return protocol switch
        {
            ProviderKind.OpenAI => new(Temperature: true, TopP: true, TopK: dashScope, FrequencyPenalty: true,
                PresencePenalty: true, Seed: true, MaxStopSequences: 4),
            ProviderKind.Responses => new(Temperature: true, TopP: true),
            ProviderKind.Anthropic => new(Temperature: true, TopP: true, TopK: true, MaxStopSequences: 4),
            ProviderKind.Gemini or ProviderKind.Ollama => new(Temperature: true, TopP: true, TopK: true,
                FrequencyPenalty: true, PresencePenalty: true, Seed: true,
                MaxStopSequences: protocol == ProviderKind.Gemini ? 5 : 4),
            _ => new()
        };
    }

    /// <summary>Validate only the typed generation controls. The host owns account and endpoint validation.</summary>
    public static ProviderProfile Validate(ProviderProfile profile)
    {
        var supported = Capabilities(profile);
        static void Require(bool available, string name)
        {
            if (!available)
                throw new ArgumentException($"The selected provider does not support {name}.");
        }

        if (profile.Temperature is { } temperature)
        {
            Require(supported.Temperature, "temperature");
            int maximum = profile.Kind == ProviderKind.Anthropic ? 1 : 2;
            if (!double.IsFinite(temperature) || temperature < 0 || temperature > maximum)
                throw new ArgumentException($"Choose a temperature between 0 and {maximum}.");
        }
        if (profile.TopP is { } topP)
        {
            Require(supported.TopP, "top_p");
            if (!double.IsFinite(topP) || topP is <= 0 or > 1)
                throw new ArgumentException("Choose a top_p above 0 and at most 1.");
            if (profile.Kind == ProviderKind.Anthropic && profile.Temperature != null)
                throw new ArgumentException("For Anthropic choose either temperature or top_p.");
        }
        if (profile.TopK is { } topK)
        {
            Require(supported.TopK, "top_k");
            if (topK is < 1 or > 100)
                throw new ArgumentException("Choose a top_k between 1 and 100.");
        }
        if (profile.FrequencyPenalty is { } frequency)
        {
            Require(supported.FrequencyPenalty, "frequency_penalty");
            if (!double.IsFinite(frequency) || frequency is < -2 or > 2)
                throw new ArgumentException("Choose a frequency penalty between -2 and 2.");
        }
        if (profile.PresencePenalty is { } presence)
        {
            Require(supported.PresencePenalty, "presence_penalty");
            if (!double.IsFinite(presence) || presence is < -2 or > 2)
                throw new ArgumentException("Choose a presence penalty between -2 and 2.");
        }
        if (profile.Seed is { } seed)
        {
            Require(supported.Seed, "a sampling seed");
            if (seed < 0)
                throw new ArgumentException("Choose a nonnegative sampling seed.");
        }
        if (profile.Stop is { } stops)
        {
            Require(supported.Stop, "stop sequences");
            if (stops.Length < 1 || stops.Length > supported.MaxStopSequences)
                throw new ArgumentException($"Supply between 1 and {supported.MaxStopSequences} stop sequences.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string value in stops)
            {
                if (string.IsNullOrEmpty(value) || value.Length > MaxStopLength || !seen.Add(value) ||
                    value.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
                    throw new ArgumentException($"Use distinct nonempty stop sequences of up to {MaxStopLength} characters.");
                try { _ = StrictUtf8.GetByteCount(value); }
                catch (EncoderFallbackException) { throw new ArgumentException("Use valid Unicode in stop sequences."); }
            }
        }
        return profile;
    }

    internal static ProviderProfile ForRequest(ProviderProfile profile)
    {
        if (profile.Stop is { Length: <= 5 } stops)
            profile = profile with { Stop = [.. stops] };
        try { return Validate(profile); }
        catch (ArgumentException error) { throw new ProviderException(error.Message); }
    }

    internal static bool Equivalent(ProviderProfile first, ProviderProfile second) =>
        first == second || first.Stop != null && second.Stop != null && first with { Stop = second.Stop } == second &&
        first.Stop.SequenceEqual(second.Stop, StringComparer.Ordinal);
}
