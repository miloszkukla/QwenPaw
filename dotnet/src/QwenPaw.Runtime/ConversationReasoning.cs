using QwenPaw.Core;

namespace QwenPaw.Runtime;

/// <summary>Owner-visible reasoning choices for a single model. No credentials or endpoint addresses.</summary>
public sealed record ConversationReasoning(string ProviderId, string Model, string? Effort, string? EffectiveEffort,
    IReadOnlyList<string> Options)
{
    public static ConversationReasoning Describe(ChatSpec chat, ProviderProfile provider) =>
        new(provider.Id, provider.Model, ChatReasoning.Preference(chat, provider),
            ChatReasoning.Resolve(chat, provider).ReasoningEffort, ChatReasoning.Options(provider));
}
