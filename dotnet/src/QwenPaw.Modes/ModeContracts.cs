using QwenPaw.Loops;

namespace QwenPaw.Modes;

public enum WorkflowMode { Autopilot, Ralph, UltraQA, Ultrawork, Team }

public enum ModePhase
{
    Expansion, Planning, Execution, Qa, Validation, Cleanup, Prd, Story, Review, Check, Diagnose,
    Fix, Working, Plan, Exec, Verify, Completed
}

public enum ModeStatus
{
    Ready, Running, Paused, AwaitingIntegration, NeedsReconciliation, Completed, Cancelled, Failed, Exhausted
}

public enum ModeVerdict { Passed, Retry, Blocked, Failed }

public sealed record ModeOptions(bool SkipQa = false, bool SkipValidation = false,
    bool NoDeslop = false, string Critic = "architect", string QaGoal = "tests", string? CustomCommand = null,
    bool Interactive = false, int AgentCount = 3, string AgentRole = "executor");

public sealed record ModeRole(string Name, string Instructions, string[]? AllowedTools, bool InheritSkills);
public sealed record ModeDirective(string Instructions, ModeRole[] Roles, bool Parallel = false);

public sealed record ModeAttempt(string Id, ModePhase Phase, long InputRevision, int Number,
    string[] ChildIds, string[] ForkIds);

public sealed record ModeEvent(DateTimeOffset At, ModePhase Phase, ModeStatus Status, int Iteration,
    string? AttemptId, string Detail);

public sealed record ModeSession(string Id, string ChatId, string AgentId, WorkflowMode Mode,
    string Objective, ModeOptions Options, ModePhase Phase)
{
    public ModeStatus Status { get; init; } = ModeStatus.Ready;
    public long Revision { get; init; }
    public int Iterations { get; init; }
    public int PhaseAttempts { get; init; }
    public int ValidationRounds { get; init; }
    public int FixAttempts { get; init; }
    public int QaCycles { get; init; }
    public string? LastFailure { get; init; }
    public int SameFailures { get; init; }
    public string? StoryId { get; init; }
    public StoryProgress[] Stories { get; init; } = [];
    public bool PendingIntegration { get; init; }
    public ModeAttempt? Pending { get; init; }
    public ModeAttempt? LastAttempt { get; init; }
    public ModeAttempt[] Attempts { get; init; } = [];
    public string? IntegrationTarget { get; init; }
    public string? LastEvidence { get; init; }
    public string? Reason { get; init; }
    public ModeEvent[] Events { get; init; } = [];
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public bool IsTerminal => Status is ModeStatus.Completed or ModeStatus.Cancelled or ModeStatus.Failed
        or ModeStatus.Exhausted;
}

/// <summary>Trusted host assessment of one attempt. Evidence is descriptive and never selects a phase.</summary>
public sealed record ModeReport(string AttemptId, ModeVerdict Verdict, string Evidence, string? StoryId = null,
    MissionStory[]? Stories = null, string? FailureKey = null, string[]? SettledChildIds = null);
