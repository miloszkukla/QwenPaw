using Xunit;

namespace QwenPaw.Loops.Tests;

public class GoalTests : LoopTestBase
{
    [Fact]
    public async Task GoalUsesIndependentVerificationAndCarriesSpecificFeedbackAcrossAttempts()
    {
        var goal = Service.CreateGoal(Id, "Show results", new(MaxIterations: 2, MaxTokens: 14, MaxToolCalls: 4));
        var workers = new List<WorkerInput>();
        var reviews = new List<VerifierInput>();
        var result = await Service.RunAsync(Id, goal.Id, (input, token) =>
        {
            workers.Add(input);
            return Work(input, token);
        }, (input, token) =>
        {
            reviews.Add(input);
            return input.Attempt == 1
                ? Task.FromResult(new VerifierResult(LoopVerdict.NeedsRevision, "Missing total", 2, 1))
                : Pass(input, token);
        }, Token);
        Assert.Equal(LoopPhase.Completed, result.Phase);
        Assert.True(result.IsTerminal);
        Assert.Equal(2, result.Iterations);
        Assert.Equal(4, result.ToolCalls);
        Assert.Equal(14, result.TokensUsed);
        Assert.Null(workers[0].Feedback);
        Assert.Equal("Missing total", workers[1].Feedback);
        Assert.Equal(7, workers[1].Remaining.Tokens);
        Assert.Equal(2, workers[1].Remaining.ToolCalls);
        Assert.Equal(4, workers.Select(w => w.ContextId).Concat(reviews.Select(v => v.ContextId)).Distinct().Count());
        Assert.All(reviews, r => Assert.Equal("Proposed result", r.Candidate));
        Assert.False(result.PendingVerification);
        Assert.Equal(LoopVerdict.Passed, result.LastVerdict);
        Assert.Equal(2, result.Events.Count(e => e.Phase == LoopPhase.Verifying));
        Assert.Equal(LoopPhase.Completed, Service.Status(Id, goal.Id)?.Phase);
        Assert.Throws<InvalidOperationException>(() => Service.Resume(Id, goal.Id));
        Assert.Equal(LoopPhase.Completed, Service.Cancel(Id, goal.Id).Phase);
    }

    [Fact]
    public async Task SameBlockerMustRepeatThreeTimesConsecutively()
    {
        var goal = Service.CreateGoal(Id, "Needs access");
        string[] blockers = ["Permission", "Identity", "Permission", "Permission", "Permission"];
        var result = await Service.RunAsync(Id, goal.Id, Work, (input, _) =>
            Task.FromResult(new VerifierResult(LoopVerdict.Blocked, blockers[input.Iteration - 1])), Token);
        Assert.Equal(LoopPhase.Blocked, result.Phase);
        Assert.Equal(3, result.ConsecutiveBlocks);
        Assert.Equal(5, result.Iterations);
        Assert.Equal(0, Service.Resume(Id, goal.Id).ConsecutiveBlocks);
        var done = await Service.RunAsync(Id, goal.Id, Work, Pass, Token);
        Assert.Equal(LoopPhase.Completed, done.Phase);
        Assert.Equal(6, done.Iterations);
    }

    [Fact]
    public async Task ExhaustedIterationBudgetRequiresExplicitExtension()
    {
        var goal = Service.CreateGoal(Id, "Retry", new(MaxIterations: 1));
        var exhausted = await Service.RunAsync(Id, goal.Id, Work, (_, _) =>
            Task.FromResult(new VerifierResult(LoopVerdict.NeedsRevision, "Partial")), Token);
        Assert.Equal(LoopPhase.BudgetExhausted, exhausted.Phase);
        Assert.Contains("Iteration", exhausted.Reason);
        Assert.Throws<InvalidOperationException>(() => Service.Resume(Id, goal.Id));
        Service.Resume(Id, goal.Id, new(MaxIterations: 2));
        var done = await Service.RunAsync(Id, goal.Id, Work, Pass, Token);
        Assert.Equal(LoopPhase.Completed, done.Phase);
        Assert.Equal(2, done.Iterations);
    }

    [Theory]
    [InlineData(5, 0, "Token")]
    [InlineData(0, 1, "Tool")]
    public async Task WorkerCanExhaustBudgetBeforeVerificationWithoutBeingReplayed(int tokens, int tools, string reason)
    {
        var goal = Service.CreateGoal(Id, "Only once", new(MaxIterations: 1, MaxTokens: tokens, MaxToolCalls: tools));
        var exhausted = await Service.RunAsync(Id, goal.Id, Work, (_, _) => throw new InvalidOperationException(), Token);
        Assert.Equal(LoopPhase.BudgetExhausted, exhausted.Phase);
        Assert.True(exhausted.PendingVerification);
        Assert.Contains(reason, exhausted.Reason);
        Assert.Throws<InvalidOperationException>(() => Service.Resume(Id, goal.Id));
        Service.Resume(Id, goal.Id, new(MaxIterations: 1, MaxTokens: 7, MaxToolCalls: 2));
        var done = await Service.RunAsync(Id, goal.Id, (_, _) => throw new InvalidOperationException(), Pass, Token);
        Assert.Equal(LoopPhase.Completed, done.Phase);
        Assert.Equal(7, done.TokensUsed);
        Assert.Equal(2, done.ToolCalls);
        Assert.Equal(1, done.Iterations);
    }

    [Fact]
    public async Task VerifierOverrunCannotBypassTheBudget()
    {
        var goal = Service.CreateGoal(Id, "Review", new(MaxTokens: 6));
        var result = await Service.RunAsync(Id, goal.Id, Work, Pass, Token);
        Assert.Equal(LoopPhase.BudgetExhausted, result.Phase);
        Assert.Equal(7, result.TokensUsed);
        Assert.True(result.PendingVerification);
        Assert.Null(result.LastVerdict);
    }

    [Fact]
    public async Task UnsupportedVerdictCannotMarkWorkComplete()
    {
        var goal = Service.CreateGoal(Id, "Show evidence");
        var result = await Service.RunAsync(Id, goal.Id, Work, (_, _) =>
            Task.FromResult(new VerifierResult(LoopVerdict.Passed, " ", 3)), Token);
        Assert.Equal(LoopPhase.Paused, result.Phase);
        Assert.True(result.PendingVerification);
        Assert.Equal(8, result.TokensUsed);
        Service.Resume(Id, goal.Id);
        var failed = await Service.RunAsync(Id, goal.Id, Work, (_, _) =>
            Task.FromResult(new VerifierResult(LoopVerdict.Failed, "Evidence contradicted the goal.")), Token);
        Assert.Equal(LoopPhase.Failed, failed.Phase);
        Assert.Equal(1, failed.Iterations);
        Assert.True(failed.IsTerminal);
    }

    [Fact]
    public void LimitsValidateBeforeSavingAnyState()
    {
        Assert.Throws<ArgumentException>(() => Service.CreateGoal(Id, " "));
        Assert.Throws<ArgumentOutOfRangeException>(() => Service.CreateGoal(Id, "Retry", new(MaxIterations: 501)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Service.CreateGoal(Id, "Retry", new(MaxTokens: -2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Service.CreateGoal(Id, "Retry", new(Timeout: TimeSpan.Zero)));
        Assert.Empty(Service.List(Id));
        Assert.Null(Service.CreateGoal(Id, "Retry", new(MaxTokens: -1)).Remaining.Tokens);
    }
}
