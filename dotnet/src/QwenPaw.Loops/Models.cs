namespace QwenPaw.Loops;

public enum LoopMode { Goal, Mission }
public enum LoopPhase
{
    Planning, AwaitingConfirmation, Ready, Working, Verifying, Paused, Blocked,
    BudgetExhausted, Completed, Cancelled, Failed
}

public enum LoopVerdict { Passed, NeedsRevision, Blocked, Failed }

public sealed record LoopBudget(int MaxIterations = 20, long MaxTokens = 0, int MaxToolCalls = 0,
    TimeSpan? Timeout = null, int MaxRetriesPerStory = 3);

public sealed record LoopAllowance(int Iterations, long? Tokens, int? ToolCalls, TimeSpan? Time);

public sealed record MissionStory(string Id, string Title, string[] AcceptanceCriteria, string? Description = null,
    string[]? DependsOn = null, int Priority = 1);

public sealed record StoryProgress(MissionStory Story, int Attempts = 0, bool Passed = false, string? Feedback = null);

public sealed record MissionPlan(IReadOnlyList<MissionStory> Stories, long Tokens = 0, int ToolCalls = 0);

public sealed record PlannerInput(string ChatId, string AgentId, string LoopId, string ContextId, string Objective,
    LoopAllowance Remaining);

public sealed record WorkerInput(string ChatId, string AgentId, string LoopId, string ContextId, LoopMode Mode,
    string Objective, MissionStory? Story, int Iteration, int Attempt, LoopAllowance Remaining, string? Feedback);

public sealed record VerifierInput(string ChatId, string AgentId, string LoopId, string ContextId, LoopMode Mode,
    string Objective, MissionStory? Story, int Iteration, int Attempt, LoopAllowance Remaining,
    string? Candidate, string? VerificationInstructions);

public sealed record WorkerResult(string Output, long Tokens = 0, int ToolCalls = 0);

public sealed record VerifierResult(LoopVerdict Verdict, string Feedback, long Tokens = 0, int ToolCalls = 0);

public delegate Task<MissionPlan> MissionPlanner(PlannerInput input, CancellationToken token);
public delegate Task<WorkerResult> LoopWorker(WorkerInput input, CancellationToken token);
public delegate Task<VerifierResult> LoopVerifier(VerifierInput input, CancellationToken token);

public sealed record LoopEvent(DateTimeOffset At, LoopPhase Phase, int Iteration, string? StoryId,
    string? Detail, long TokensUsed, int ToolCalls);

public sealed record LoopSession(string Id, string ChatId, string AgentId, LoopMode Mode, string Objective,
    LoopBudget Budget, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public LoopPhase Phase { get; init; }
    public long Revision { get; init; }
    public int Iterations { get; init; }
    public long TokensUsed { get; init; }
    public int ToolCalls { get; init; }
    public TimeSpan Elapsed { get; init; }
    public string? VerificationInstructions { get; init; }
    public StoryProgress[] Stories { get; init; } = [];
    public string? CurrentStoryId { get; init; }
    public bool PendingVerification { get; init; }
    public string? LastOutput { get; init; }
    public string? Feedback { get; init; }
    public string? Reason { get; init; }
    public LoopVerdict? LastVerdict { get; init; }
    public int ConsecutiveBlocks { get; init; }
    public LoopEvent[] Events { get; init; } = [];

    public bool IsTerminal => Phase is LoopPhase.Completed or LoopPhase.Failed or LoopPhase.Cancelled;
    public int PassedStories => Stories.Count(s => s.Passed);
    public LoopAllowance Remaining => new(
        Math.Max(0, Budget.MaxIterations - Iterations),
        Budget.MaxTokens <= 0 ? null : Math.Max(0, Budget.MaxTokens - TokensUsed),
        Budget.MaxToolCalls <= 0 ? null : Math.Max(0, Budget.MaxToolCalls - ToolCalls),
        Budget.Timeout is { } limit ? (limit > Elapsed ? limit - Elapsed : TimeSpan.Zero) : null);
}
