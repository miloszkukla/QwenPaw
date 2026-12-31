namespace QwenPaw.Loops;

public sealed partial class LoopService
{
    public async Task<LoopSession> PlanMissionAsync(string chatId, string objective, MissionPlanner planner,
        string? verificationInstructions = null, LoopBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(planner);
        cancellationToken.ThrowIfCancellationRequested();
        using var runner = new RunnerLease();
        var slot = Register(chatId, objective, LoopMode.Mission, budget, [], verificationInstructions, runner.Id);
        var session = slot.Session;
        var input = new PlannerInput(chatId, session.AgentId, session.Id, NewContext(), session.Objective, session.Remaining);
        try
        {
            var plan = await InvokeAsync(slot, runner, token => planner(input, token), cancellationToken).ConfigureAwait(false);
            var stories = ValidateStories(plan.Stories);
            return Edit(chatId, session.Id, current =>
            {
                if (current.Session.Phase != LoopPhase.Planning || current.Runner != runner.Id)
                    return Released(current, runner);
                var charged = Charge(current, plan.Tokens, plan.ToolCalls);
                return Move(current, charged with { Stories = stories }, LoopPhase.AwaitingConfirmation, "Review the proposed stories.");
            }).Session;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var result = Suspend(slot, runner, ex is LoopTimeoutException);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
    }

    /// <summary>Execute a confirmed loop. The host chooses the isolated callbacks and owns all permissions.</summary>
    public async Task<LoopSession> RunAsync(string chatId, string loopId, LoopWorker worker, LoopVerifier verifier,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(verifier);
        cancellationToken.ThrowIfCancellationRequested();
        using var runner = new RunnerLease();
        var slot = Access(chatId, (chat, entries) =>
        {
            int index = Find(entries, loopId);
            var current = entries[index];
            if (chat.Archived || current.Runner != null || current.Session.Phase != LoopPhase.Ready)
                throw new InvalidOperationException("The selected loop is not ready to run.");
            return entries[index] = current with { Runner = runner.Id };
        });

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                slot = Advance(chatId, loopId, runner);
                if (slot.Runner != runner.Id) return slot.Session;
                var session = slot.Session;
                var progress = session.Stories.FirstOrDefault(s => s.Story.Id == session.CurrentStoryId);
                var story = Isolate(progress?.Story);
                var objective = story?.Title ?? session.Objective;
                var attempt = progress?.Attempts ?? session.Iterations;
                if (session.Phase == LoopPhase.Working)
                {
                    var input = new WorkerInput(chatId, session.AgentId, loopId, NewContext(), session.Mode,
                        objective, story, session.Iterations, attempt, session.Remaining, progress == null ? session.Feedback : progress.Feedback);
                    var output = await InvokeAsync(slot, runner, token => worker(input, token), cancellationToken)
                        .ConfigureAwait(false);
                    slot = Edit(chatId, loopId, current => RecordWork(current, runner, output));
                }
                else
                {
                    // Mission verification starts from the approved story, never a worker's self-assessment.
                    var candidate = session.Mode == LoopMode.Goal ? session.LastOutput : null;
                    var input = new VerifierInput(chatId, session.AgentId, loopId, NewContext(), session.Mode,
                        objective, story, session.Iterations, attempt, session.Remaining, candidate, session.VerificationInstructions);
                    var review = await InvokeAsync(slot, runner, token => verifier(input, token), cancellationToken)
                        .ConfigureAwait(false);
                    slot = Edit(chatId, loopId, current => RecordReview(current, runner, review));
                }
                if (slot.Runner != runner.Id) return slot.Session;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var result = Suspend(slot, runner, ex is LoopTimeoutException);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
    }

    private Slot Advance(string chatId, string loopId, RunnerLease runner) => Access(chatId, (chat, entries) =>
    {
        int index = Find(entries, loopId);
        var slot = entries[index];
        return entries[index] = chat.Archived && slot.Runner == runner.Id && slot.Session.Phase == LoopPhase.Ready
            ? Move(slot, slot.Session, LoopPhase.Paused, "Paused because the chat was archived.")
            : BeginStep(slot, runner);
    });

    private static string NewContext() => Guid.NewGuid().ToString("N");

    private static MissionStory? Isolate(MissionStory? story) => story == null ? null :
        story with { AcceptanceCriteria = story.AcceptanceCriteria.ToArray(), DependsOn = null };

    private static Slot Released(Slot slot, RunnerLease runner) =>
        slot.Runner == runner.Id ? slot with { ActiveSince = null, Runner = null } : slot;

    private LoopSession Suspend(Slot stage, RunnerLease runner, bool timeout) =>
        Edit(stage.Session.ChatId, stage.Session.Id, slot =>
        {
            var session = slot.Session;
            if (slot.Runner != runner.Id || session.Phase is LoopPhase.Cancelled or LoopPhase.Paused)
                return Released(slot, runner);
            if (session.Phase == LoopPhase.Planning)
                return Move(slot, session, LoopPhase.Failed, "Planning was interrupted before a plan was saved.");
            if (timeout || Elapsed(slot, _clock.GetUtcNow()).Remaining.Time == TimeSpan.Zero)
            {
                var expired = Move(slot, session, LoopPhase.BudgetExhausted, "Time budget exhausted.");
                return session.Budget.Timeout is { } limit && expired.Session.Elapsed < limit
                    ? expired with { Session = expired.Session with { Elapsed = limit } } : expired;
            }
            return Move(slot, session, LoopPhase.Paused, session.PendingVerification
                ? "Execution interrupted. Resume to verify pending work." : "Execution paused.");
        }).Session;

    private sealed class LoopTimeoutException : TimeoutException { }

    private async Task<T> InvokeAsync<T>(Slot slot, RunnerLease runner, Func<CancellationToken, Task<T>> callback,
        CancellationToken external)
    {
        using var timeout = slot.Session.Remaining.Time is { } time
            ? new CancellationTokenSource(time, _clock) : null;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(
            external, runner.Token, timeout?.Token ?? CancellationToken.None);
        using var stopWatch = new CancellationTokenSource();
        var watch = WatchAsync(slot, runner, operation, stopWatch.Token);
        try
        {
            operation.Token.ThrowIfCancellationRequested();
            var value = await callback(operation.Token).ConfigureAwait(false);
            operation.Token.ThrowIfCancellationRequested();
            return value;
        }
        catch (OperationCanceledException) when (timeout?.IsCancellationRequested == true)
        {
            throw new LoopTimeoutException();
        }
        finally
        {
            await stopWatch.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }
    }

    private async Task WatchAsync(Slot slot, RunnerLease runner, CancellationTokenSource operation, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), stop).ConfigureAwait(false);
                var current = Access(slot.Session.ChatId, (chat, entries) =>
                {
                    var saved = entries[Find(entries, slot.Session.Id)];
                    return !chat.Archived && saved.Runner == runner.Id && saved.Session.Phase == slot.Session.Phase;
                });
                if (current) continue;
                await operation.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch
        {
            await operation.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }
}
