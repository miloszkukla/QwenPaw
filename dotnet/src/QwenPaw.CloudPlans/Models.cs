namespace QwenPaw.CloudPlans;

public enum ProposalStatus { Pending, Selected, ChangesRequested, Declined, Expired }

public sealed record ProposalCell(string Text, string? Url = null);

public sealed record ProposalRow(ProposalCell[] Cells)
{
    public bool IsTotal => Cells[0].Text.TrimStart() is { } first &&
        (first.StartsWith("合计", StringComparison.Ordinal) || first.StartsWith("总计", StringComparison.Ordinal) ||
         first.StartsWith("total", StringComparison.OrdinalIgnoreCase));
}

public sealed record ResourceProposal(string Name, ProposalRow[] Rows)
{
    // Estimates are supplied by the author. Currency, time units and discounts may differ.
    public string? EstimatedCost => Rows.LastOrDefault(r => r.IsTotal)?.Cells[^1].Text;
}

public sealed record ProposalChoice(int? ProposalNumber, string? Notes, DateTimeOffset DecidedAt);

public sealed record ProposalComparison(string Id, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
    ResourceProposal[] Proposals, ProposalStatus Status = ProposalStatus.Pending, ProposalChoice? Choice = null)
{
    public string[] Headers => [.. ProposalTables.Headers];
}

public sealed record PrdStory(string Id, string Title, string Description, string[] AcceptanceCriteria,
    int Priority, bool Passes = false, string Notes = "");

public sealed record PrdDocument(string Project, string BranchName, string Description, PrdStory[] UserStories);

public sealed record PrdReview(long Revision, DateTimeOffset ReviewedAt, string? Notes);

/// <summary>Revision identifies a whole snapshot. PrdRevision identifies the last edit to story content.</summary>
public sealed record CloudPlan(long Revision = 0, DateTimeOffset? UpdatedAt = null, string Operation = "empty",
    ProposalComparison? Comparison = null, PrdDocument? Prd = null, long PrdRevision = 0, PrdReview? Review = null)
{
    public long? ReviewedRevision => Review?.Revision;
    public bool IsReviewed => Prd != null && ReviewedRevision == PrdRevision;
    public int Passed => Prd?.UserStories.Count(s => s.Passes) ?? 0;
    public int Total => Prd?.UserStories.Length ?? 0;
    public bool AllDone => Total > 0 && Passed == Total;
}
