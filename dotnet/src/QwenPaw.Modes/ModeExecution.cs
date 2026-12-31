namespace QwenPaw.Modes;

public sealed partial class ModeService
{
    private sealed class HostFailure : Exception;

    /// <summary>Drive a ready workflow for at most maxSteps host steps. An integration check does not spend a step.</summary>
    public async Task<ModeSession> RunAsync(string chatId, string id, ModeHost host, CancellationToken ct = default,
        int maxSteps = 60)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(host.Execute);
        if (maxSteps is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(maxSteps));
        ct.ThrowIfCancellationRequested();
        using var runner = new ModeRunner();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!Running.TryAdd(runner.Id, stop)) throw new InvalidOperationException("Duplicate workflow runner.");
        bool acquired = false;
        ModeSession? session = null;
        try
        {
            session = Change(chatId, id, slot =>
            {
                var s = slot.Session;
                if (slot.Runner != null || s.Status != ModeStatus.Ready)
                    throw new InvalidOperationException("Workflow is busy or requires an explicit resume.");
                ModeGuidance.Validate(s.Mode, s.Objective, s.Options);
                // Recheck a prior code integration after yielding ownership to another host or a later run.
                if (s.IntegrationTarget != null && s.Pending == null) s = s with { PendingIntegration = true };
                return new(s, runner.Id);
            });
            acquired = true;
            int steps = 0;
            while (session.Status == ModeStatus.Ready && (steps < maxSteps || session.PendingIntegration))
            {
                if (stop.IsCancellationRequested) break;
                bool reconcile = session.Pending != null;
                session = Reserve(chatId, id, runner.Id);
                if (session.Status != ModeStatus.Running) break;
                if (session.PendingIntegration)
                {
                    session = await CheckAsync(session, runner.Id, host, stop).ConfigureAwait(false);
                    continue;
                }

                steps++;
                var handler = reconcile ? host.Reconcile : host.Execute;
                if (handler == null) break;
                session = await DispatchAsync(session, runner.Id, reconcile, handler, stop).ConfigureAwait(false);
            }
        }
        catch (HostFailure) { /* Preserve the pending attempt. Never persist provider diagnostics or retry a mutation. */ }
        finally
        {
            Running.TryRemove(runner.Id, out _);
            if (acquired) session = Release(chatId, id, runner.Id, stop.IsCancellationRequested);
        }
        ct.ThrowIfCancellationRequested();
        return session ?? throw new InvalidOperationException("Workflow not acquired.");
    }

    private ModeSession Reserve(string chatId, string id, string runner) => Change(chatId, id, slot =>
    {
        var s = slot.Session;
        if (slot.Runner != runner) throw new InvalidOperationException("Workflow runner changed.");
        if (s.Status != ModeStatus.Ready) return slot;
        if (s.PendingIntegration)
        {
            if (s.Pending != null || s.LastAttempt == null) throw new InvalidDataException("Invalid integration gate.");
            return new(Stamp(s with { Status = ModeStatus.Running }, "Check code integration.", s.LastAttempt.Id), runner);
        }
        if (s.Pending is { } pending)
        {
            if (pending.Phase != s.Phase || pending.Number != s.Iterations)
                throw new InvalidDataException("Mismatched pending attempt.");
            return new(Stamp(s with { Status = ModeStatus.Running }, "Reconcile interrupted work.", pending.Id), runner);
        }

        var next = ModeRules.Charge(s);
        if (next.Status == ModeStatus.Exhausted) return new(Stamp(next, next.Reason ?? "Budget exhausted."), runner);
        if (next.Status != ModeStatus.Running || next.Iterations <= s.Iterations || next.Iterations > 60)
            throw new InvalidDataException("Invalid workflow charge.");
        var attempt = new ModeAttempt(Guid.NewGuid().ToString("N"), next.Phase, s.Revision, next.Iterations, [], []);
        return new(Stamp(next with { Pending = attempt }, "Attempt reserved.", attempt.Id), runner);
    });

    private ModeSession Release(string chatId, string id, string runner, bool cancelled) =>
        Change(chatId, id, slot =>
        {
            if (slot.Runner != runner) throw new InvalidOperationException("Workflow runner changed.");
            var s = slot.Session;
            if (s.Status == ModeStatus.Running || cancelled && s.Status == ModeStatus.Ready)
            {
                string reason = s.Pending != null ? "Reconcile the recorded attempt before dispatching more work." :
                    s.PendingIntegration ? "Independent integration confirmation is required." : "Execution paused.";
                s = Stamp(s with { Status = RestingStatus(s), Reason = reason }, reason, s.Pending?.Id);
            }
            return new(s);
        });

    // A different local host can pause or cancel through the journal. Keep the runner lease until the callback drains.
    private async Task<T> InvokeAsync<T>(ModeSession s, string runner, CancellationTokenSource stop,
        Func<CancellationToken, Task<T>> callback)
    {
        bool Current() => _journal.Access<bool>(s.ChatId, (_, slot) => (slot,
            slot?.Runner == runner && slot.Session.Id == s.Id && slot.Session.Status == ModeStatus.Running));
        if (stop.IsCancellationRequested || !Current()) throw new HostFailure();
        var operation = Task.Run(() => callback(stop.Token), stop.Token);
        try
        {
            while (!operation.IsCompleted && !stop.IsCancellationRequested)
            {
                if (await Task.WhenAny(operation, Task.Delay(200, stop.Token)).ConfigureAwait(false) == operation) break;
                if (!Current()) _ = stop.CancelAsync();
            }
        }
        catch
        {
            _ = stop.CancelAsync();
            await ((Task)operation).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }

        try
        {
            var result = await operation.ConfigureAwait(false);
            if (stop.IsCancellationRequested) throw new HostFailure();
            return result;
        }
        catch (Exception) { throw new HostFailure(); }
    }

    private async Task<ModeSession> DispatchAsync(ModeSession s, string runner, bool reconcile,
        ModeHandler handler, CancellationTokenSource stop)
    {
        var attemptId = s.Pending!.Id;
        var directive = reconcile
            ? new ModeDirective("Inspect the existing attempt and settle its children. Do not start new work.", [])
            : ModeGuidance.Build(s);
        var step = new ModeStep(s, directive, reconcile,
            (item, fork) => Record(s.ChatId, s.Id, runner, attemptId, item, fork));
        ModeReport report;
        try
        {
            report = await InvokeAsync(s, runner, stop, token => handler(step, token)).ConfigureAwait(false);
        }
        finally { step.Close(); }

        return Change(s.ChatId, s.Id, slot =>
        {
            var current = slot.Session;
            if (slot.Runner != runner || current.Pending is not { } pending || pending.Id != attemptId)
                throw new InvalidOperationException("Stale workflow result.");
            if (stop.IsCancellationRequested || current.Status != ModeStatus.Running) return slot;
            if (report == null || report.AttemptId != pending.Id ||
                !SameIds(pending.ChildIds, report.SettledChildIds ?? [])) throw new HostFailure();

            ModeSession next;
            try { next = ModeRules.Advance(current, report); }
            catch (InvalidDataException) { throw new HostFailure(); }
            next = next with
            {
                Pending = null, LastAttempt = pending, Attempts = [.. current.Attempts, pending],
                LastEvidence = report.Evidence
            };
            // Registered code forks always require the independent check, including nonstandard host phases.
            if (pending.ForkIds.Length != 0 && next.Status is ModeStatus.Ready or ModeStatus.Completed or ModeStatus.Paused)
                next = next with
                {
                    PendingIntegration = true,
                    Status = next.Status == ModeStatus.Paused ? ModeStatus.AwaitingIntegration : ModeStatus.Ready
                };
            return new(Stamp(next, report.Evidence, pending.Id, pending.Phase), runner);
        });
    }

    private async Task<ModeSession> CheckAsync(ModeSession s, string runner, ModeHost host, CancellationTokenSource stop)
    {
        if (host.CheckIntegration == null) throw new HostFailure();
        var ids = s.Attempts.SelectMany(a => a.ForkIds).Distinct(StringComparer.Ordinal).ToArray();
        string checkId = Guid.NewGuid().ToString("N");
        var input = new IntegrationInput(checkId, s, [.. ids]);
        var receipt = await InvokeAsync(s, runner, stop, token => host.CheckIntegration(input, token))
            .ConfigureAwait(false);
        if (receipt == null || receipt.CheckId != checkId || !receipt.Integrated ||
            string.IsNullOrWhiteSpace(receipt.Evidence) || receipt.Evidence.Length > 8192 ||
            receipt.VerifiedForkIds == null || !SameIds(ids, receipt.VerifiedForkIds))
            throw new HostFailure();
        if (ids.Length > 0)
        {
            if (host.ReadTarget == null || string.IsNullOrWhiteSpace(receipt.Target) || receipt.Target.Length > 256)
                throw new HostFailure();
            string target = await InvokeAsync(s, runner, stop, token => host.ReadTarget(s, token)).ConfigureAwait(false);
            if (target != receipt.Target) throw new HostFailure();
        }
        return Change(s.ChatId, s.Id, slot =>
        {
            var current = slot.Session;
            if (slot.Runner != runner || current.LastAttempt?.Id != s.LastAttempt!.Id || !current.PendingIntegration)
                throw new InvalidOperationException("Stale integration result.");
            if (current.Status != ModeStatus.Running || stop.IsCancellationRequested) return slot;
            var next = current with
            {
                PendingIntegration = false, IntegrationTarget = ids.Length == 0 ? null : receipt.Target,
                Status = current.Phase == ModePhase.Completed ? ModeStatus.Completed : ModeStatus.Ready,
                Reason = null
            };
            return new(Stamp(next, receipt.Evidence, current.LastAttempt.Id), runner);
        });
    }
}
