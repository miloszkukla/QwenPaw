using QwenPaw.Loops;
using static QwenPaw.Modes.ModePhase;
using static QwenPaw.Modes.ModeVerdict;

namespace QwenPaw.Modes.Tests;

public sealed class ModeRulesTests
{
    private static ModeSession Start(WorkflowMode mode, ModeOptions? options = null) =>
        new("id", "chat", "agent", mode, "Implement the objective", options ?? new(), ModeRules.Initial(mode));

    private static ModeSession Step(ModeSession s, ModeVerdict verdict = Passed,
        string? failure = null, string? story = null, MissionStory[]? plan = null)
    {
        var running = ModeRules.Charge(s);
        Assert.Equal(ModeStatus.Running, running.Status);
        Assert.Equal(s.Iterations + 1, running.Iterations);
        Assert.Equal(s.PhaseAttempts + 1, running.PhaseAttempts);
        return ModeRules.Advance(running, new("attempt", verdict, "evidence", story ?? s.StoryId, plan, failure));
    }

    private static ModeSession Integrated(ModeSession s, ModePhase phase)
    {
        Assert.Equal(phase, s.Phase);
        Assert.True(s.PendingIntegration);
        Assert.Equal(ModeStatus.Ready, s.Status);
        Assert.Throws<InvalidOperationException>(() => ModeRules.Charge(s));
        return s with
        {
            PendingIntegration = false,
            Status = phase == Completed ? ModeStatus.Completed : ModeStatus.Ready
        };
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AutopilotSkipsOnlyRequestedPhasesAndChecksEveryPostWorkerBoundary(bool skipQa, bool skipValidation)
    {
        var s = Start(WorkflowMode.Autopilot, new(SkipQa: skipQa, SkipValidation: skipValidation));
        Assert.Equal(Expansion, s.Phase);
        s = Step(s);
        Assert.Equal(Planning, s.Phase);
        s = Step(s);
        Assert.Equal(Execution, s.Phase);
        if (!skipQa) s = Integrated(Step(s), Qa);
        if (!skipValidation) s = Integrated(Step(s), Validation);
        s = Integrated(Step(s), Cleanup);
        var done = Integrated(Step(s), Completed);
        Assert.Equal(skipQa ? 0 : 1, done.QaCycles);
        Assert.Equal(skipValidation ? 0 : 1, done.ValidationRounds);
        Assert.Equal(4 + done.QaCycles + done.ValidationRounds, done.Iterations);
        Assert.True(done.IsTerminal);
    }

    [Theory]
    [InlineData(Expansion, 10, Planning)]
    [InlineData(Qa, 5, Validation)]
    [InlineData(Validation, 3, Cleanup)]
    public void LastAutopilotAttemptMaySucceedButCannotDispatchAgain(ModePhase phase, int maximum, ModePhase next)
    {
        var s = Start(WorkflowMode.Autopilot) with { Phase = phase };
        for (int i = 1; i < maximum; i++)
            s = Step(s, Retry);
        var last = ModeRules.Charge(s);
        Assert.Equal(maximum, last.PhaseAttempts);
        var success = ModeRules.Advance(last, new("a", Passed, "approved"));
        Assert.Equal(next, success.Phase);
        Assert.Equal(0, success.PhaseAttempts);

        var exhausted = ModeRules.Advance(last, new("b", Retry, "more work"));
        Assert.Equal(ModeStatus.Exhausted, exhausted.Status);
        Assert.Equal(maximum, exhausted.Iterations);
        var resumed = ModeRules.Charge(last with { Status = ModeStatus.Ready });
        Assert.Equal(ModeStatus.Exhausted, resumed.Status);
        Assert.Equal(maximum, resumed.Iterations);
    }

    [Fact]
    public void RalphSnapshotsItsPlanAndChoosesEligibleStoriesInStablePriorityOrder()
    {
        var stories = new MissionStory[]
        {
            new("later", "Later", ["criterion"], Priority: 3),
            new("depends", "Depends", ["criterion"], DependsOn: ["first"], Priority: 1),
            new("first", "First", ["original"], Priority: 2),
            new("second", "Second", ["criterion"], Priority: 2)
        };
        var s = Step(Start(WorkflowMode.Ralph), plan: stories);
        stories[2].AcceptanceCriteria[0] = "changed";
        stories[1].DependsOn![0] = "changed";
        Assert.Equal("original", s.Stories[2].Story.AcceptanceCriteria[0]);
        Assert.Equal("first", s.Stories[1].Story.DependsOn![0]);
        foreach (var id in new[] { "first", "depends", "second", "later" })
        {
            Assert.Equal(Story, s.Phase);
            Assert.Equal(id, s.StoryId);
            var unstarted = s;
            s = Step(s);
            Assert.Equal(Verify, s.Phase);
            Assert.Equal(id, s.StoryId);
            Assert.False(s.Stories.Single(x => x.Story.Id == id).Passed);
            Assert.Equal(0, unstarted.Stories.Single(x => x.Story.Id == id).Attempts);
            s = Step(s);
            Assert.True(s.Stories.Single(x => x.Story.Id == id).Passed);
        }
        Assert.Equal(Review, s.Phase);
        Assert.Null(s.StoryId);
        Assert.False(s.IsTerminal);
        s = Step(s);
        Assert.Equal(Cleanup, s.Phase);
        Assert.Equal(ModeStatus.Completed, Step(s).Status);
    }

    private static MissionStory Example => new("story", "Example", ["A concrete criterion"]);

    [Fact]
    public void RalphRequiresVerificationAndReviewCanReopenOnlyAnIdentifiedStory()
    {
        var s = Step(Start(WorkflowMode.Ralph, new(NoDeslop: true)), plan: [Example]);
        var running = ModeRules.Charge(s);
        Assert.Throws<InvalidDataException>(() => ModeRules.Advance(running, new("a", Passed, "done")));
        Assert.Throws<InvalidDataException>(() => ModeRules.Advance(running, new("a", Passed, "done", "other")));
        s = Step(Step(s), Retry);
        Assert.Equal(Story, s.Phase);
        Assert.False(Assert.Single(s.Stories).Passed);
        s = Step(Step(s));
        Assert.Equal(Review, s.Phase);
        Assert.Throws<InvalidDataException>(() => Step(s, Retry));
        Assert.Throws<InvalidDataException>(() => Step(s, Retry, story: "other"));
        var reopened = Step(s, Retry, story: Example.Id);
        Assert.Equal(Story, reopened.Phase);
        Assert.False(Assert.Single(reopened.Stories).Passed);
        Assert.True(Assert.Single(s.Stories).Passed);
        var complete = Step(Step(Step(reopened)));
        Assert.Equal(ModeStatus.Completed, complete.Status);
        Assert.Equal(3, Assert.Single(complete.Stories).Attempts);
        Assert.False(complete.PendingIntegration);
    }

    [Fact]
    public void RalphRejectsInvalidPlansBeforeExecutingAnyStory()
    {
        var plans = new MissionStory[][]
        {
            [], [null!], [Example, Example], [Example with { Priority = 0 }],
            [Example with { Id = "ambiguous id" }], [Example with { Title = " " }],
            [Example with { AcceptanceCriteria = [] }], [Example with { AcceptanceCriteria = [" "] }],
            [Example with { DependsOn = ["missing"] }],
            [Example with { DependsOn = ["second"] }, Example with { Id = "second", DependsOn = ["story"] }],
            [Example, Example with { Id = "second", DependsOn = ["story", "story"] }],
            Enumerable.Range(1, 101).Select(i => Example with { Id = $"story{i}" }).ToArray()
        };
        var s = Start(WorkflowMode.Ralph);
        Assert.Throws<InvalidDataException>(() => Step(s));
        foreach (var plan in plans)
            Assert.Throws<InvalidDataException>(() => Step(s, plan: plan));
        Assert.Throws<InvalidDataException>(() => Step(s, Retry, plan: [Example]));
        Assert.Empty(s.Stories);
    }

    private static ModeSession QaCycle(ModeSession s, string key)
    {
        Assert.Equal(Check, s.Phase);
        s = Step(s, Retry, key);
        Assert.Equal(Diagnose, s.Phase);
        s = Step(s);
        Assert.Equal(Fix, s.Phase);
        return Step(s);
    }

    [Fact]
    public void UltraQaCountsConsecutiveChecksAndStopsBeforeAnotherRepair()
    {
        var s = QaCycle(Start(WorkflowMode.UltraQA), "failure");
        Assert.Equal(1, s.QaCycles);
        s = QaCycle(s, "failure");
        Assert.Equal(2, s.SameFailures);
        var stopped = Step(s, Retry, "failure");
        Assert.Equal(ModeStatus.Exhausted, stopped.Status);
        Assert.Equal(3, stopped.QaCycles);
        Assert.Equal(3, stopped.SameFailures);
        Assert.Equal(7, stopped.Iterations);
        var changed = Step(s, Retry, "different");
        Assert.Equal(1, changed.SameFailures);
        Assert.Equal("different", changed.LastFailure);
    }

    [Fact]
    public void UltraQaAllowsTheFifthCheckButNoSixthOrEndlessDiagnosis()
    {
        var s = Start(WorkflowMode.UltraQA);
        for (int i = 0; i < 4; i++)
            s = QaCycle(s, $"failure-{i}");
        var pass = Step(s);
        Assert.Equal(5, pass.QaCycles);
        Assert.Equal(ModeStatus.Completed, pass.Status);
        Assert.Equal(ModeStatus.Exhausted, Step(s, Retry, "last").Status);

        var diagnose = Step(Start(WorkflowMode.UltraQA), Retry, "failure");
        for (int i = 0; i < 14; i++)
            diagnose = Step(diagnose, Retry);
        Assert.Equal(ModeStatus.Exhausted, diagnose.Status);
        Assert.Equal(1, diagnose.QaCycles);
        Assert.Equal(15, diagnose.Iterations);
    }

    [Fact]
    public void TeamCountsFixRoundsOnEntryAndGatesFinalCompletion()
    {
        var s = Start(WorkflowMode.Team);
        Assert.Equal(Plan, s.Phase);
        s = Step(s);
        Assert.Equal(Prd, s.Phase);
        s = Step(s);
        Assert.Equal(Exec, s.Phase);
        s = Integrated(Step(s), Verify);
        for (int i = 1; i <= 3; i++)
        {
            s = Integrated(Step(s, Retry), Fix);
            Assert.Equal(i - 1, s.FixAttempts);
            s = Step(s, Retry);
            Assert.Equal(i, s.FixAttempts);
            Assert.Equal(Fix, s.Phase);
            s = Integrated(Step(s), Verify);
            Assert.Equal(i, s.FixAttempts);
        }
        var failed = Step(s, Retry);
        Assert.Equal(ModeStatus.Exhausted, failed.Status);
        Assert.Equal(3, failed.FixAttempts);
        Assert.True(Integrated(Step(s), Completed).IsTerminal);
    }

    [Fact]
    public void UltraworkMayCompleteOnTheFinalAttemptOnlyAfterIntegration()
    {
        var s = Start(WorkflowMode.Ultrawork);
        Assert.Equal(Working, s.Phase);
        for (int i = 0; i < 29; i++)
            s = Step(s, Retry);
        var complete = Integrated(Step(s), Completed);
        Assert.Equal(30, complete.Iterations);
        Assert.Equal(ModeStatus.Completed, complete.Status);
        Assert.Equal(ModeStatus.Exhausted, Step(s, Retry).Status);
    }

    [Theory]
    [InlineData(WorkflowMode.Autopilot, 60)]
    [InlineData(WorkflowMode.Ralph, 20)]
    [InlineData(WorkflowMode.UltraQA, 15)]
    [InlineData(WorkflowMode.Ultrawork, 30)]
    [InlineData(WorkflowMode.Team, 30)]
    public void ChargeNeverExceedsTheModeBudget(WorkflowMode mode, int limit)
    {
        var s = Start(mode) with { Iterations = limit };
        var stopped = ModeRules.Charge(s);
        Assert.Equal(ModeStatus.Exhausted, stopped.Status);
        Assert.Equal(limit, stopped.Iterations);
        Assert.NotNull(stopped.Reason);
        Assert.True(stopped.IsTerminal);
        Assert.Throws<InvalidOperationException>(() => ModeRules.Charge(stopped));
    }

    [Fact]
    public void BlockedAndFailedReportsKeepTheCurrentPhaseAndHostOwnedFields()
    {
        var s = Start(WorkflowMode.Team) with { Revision = 42, IntegrationTarget = "unchanged" };
        var pending = new ModeAttempt("a", Plan, s.Revision, 1, ["child"], ["fork"]);
        var running = ModeRules.Charge(s) with { Pending = pending };
        var paused = ModeRules.Advance(running, new("a", Blocked, "Needs input"));
        Assert.Equal(ModeStatus.Paused, paused.Status);
        Assert.Equal("Needs input", paused.Reason);
        Assert.Equal(Plan, paused.Phase);
        Assert.Same(pending, paused.Pending);
        Assert.Equal(42, paused.Revision);
        Assert.Equal("unchanged", paused.IntegrationTarget);
        var failed = ModeRules.Advance(running, new("a", Failed, "Check failed"));
        Assert.Equal(ModeStatus.Failed, failed.Status);
        Assert.Equal(1, failed.Iterations);
        Assert.Equal(Plan, failed.Phase);
        Assert.Equal("Check failed", failed.LastEvidence);
    }

    [Fact]
    public void InvalidEvidenceAndModelPhaseTextCannotMoveTheController()
    {
        var s = ModeRules.Charge(Start(WorkflowMode.Team));
        foreach (var report in new ModeReport[]
        {
            new("a", Passed, " "), new("a", Retry, new string('x', 8193)), new("a", (ModeVerdict)99, "report"),
            new("a", Passed, "report", Stories: [Example]), new("a", Blocked, "report", StoryId: "other"),
            new("a", Passed, "report", FailureKey: "bad")
        })
            Assert.Throws<InvalidDataException>(() => ModeRules.Advance(s, report));

        var next = ModeRules.Advance(s, new("a", Passed, """{"phase":"completed","forks_integrated":true}"""));
        Assert.Equal(Prd, next.Phase);
        Assert.Equal(ModeStatus.Ready, next.Status);
        var check = Start(WorkflowMode.UltraQA);
        foreach (string? key in new string?[] { null, " ", " padded", "two\nlines", new string('x', 257) })
            Assert.Throws<InvalidDataException>(() => Step(check, Retry, key));
    }

    [Fact]
    public void ChargesAndReportsRejectWrongPhaseOrStatus()
    {
        var s = Start(WorkflowMode.Ralph);
        Assert.Throws<ArgumentOutOfRangeException>(() => ModeRules.Initial((WorkflowMode)99));
        Assert.Throws<InvalidOperationException>(() => ModeRules.Advance(s, new("a", Passed, "premature")));
        Assert.Throws<InvalidOperationException>(() => ModeRules.Charge(ModeRules.Charge(s)));
        Assert.Throws<InvalidOperationException>(() => ModeRules.Charge(s with { Phase = Story }));
        Assert.Throws<InvalidOperationException>(() => ModeRules.Charge(s with { Phase = Review }));
        Assert.Throws<InvalidOperationException>(() => ModeRules.Charge(s with { Phase = Completed }));
        Assert.Throws<InvalidOperationException>(() => ModeRules.Charge(s with { Phase = Check }));
        Assert.Throws<InvalidOperationException>(() => ModeRules.Charge(
            s with { Pending = new ModeAttempt("pending", Prd, 1, 1, [], []) }));
        Assert.Throws<InvalidOperationException>(() => ModeRules.Charge(
            Start(WorkflowMode.UltraQA) with { Phase = Diagnose }));
        Assert.Throws<InvalidOperationException>(() => ModeRules.Charge(
            Start(WorkflowMode.Team) with { Phase = Fix, PhaseAttempts = 1, Iterations = 4 }));
        Assert.Throws<InvalidOperationException>(() => ModeRules.Charge(
            Start(WorkflowMode.Autopilot, new(SkipQa: true)) with { Phase = Qa }));
    }
}
