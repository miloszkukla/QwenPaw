using QwenPaw.Core;

namespace QwenPaw.Hub;

/// <summary>
/// A trusted host assertion, never a request parameter. MaxTokensPerTurn must bound all model
/// work, including tools, context refreshes, fallback and hidden retries. Set CompleteUsage only
/// if the loop reports every billable attempt as additive usage. Covers can restrict the assertion
/// to particular profiles, step limits and combinations of primary and fallback providers.
/// </summary>
public sealed record HubBudgetPolicy(long MaxTokensPerTurn, bool Verified = false, bool CompleteUsage = false,
    Func<TurnRequest, bool>? Covers = null);

public sealed record HubBudgetUsage(string Subject, string Period, long? TokenLimit, bool InheritsBudget,
    long Charged, long Actual, long Reserved, long Conservative, long Requests)
{
    public long? Remaining => TokenLimit is { } limit ? Math.Max(0, Math.Max(0, limit - Charged) - Reserved) : null;
}

public sealed record HubBudgetSummary(HubBudgetUsage Member, HubBudgetUsage Organization, string TimeZone);
public sealed record HubBudgetDay(string Date, long Charged);
public sealed record HubBudgetModel(string ProviderId, string Model, long InputTokens, long OutputTokens, long CachedTokens);
public sealed record HubBudgetReport(HubBudgetUsage Organization, long? DefaultMemberLimit,
    IReadOnlyList<HubBudgetUsage> Members, string TimeZone, IReadOnlyList<HubBudgetDay> Daily,
    IReadOnlyList<HubBudgetModel> Models);

internal sealed record HubBudgetReservation(string Id, long Reserved, bool Verified);
