namespace QwenPaw.Loops;

public sealed partial class LoopService
{
    private Slot BeginStep(Slot slot, RunnerLease runner)
    {
        if (slot.Runner != runner.Id || slot.Session.Phase != LoopPhase.Ready)
            return Released(slot, runner);
        var session = slot.Session;
        if (Exhaustion(session) is { } reason)
            return Move(slot, session, LoopPhase.BudgetExhausted, reason);
        if (session.PendingVerification)
            return Move(slot, session, LoopPhase.Verifying, runner: runner.Id, countTime: true);

        if (session.Mode == LoopMode.Mission)
        {
            var passed = session.Stories.Where(s => s.Passed).Select(s => s.Story.Id).ToHashSet(StringComparer.Ordinal);
            var next = session.Stories.Where(s => !s.Passed && s.Story.DependsOn?.All(passed.Contains) != false)
                .OrderBy(s => s.Story.Priority).FirstOrDefault();
            if (next == null)
                return Move(slot, session, LoopPhase.Failed, "No eligible story remains in the approved plan.");
            if (next.Attempts > session.Budget.MaxRetriesPerStory)
                return Move(slot, session, LoopPhase.Blocked, "Story retry limit reached.");
            session = session with
            {
                CurrentStoryId = next.Story.Id,
                Stories = session.Stories.Select(s => s == next ? s with { Attempts = s.Attempts + 1 } : s).ToArray()
            };
        }

        // Persist the attempt before dispatch. After interruption, check the workspace before repeating work.
        session = session with { Iterations = session.Iterations + 1, LastOutput = null, PendingVerification = true };
        return Move(slot, session, LoopPhase.Working, runner: runner.Id, countTime: true);
    }

    private LoopSession Charge(Slot slot, long tokens, int toolCalls)
    {
        if (tokens < 0 || toolCalls < 0) throw new InvalidDataException("Negative loop usage.");
        var session = Elapsed(slot, _clock.GetUtcNow());
        return session with
        {
            TokensUsed = checked(session.TokensUsed + tokens),
            ToolCalls = checked(session.ToolCalls + toolCalls)
        };
    }

    private Slot RecordWork(Slot slot, RunnerLease runner, WorkerResult result)
    {
        if (slot.Runner != runner.Id || slot.Session.Phase != LoopPhase.Working)
            return Released(slot, runner);
        var session = Charge(slot, result.Tokens, result.ToolCalls);
        return Move(slot, session with { LastOutput = Clip(result.Output, 32000) }, LoopPhase.Ready,
            "Work submitted for verification.", runner.Id);
    }

    private Slot RecordReview(Slot slot, RunnerLease runner, VerifierResult review)
    {
        if (slot.Runner != runner.Id || slot.Session.Phase != LoopPhase.Verifying)
            return Released(slot, runner);
        var session = Charge(slot, review.Tokens, review.ToolCalls);
        var budget = session.Budget;
        if ((budget.MaxTokens > 0 && session.TokensUsed > budget.MaxTokens) ||
            (budget.MaxToolCalls > 0 && session.ToolCalls > budget.MaxToolCalls) ||
            (budget.Timeout != null && session.Elapsed > budget.Timeout))
            return Move(slot, session, LoopPhase.BudgetExhausted, Exhaustion(session));
        if (!Enum.IsDefined(review.Verdict) || string.IsNullOrWhiteSpace(review.Feedback))
            return Move(slot, session, LoopPhase.Paused, "A verdict with supporting evidence is required.");

        var feedback = Clip(review.Feedback.Trim(), 4000);
        int blocks = review.Verdict != LoopVerdict.Blocked ? 0 :
            session.LastVerdict == LoopVerdict.Blocked && session.Feedback == feedback ? session.ConsecutiveBlocks + 1 : 1;
        bool passed = review.Verdict == LoopVerdict.Passed;
        session = session with
        {
            PendingVerification = false,
            Feedback = feedback,
            LastVerdict = review.Verdict,
            ConsecutiveBlocks = blocks,
            Stories = session.Stories.Select(s => s.Story.Id == session.CurrentStoryId
                ? s with { Passed = passed, Feedback = feedback } : s).ToArray()
        };

        if (passed && session.Stories.All(s => s.Passed))
            return Move(slot, session, LoopPhase.Completed, feedback);
        if (review.Verdict == LoopVerdict.Failed)
            return Move(slot, session, LoopPhase.Failed, feedback);
        if (session.Mode == LoopMode.Goal && blocks >= 3)
            return Move(slot, session, LoopPhase.Blocked, feedback);
        if (session.Mode == LoopMode.Mission && session.Stories.Any(s => !s.Passed && s.Attempts > budget.MaxRetriesPerStory))
            return Move(slot, session, LoopPhase.Blocked, "Story retry limit reached.");
        if (Exhaustion(session) is { } reason)
            return Move(slot, session, LoopPhase.BudgetExhausted, reason);
        return Move(slot, session, LoopPhase.Ready, feedback, runner.Id);
    }
}
