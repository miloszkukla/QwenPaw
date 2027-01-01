using QwenPaw.Core;

namespace QwenPaw.Storage;

public enum SessionSort { Updated, Created }

/// <summary>Offset is zero-based. The archive flag selects exactly one tab.</summary>
public sealed record SessionQuery(string AgentId, bool Archived = false, string? Name = null, string? UserId = null,
    string? Channel = null, int Offset = 0, int Limit = 25, SessionSort Sort = SessionSort.Updated, bool Descending = true);

/// <summary>A revision is scoped to the current profile, agent and conversation.</summary>
public sealed record SessionSnapshot(ChatSpec Chat, int MessageCount, bool Running, string Revision);

/// <summary>Rows and Total reflect the filters. Counts and available channels cover both tabs of this agent.</summary>
public sealed record SessionPage(IReadOnlyList<SessionSnapshot> Rows, IReadOnlyList<string> Channels, int Total,
    int ActiveCount, int ArchivedCount)
{
    public bool ChannelsTruncated { get; init; }
}

public enum SessionConflict { Changed, Busy, Missing, WrongAgent }

public sealed class SessionConflictException(SessionConflict reason) : InvalidOperationException(reason switch
{
    SessionConflict.Missing => "The conversation no longer exists for this agent.",
    SessionConflict.WrongAgent => "This review belongs to a different agent.",
    SessionConflict.Busy => "Finish or cancel the active conversation or tool before trying again.",
    _ => "The conversation changed. Reload and review it again."
})
{
    public SessionConflict Reason { get; } = reason;
}
