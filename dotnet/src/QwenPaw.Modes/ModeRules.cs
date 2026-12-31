using static QwenPaw.Modes.ModePhase;

namespace QwenPaw.Modes;

internal static partial class ModeRules
{
    internal static ModePhase Initial(WorkflowMode mode) => mode switch
    {
        WorkflowMode.Autopilot => Expansion,
        WorkflowMode.Ralph => Prd,
        WorkflowMode.UltraQA => Check,
        WorkflowMode.Team => Plan,
        WorkflowMode.Ultrawork => Working,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    // Charge before dispatch. Integration and reconciliation never consume a new attempt.
    internal static ModeSession Charge(ModeSession s)
    {
        Require(s, ModeStatus.Ready);
        if (Limit(s) is { } reason)
            return Exhaust(s, reason);

        var charged = s with
        {
            Status = ModeStatus.Running,
            Iterations = s.Iterations + 1,
            PhaseAttempts = s.PhaseAttempts + 1,
            Reason = null
        };
        return (s.Mode, s.Phase) switch
        {
            (WorkflowMode.Autopilot, Validation) => charged with { ValidationRounds = s.ValidationRounds + 1 },
            (WorkflowMode.Autopilot, Qa) or (WorkflowMode.UltraQA, Check) =>
                charged with { QaCycles = s.QaCycles + 1 },
            (WorkflowMode.Team, Fix) when s.PhaseAttempts == 0 => charged with { FixAttempts = s.FixAttempts + 1 },
            (WorkflowMode.Ralph, Story) => ChangeStory(charged, s.StoryId!, p => p with { Attempts = p.Attempts + 1 }),
            _ => charged
        };
    }

    internal static ModeSession Advance(ModeSession s, ModeReport report)
    {
        Require(s, ModeStatus.Running);
        RequireEvidence(s, report);
        s = s with { LastEvidence = report.Evidence, Reason = null };
        if (report.Verdict == ModeVerdict.Failed)
            return s with { Status = ModeStatus.Failed, Reason = report.Evidence };
        if (report.Verdict == ModeVerdict.Blocked)
            return s with { Status = ModeStatus.Paused, Reason = report.Evidence };

        bool retry = report.Verdict == ModeVerdict.Retry;
        return s.Mode switch
        {
            WorkflowMode.Autopilot => Move(s, retry ? s.Phase : s.Phase switch
            {
                Expansion => Planning,
                Planning => Execution,
                Execution when !s.Options.SkipQa => Qa,
                Execution or Qa when !s.Options.SkipValidation => Validation,
                Execution or Qa or Validation => Cleanup,
                Cleanup => Completed,
                _ => throw InvalidState()
            }),
            WorkflowMode.Ralph => Ralph(s, report, retry),
            WorkflowMode.UltraQA => UltraQa(s, report, retry),
            WorkflowMode.Team => Team(s, retry),
            WorkflowMode.Ultrawork => Move(s, retry ? Working : Completed),
            _ => throw InvalidState()
        };
    }

    private static ModeSession Team(ModeSession s, bool retry)
    {
        if (retry && s.Phase == Verify)
            return s.FixAttempts >= 3 ? Exhaust(s, "Team fix round limit reached.") : Move(s, Fix);
        return Move(s, retry ? s.Phase : s.Phase switch
        {
            Plan => Prd,
            Prd => Exec,
            Exec or Fix => Verify,
            Verify => Completed,
            _ => throw InvalidState()
        });
    }

    private static ModeSession UltraQa(ModeSession s, ModeReport report, bool retry)
    {
        if (s.Phase == Check)
        {
            if (!retry)
                return Move(s with { LastFailure = null, SameFailures = 0 }, Completed);

            s = s with
            {
                LastFailure = report.FailureKey,
                SameFailures = report.FailureKey == s.LastFailure ? s.SameFailures + 1 : 1
            };
            if (s.SameFailures >= 3) return Exhaust(s, "The same QA check failed three times in a row.");
            if (s.QaCycles >= 5) return Exhaust(s, "QA cycle limit reached.");
            return Move(s, Diagnose);
        }
        // Diagnostic and repair attempts do not break a streak of failed checks.
        return Move(s, retry ? s.Phase : s.Phase == Diagnose ? Fix : Check);
    }

    private static ModeSession Move(ModeSession s, ModePhase phase)
    {
        bool changed = phase != s.Phase;
        bool integrate = changed && (s.Mode, phase) switch
        {
            (WorkflowMode.Autopilot, Qa or Validation or Cleanup or Completed) => true,
            (WorkflowMode.Team, Verify or Fix or Completed) => true,
            (WorkflowMode.Ultrawork, Completed) => true,
            _ => false
        };
        var next = s with
        {
            Phase = phase,
            PhaseAttempts = changed ? 0 : s.PhaseAttempts,
            PendingIntegration = integrate,
            Status = phase == Completed && !integrate ? ModeStatus.Completed : ModeStatus.Ready
        };
        if (phase != Completed && !integrate && Limit(next) is { } reason)
            return Exhaust(next, reason);
        return next;
    }

    private static string? Limit(ModeSession s)
    {
        if (s.Iterations >= MaxIterations(s.Mode)) return "Workflow iteration limit reached.";
        return (s.Mode, s.Phase) switch
        {
            (WorkflowMode.Autopilot, _) when s.PhaseAttempts >= 10 => "Autopilot phase limit reached.",
            (WorkflowMode.Autopilot, Validation) when s.ValidationRounds >= 3 => "Validation round limit reached.",
            (WorkflowMode.Autopilot, Qa) or (WorkflowMode.UltraQA, Check) when s.QaCycles >= 5 =>
                "QA cycle limit reached.",
            (WorkflowMode.UltraQA, _) when s.SameFailures >= 3 => "Repeated QA failure limit reached.",
            (WorkflowMode.Team, Fix) when s.PhaseAttempts == 0 && s.FixAttempts >= 3 =>
                "Team fix round limit reached.",
            _ => null
        };
    }

    private static int MaxIterations(WorkflowMode mode) => mode switch
    {
        WorkflowMode.Autopilot => 60,
        WorkflowMode.Ralph => 20,
        WorkflowMode.UltraQA => 5 * 3, // Check, diagnose and repair. Retries also spend this total.
        WorkflowMode.Team or WorkflowMode.Ultrawork => 30,
        _ => throw InvalidState()
    };

    private static ModeSession Exhaust(ModeSession s, string reason) =>
        s with { Status = ModeStatus.Exhausted, Reason = reason };

    private static void Require(ModeSession s, ModeStatus expected)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.Status != expected || s.PendingIntegration || expected == ModeStatus.Ready && s.Pending != null ||
            s.Options == null || s.Iterations < 0 || s.PhaseAttempts < 0 || s.PhaseAttempts > s.Iterations ||
            expected == ModeStatus.Running && (s.PhaseAttempts == 0 || s.Iterations > MaxIterations(s.Mode)))
            throw InvalidState();

