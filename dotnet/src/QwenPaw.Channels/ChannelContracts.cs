using System.Collections.Frozen;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("QwenPaw.Channels.Tests")]

namespace QwenPaw.Channels;

public sealed record ChannelTarget(string ConversationId, string? ThreadId = null);

public sealed record IncomingMessage(
    string Channel, string EventId, string SenderId, string SessionId,
    ChannelTarget Target, string Text, bool IsGroup);

public interface IChannelHandler
{
    /// <summary>Complete after accepting the message for processing. Some protocols acknowledge receipt before this callback.</summary>
    Task HandleAsync(IncomingMessage message, CancellationToken cancellationToken);
}

public interface ITextChannel : IDisposable
{
    string Name { get; }

    /// <summary>Receives until cancellation or a transport or handler error. Use one receiver per bot.</summary>
    Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken);

    /// <summary>Returns channel-specific receipts in send order. A failure may follow a partial delivery.</summary>
    Task<IReadOnlyList<string>> SendAsync(
        ChannelTarget target, string text, CancellationToken cancellationToken = default);
}

/// <summary>Exact platform IDs only. Empty lists deny access and are never wildcards.</summary>
public sealed class ChannelAccess(IEnumerable<string> allowedSenders, IEnumerable<string> allowedConversations)
{
    private readonly FrozenSet<string> _senders = allowedSenders.ToFrozenSet(StringComparer.Ordinal);
    private readonly FrozenSet<string> _conversations = allowedConversations.ToFrozenSet(StringComparer.Ordinal);

    internal bool Accepts(string senderId, string conversationId) =>
        !string.IsNullOrWhiteSpace(senderId) && _senders.Contains(senderId) &&
        !string.IsNullOrWhiteSpace(conversationId) && _conversations.Contains(conversationId);

    internal void Authorize(ChannelTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (string.IsNullOrWhiteSpace(target.ConversationId) || !_conversations.Contains(target.ConversationId))
            throw new UnauthorizedAccessException("The destination is not in the conversation allowlist.");
    }
}
