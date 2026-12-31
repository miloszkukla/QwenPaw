using QwenPaw.Core;
using QwenPaw.Storage;
using Xunit;

namespace QwenPaw.Loops.Tests;

public class LifecycleTests : LoopTestBase
{
    [Fact]
    public void SessionsBelongToAnImmutableChatAndOneRunnerAtATime()
    {
        var other = ChatSpec.Create("main", sessionId: Chat.SessionId, userId: "different", channel: "mail");
        Store.SaveChat(other);
        var goal = Service.CreateGoal(Id, "Private");
        Assert.Null(Service.Status(other.Id, goal.Id));
        Assert.Throws<KeyNotFoundException>(() => Service.Cancel(other.Id, goal.Id));
        Assert.Throws<InvalidOperationException>(() => Service.CreateGoal(Id, "Conflict"));
        Service.CreateGoal(other.Id, "Independent");
        var saved = Store.Setting("loops:" + Id);
        Store.DeleteChat(Id);
        var replacement = ChatSpec.Create("main", userId: "new") with { Id = Id };
        Store.SaveChat(replacement);
        Store.SetSetting("loops:" + Id, saved);
        Assert.Empty(Service.List(Id));
        Assert.Null(Service.Status(Id, goal.Id));
        var fresh = Service.CreateGoal(Id, "Fresh");
        Assert.Equal(fresh.Id, Assert.Single(Service.List(Id)).Id);
    }

    [Fact]
    public async Task SecondHostCanCancelAnActiveCallbackAndLateOutputIsDiscarded()
    {
        var goal = Service.CreateGoal(Id, "Cancel safely");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = Service.RunAsync(Id, goal.Id, async (_, token) =>
        {
            using var registration = token.Register(() => signalled.TrySetResult());
            started.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            return new WorkerResult("Late result");
        }, Pass, Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        using var store = new PawStore(Root);
        var second = new LoopService(store);
        Assert.Equal(LoopPhase.Working, second.Status(Id)?.Phase);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.RunAsync(Id, goal.Id, Work, Pass, Token));
        Assert.Equal(LoopPhase.Cancelled, second.Cancel(Id, goal.Id).Phase);
        await signalled.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Throws<InvalidOperationException>(() => second.CreateGoal(Id, "While draining"));
        release.SetResult();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(LoopPhase.Cancelled, result.Phase);
        Assert.Null(result.LastOutput);
        Assert.Throws<InvalidOperationException>(() => second.Resume(Id, goal.Id));
        var next = second.CreateGoal(Id, "Next");
        Assert.Equal([next.Id, goal.Id], Service.List(Id).Select(s => s.Id));
    }

    [Fact]
    public async Task PausedVerificationRetainsCandidateAndResumesWithoutFurtherWork()
    {
        var goal = Service.CreateGoal(Id, "Review once");
        var reviewing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = Service.RunAsync(Id, goal.Id, Work, async (_, token) =>
        {
            reviewing.SetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return new VerifierResult(LoopVerdict.Failed, "Late failure");
        }, Token);
        await reviewing.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(LoopPhase.Verifying, Service.Status(Id)?.Phase);
        Service.Pause(Id, goal.Id);
        var paused = await running.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True(paused.PendingVerification);
        Assert.Equal(LoopPhase.Paused, paused.Phase);
        using var store = new PawStore(Root);
        var next = new LoopService(store);
        next.Resume(Id, goal.Id);
        VerifierInput? replay = null;
        var done = await next.RunAsync(Id, goal.Id, (_, _) => throw new InvalidOperationException(), (input, token) =>
        {
            replay = input;
            return Pass(input, token);
        }, Token);
        Assert.Equal(LoopPhase.Completed, done.Phase);
        Assert.Equal("Proposed result", replay?.Candidate);
        Assert.Equal(1, done.Iterations);
        Assert.Equal(7, done.TokensUsed);
    }

