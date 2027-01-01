using QwenPaw.Core;

namespace QwenPaw.Runtime;

public sealed partial class PawRuntime
{
    /// <summary>Reserve an idle conversation across local hosts while its model-specific preference changes.</summary>
    public ChatSpec SetChatReasoning(ChatSpec expected, ProviderProfile provider, string? effort)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(provider);
        using var lease = ReserveIdle(expected.Id);
        return _store.SetChatReasoning(expected, provider, effort);
    }
}
