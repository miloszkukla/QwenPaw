namespace QwenPaw.CloudPlans;

public sealed partial class CloudPlanService
{
    public CloudPlan ManagePrd(string chatId, long expectedRevision, string argumentsJson,
        CancellationToken cancellationToken = default) =>
        Change(chatId, expectedRevision, (plan, _) => PrdEdits.Apply(plan, PlanInput.Parse(argumentsJson)), cancellationToken);

    public CloudPlan Review(string chatId, long expectedRevision, string? notes = null,
        CancellationToken cancellationToken = default) => Change(chatId, expectedRevision, (plan, now) =>
    {
        if (plan.Prd is not { UserStories.Length: > 0 } || plan.IsReviewed)
            throw new InvalidOperationException("Choose a nonempty PRD revision that still needs review.");
        return plan with { Operation = "review", Review = new(plan.PrdRevision, now, PlanInput.OptionalNotes(notes)) };
    }, cancellationToken);

    public CloudPlan MarkPassed(string chatId, long expectedRevision, IReadOnlyList<string> storyIds,
        CancellationToken cancellationToken = default) => Change(chatId, expectedRevision, (plan, _) =>
    {
        if (plan.Prd is not { } document || !plan.IsReviewed)
            throw new InvalidOperationException("Review this PRD revision before recording story progress.");
        var selected = PrdEdits.Targets(document, storyIds);
        if (!document.UserStories.Any(s => selected.Contains(s.Id) && !s.Passes))
            throw new InvalidOperationException("The selected stories have already passed.");
        var stories = document.UserStories.Select(s => selected.Contains(s.Id) ? s with { Passes = true } : s).ToArray();
        return plan with { Operation = "mark_passed", Prd = document with { UserStories = stories } };
    }, cancellationToken);
}