    [Fact]
    public async Task ShutdownBeforeWorkerReturnsRequiresInspectionOfPotentialSideEffects()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var goal = Service.CreateGoal(Id, "Recover work");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service.RunAsync(Id, goal.Id, async (_, token) =>
        {
            await stop.CancelAsync();
            token.ThrowIfCancellationRequested();
            return new WorkerResult("Partial");
        }, Pass, stop.Token));
        var paused = Service.Status(Id)!;
        Assert.Equal(LoopPhase.Paused, paused.Phase);
        Assert.True(paused.PendingVerification);
        Assert.Null(paused.LastOutput);
        Service.Resume(Id, goal.Id);
        var result = await Service.RunAsync(Id, goal.Id, (_, _) => throw new InvalidOperationException(), Pass, Token);
        Assert.Equal(1, result.Iterations);
        Assert.Equal(LoopPhase.Completed, result.Phase);
    }

    [Fact]
    public async Task CallbackFailurePausesWithoutStoringPrivateExceptionText()
    {
        var goal = Service.CreateGoal(Id, "Recover");
        var result = await Service.RunAsync(Id, goal.Id,
            (_, _) => throw new InvalidOperationException("private-placeholder"), Pass, Token);
        Assert.Equal(LoopPhase.Paused, result.Phase);
        Assert.True(result.PendingVerification);
        Assert.DoesNotContain("private-placeholder", Store.Setting("loops:" + Id));
        Service.Resume(Id, goal.Id);
        var recovered = await Service.RunAsync(Id, goal.Id, Work, (input, token) =>
            input.Candidate == null
                ? Task.FromResult(new VerifierResult(LoopVerdict.NeedsRevision, "No evidence present."))
                : Pass(input, token), Token);
        Assert.Equal(LoopPhase.Completed, recovered.Phase);
        Assert.Equal(2, recovered.Iterations);
    }

    [Fact]
    public async Task TimeoutCancelsTheCallbackAndIsDurableAcrossHosts()
    {
        var goal = Service.CreateGoal(Id, "Time budget", new(Timeout: TimeSpan.FromMilliseconds(100)));
        var result = await Service.RunAsync(Id, goal.Id, async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return new WorkerResult("Late");
        }, Pass, Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(LoopPhase.BudgetExhausted, result.Phase);
        Assert.True(result.PendingVerification);
        using var store = new PawStore(Root);
        var next = new LoopService(store);
        Assert.Equal(LoopPhase.BudgetExhausted, next.Status(Id)?.Phase);
        Assert.Throws<InvalidOperationException>(() => next.Resume(Id, goal.Id));
        next.Resume(Id, goal.Id, new(Timeout: TimeSpan.FromMinutes(1)));
        var done = await next.RunAsync(Id, goal.Id, Work, Pass, Token);
        Assert.Equal(LoopPhase.Completed, done.Phase);
        Assert.Equal(1, done.Iterations);
    }

    [Fact]
    public async Task ArchivedChatsCannotStartOrResumeWork()
    {
        var goal = Service.CreateGoal(Id, "Archive");
        Store.SaveChat(Chat with { Archived = true });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.RunAsync(Id, goal.Id, Work, Pass, Token));
        Service.Pause(Id, goal.Id);
        Assert.Throws<InvalidOperationException>(() => Service.Resume(Id, goal.Id));
        Assert.Throws<InvalidOperationException>(() => Service.CreateGoal(Id, "Archived"));
    }

    [Fact]
    public async Task ProviderTimeoutDoesNotReportAnExhaustedClockBudget()
    {
        var goal = Service.CreateGoal(Id, "Provider timeout");
        var result = await Service.RunAsync(Id, goal.Id, (_, _) => throw new TimeoutException(), Pass, Token);
        Assert.Equal(LoopPhase.Paused, result.Phase);
        Assert.True(result.PendingVerification);
        Assert.Null(result.Remaining.Time);
    }

    [Fact]
    public async Task ArchivingBetweenRoundsStopsTheNextDispatch()
    {
        var goal = Service.CreateGoal(Id, "Archive while running");
        var result = await Service.RunAsync(Id, goal.Id, (input, token) =>
        {
            Store.SaveChat(Chat with { Archived = true });
            return Work(input, token);
        }, (_, _) => throw new InvalidOperationException(), Token);
        Assert.Equal(LoopPhase.Paused, result.Phase);
        Assert.True(result.PendingVerification);
        Assert.DoesNotContain(result.Events, e => e.Phase == LoopPhase.Verifying);
        Store.SaveChat(Chat);
        Service.Resume(Id, goal.Id);
        var done = await Service.RunAsync(Id, goal.Id, Work, Pass, Token);
        Assert.Equal(LoopPhase.Completed, done.Phase);
        Assert.Equal(1, done.Iterations);
    }
}
