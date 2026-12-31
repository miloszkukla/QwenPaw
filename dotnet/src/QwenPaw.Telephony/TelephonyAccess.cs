using System.Collections.Frozen;
using QwenPaw.Channels;

namespace QwenPaw.Telephony;

/// <summary>Both native identities must match exactly. Empty lists deny all access.</summary>
public sealed class TelephonyAccess(IEnumerable<string> allowedSenders, IEnumerable<string> allowedConversations)
{
    private readonly FrozenSet<string> _senders = allowedSenders.ToFrozenSet(StringComparer.Ordinal);
    private readonly FrozenSet<string> _conversations = allowedConversations.ToFrozenSet(StringComparer.Ordinal);

    internal bool Accepts(string sender, string conversation) =>
        Valid(sender) && _senders.Contains(sender) && Valid(conversation) && _conversations.Contains(conversation);

    internal void Authorize(ChannelTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!Valid(target.ConversationId) || !_conversations.Contains(target.ConversationId))
            throw new UnauthorizedAccessException("Destination is outside the conversation allowlist.");
    }

    private static bool Valid(string id) =>
        !string.IsNullOrWhiteSpace(id) && !id.Any(char.IsControl);
}

internal static class TelephonySecrets
{
    internal static string Get(string variable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(variable);
        string? value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
            throw new InvalidOperationException("Missing or invalid telephony credential.");
        return value;
    }
}
