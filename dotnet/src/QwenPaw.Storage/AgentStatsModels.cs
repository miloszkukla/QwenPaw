namespace QwenPaw.Storage;

/// <summary>Observed activity for a date or an inclusive range. Token counts exclude unreported usage.</summary>
public sealed record AgentStatsTotals(long Chats, long ActiveSessions, long UserMessages, long AssistantMessages,
    long ToolCalls, long ModelCalls, long InputTokens, long OutputTokens, long CachedTokens)
{
    public long TotalMessages => checked(UserMessages + AssistantMessages);
    public long TotalTokens => checked(InputTokens + OutputTokens);

    // Native usage has no provider-specific cache eligibility or observation flag.
    public long? CacheEligibleInputTokens => null;
    public double? CacheHitRate => null;
}

public sealed record AgentStatsDay(DateOnly Date, AgentStatsTotals Totals);

public sealed record AgentChannelStats(string Channel, long SessionCount, long UserMessages, long AssistantMessages)
{
    public long TotalMessages => checked(UserMessages + AssistantMessages);
}

public sealed record AgentStatsSummary(string AgentId, DateOnly Start, DateOnly End, AgentStatsTotals Totals,
    IReadOnlyList<AgentStatsDay> Daily, IReadOnlyList<AgentChannelStats> Channels);

/// <summary>Owner-requested activity across this profile, with no identities or channel details.</summary>
public sealed record AgentActivityDay(DateOnly Date, long ModelCalls, long ToolCalls);
