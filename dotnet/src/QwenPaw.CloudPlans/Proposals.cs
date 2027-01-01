using System.Text.Json;

namespace QwenPaw.CloudPlans;

public sealed partial class CloudPlanService
{
    public CloudPlan Compare(string chatId, long expectedRevision, string dataJson, string? strategyNamesJson = null,
        CancellationToken cancellationToken = default) =>
        Change(chatId, expectedRevision, (plan, now) => Present(plan, now, PlanInput.Parse(dataJson),
            strategyNamesJson == null ? null : PlanInput.Parse(strategyNamesJson), cancellationToken), cancellationToken);

    private static CloudPlan Present(CloudPlan plan, DateTimeOffset now, JsonElement data, JsonElement? names,
        CancellationToken token) => plan with
        {
            Operation = "compare",
            Comparison = new(Guid.NewGuid().ToString("N"), now, now.AddHours(1), ProposalTables.Parse(data, names, token))
        };

    public CloudPlan Choose(string chatId, long expectedRevision, string comparisonId, int proposalNumber,
        string? notes = null, CancellationToken cancellationToken = default) =>
        Decide(chatId, expectedRevision, comparisonId, ProposalStatus.Selected, proposalNumber, notes, cancellationToken);

    public CloudPlan RequestChanges(string chatId, long expectedRevision, string comparisonId, string feedback,
        CancellationToken cancellationToken = default) =>
        Decide(chatId, expectedRevision, comparisonId, ProposalStatus.ChangesRequested, null, feedback, cancellationToken);

    public CloudPlan Decline(string chatId, long expectedRevision, string comparisonId, string? reason = null,
        CancellationToken cancellationToken = default) =>
        Decide(chatId, expectedRevision, comparisonId, ProposalStatus.Declined, null, reason, cancellationToken);

    private CloudPlan Decide(string chatId, long expectedRevision, string comparisonId, ProposalStatus status,
        int? number, string? notes, CancellationToken token) => Change(chatId, expectedRevision, (plan, now) =>
    {
        if (plan.Comparison is not { Status: ProposalStatus.Pending } comparison || comparison.Id != comparisonId)
            throw new InvalidOperationException("Select the current pending comparison. Expired proposals require a new comparison.");
        if (number < 1 || number > comparison.Proposals.Length) throw new ArgumentOutOfRangeException(nameof(number));
        if (status == ProposalStatus.ChangesRequested && string.IsNullOrWhiteSpace(notes))
            throw new ArgumentException("Describe the changes you want.");
        return plan with
        {
            Operation = status switch
            {
                ProposalStatus.Selected => "choose",
                ProposalStatus.ChangesRequested => "request_changes",
                _ => "decline"
            },
            Comparison = comparison with { Status = status, Choice = new(number, PlanInput.OptionalNotes(notes), now) }
        };
    }, token);

    private static void ValidateComparison(ProposalComparison comparison, DateTimeOffset updatedAt)
    {
        if (!Guid.TryParseExact(comparison.Id, "N", out _) || comparison.CreatedAt > updatedAt ||
            comparison.ExpiresAt - comparison.CreatedAt != TimeSpan.FromHours(1))
            throw new InvalidDataException("Invalid proposal comparison.");
        ProposalTables.Validate(comparison.Proposals);
        if (comparison.Status is ProposalStatus.Pending or ProposalStatus.Expired)
        {
            if (comparison.Choice != null || comparison.Status == ProposalStatus.Expired && updatedAt < comparison.ExpiresAt)
                throw new InvalidDataException("Invalid pending proposal.");
            return;
        }
        if (comparison.Choice is not { } choice || choice.DecidedAt < comparison.CreatedAt ||
            choice.DecidedAt >= comparison.ExpiresAt || choice.DecidedAt > updatedAt ||
            (comparison.Status == ProposalStatus.Selected) != choice.ProposalNumber.HasValue ||
            choice.ProposalNumber < 1 || choice.ProposalNumber > comparison.Proposals.Length ||
            comparison.Status == ProposalStatus.ChangesRequested && string.IsNullOrWhiteSpace(choice.Notes))
            throw new InvalidDataException("Invalid proposal decision.");
        PlanInput.OptionalNotes(choice.Notes);
    }
}
