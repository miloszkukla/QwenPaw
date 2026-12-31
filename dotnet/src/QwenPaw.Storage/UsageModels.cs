namespace QwenPaw.Storage;

/// <summary>All filters intersect. Calendar bounds include both endpoints in the selected zone, UTC by default.</summary>
public sealed record UsageFilter(string? AgentId = null, string? ChatId = null, DateOnly? From = null,
    DateOnly? To = null, string? ProviderId = null, string? Model = null, string? Purpose = null,
    TimeZoneInfo? TimeZone = null);

public sealed record UsageRow(string ProviderId, string Model, string Purpose, long Runs,
    long InputTokens, long OutputTokens, long CachedTokens)
{
    public long TotalTokens => checked(InputTokens + OutputTokens);
}

public sealed record DailyUsageRow(DateOnly Date, string ProviderId, string Model, string Purpose, long Runs,
    long InputTokens, long OutputTokens, long CachedTokens)
{
    public long TotalTokens => checked(InputTokens + OutputTokens);
}

/// <summary>Runs count distinct run IDs in each group. A run touching multiple groups counts once overall.</summary>
public sealed record UsageReport(IReadOnlyList<UsageRow> Rows, IReadOnlyList<DailyUsageRow> Daily,
    long Runs, long InputTokens, long OutputTokens, long CachedTokens)
{
    public long TotalTokens => checked(InputTokens + OutputTokens);
}