        bool valid = s.Mode switch
        {
            WorkflowMode.Autopilot => s.Phase is Expansion or Planning or Execution or Cleanup ||
                s.Phase == Qa && !s.Options.SkipQa || s.Phase == Validation && !s.Options.SkipValidation,
            WorkflowMode.Ralph => ValidRalphPhase(s),
            WorkflowMode.UltraQA => s.SameFailures <= s.QaCycles && (s.SameFailures == 0) == (s.LastFailure == null) &&
                (s.Phase == Check || s.Phase is Diagnose or Fix && s.SameFailures > 0),
            WorkflowMode.Team => s.Phase is Plan or Prd or Exec or Verify ||
                s.Phase == Fix && (s.PhaseAttempts == 0 || s.FixAttempts > 0),
            WorkflowMode.Ultrawork => s.Phase == Working,
            _ => false
        };
        if (!valid || s.ValidationRounds < 0 || s.FixAttempts < 0 || s.QaCycles < 0 || s.SameFailures < 0)
            throw InvalidState();
        if (expected == ModeStatus.Running && (s.Mode, s.Phase) switch
        {
            (WorkflowMode.Autopilot, _) when s.PhaseAttempts > 10 => true,
            (WorkflowMode.Autopilot, Validation) => s.ValidationRounds is < 1 or > 3,
            (WorkflowMode.UltraQA, _) when s.SameFailures >= 3 => true,
            (WorkflowMode.Autopilot, Qa) or (WorkflowMode.UltraQA, _) => s.QaCycles is < 1 or > 5,
            (WorkflowMode.Team, Fix) => s.FixAttempts is < 1 or > 3,
            _ => false
        })
            throw InvalidState();
    }

    private static InvalidOperationException InvalidState() => new("Invalid workflow phase or dispatch state.");

    private static void RequireEvidence(ModeSession s, ModeReport report)
    {
        if (report == null || !Enum.IsDefined(report.Verdict) || !Text(report.Evidence, 8192))
            throw new InvalidDataException("A valid verdict and supporting evidence are required.");

        bool ralph = s.Mode == WorkflowMode.Ralph;
        bool plan = ralph && s.Phase == Prd && report.Verdict == ModeVerdict.Passed;
        if (plan != (report.Stories != null))
            throw new InvalidDataException("Supply stories only for a passing Ralph plan.");

        bool reopen = ralph && s.Phase == Review && report.Verdict == ModeVerdict.Retry;
        if (reopen ? !s.Stories.Any(p => p.Passed && p.Story.Id == report.StoryId) :
            report.StoryId != (ralph && s.Phase is Story or Verify ? s.StoryId : null))
            throw new InvalidDataException("The report does not identify the expected story.");

        bool failedCheck = s.Mode == WorkflowMode.UltraQA && s.Phase == Check && report.Verdict == ModeVerdict.Retry;
        if (failedCheck != (report.FailureKey != null) || report.FailureKey is { } key &&
            (!Text(key, 256) || key.Any(char.IsControl) || key.Trim() != key))
            throw new InvalidDataException("Only a failed UltraQA check requires a stable failure key.");
    }

    private static bool Text(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max &&
        !value.Any(c => char.IsControl(c) && c is not ('\t' or '\n' or '\r'));
}
