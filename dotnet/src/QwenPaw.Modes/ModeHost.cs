namespace QwenPaw.Modes;

/// <summary>One charged attempt. Reconciliation inspects this same attempt without starting new workers.</summary>
public sealed class ModeStep
{
    private readonly Lock _gate = new();
    private Action<string, bool>? _record;

    internal ModeStep(ModeSession session, ModeDirective directive, bool reconcile, Action<string, bool> record)
    {
        Session = session;
        Directive = directive;
        IsReconciliation = reconcile;
        _record = record;
    }

    public ModeSession Session { get; }
    public ModeAttempt Attempt => Session.Pending!;
    public ModeDirective Directive { get; }
    public bool IsReconciliation { get; }

    /// <summary>Record each accepted task or run before waiting for its terminal outcome.</summary>
    public void RecordChild(string id) => Record(id, false);

    /// <summary>Record actual code fork identities. Conversation history forks are not code forks.</summary>
    public void RecordFork(string id) => Record(id, true);

    private void Record(string id, bool fork)
    {
        lock (_gate)
        {
            if (_record == null) throw new InvalidOperationException("The callback has finished.");
            _record(id, fork);
        }
    }

    internal void Close()
    {
        lock (_gate) _record = null;
    }
}

public sealed record IntegrationInput(string CheckId, ModeSession Session, string[] ForkIds);

/// <summary>Attest all scoped code forks against a concrete target, or explicitly attest that none exist.</summary>
public sealed record IntegrationResult(string CheckId, bool Integrated, string Evidence, string[] VerifiedForkIds,
    string? Target = null);

public delegate Task<ModeReport> ModeHandler(ModeStep step, CancellationToken token);
public delegate Task<IntegrationResult> IntegrationHandler(IntegrationInput input, CancellationToken token);
public delegate Task<string> TargetReader(ModeSession session, CancellationToken token);

/// <summary>All operations that touch a model, tool, team or workspace are host responsibilities.</summary>
public sealed record ModeHost(ModeHandler Execute, IntegrationHandler? CheckIntegration = null,
    ModeHandler? Reconcile = null, TargetReader? ReadTarget = null);
