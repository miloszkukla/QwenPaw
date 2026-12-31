using QwenPaw.Core;
using QwenPaw.Loops;
using QwenPaw.Storage;

namespace QwenPaw.Modes.Tests;

public sealed class ModeServiceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("paw-modes-").FullName;
    private readonly PawStore _store;
    private readonly ChatSpec _chat;
    private readonly ModeService _service;
    private string Chat => _chat.Id;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ModeServiceTests()
    {
        _store = new(_root);
        _store.SaveProvider(new ProviderProfile("test", "Offline", ProviderKind.OpenAI, "https://offline.invalid", "fake"));
        _store.SaveAgent(new("main", "Coordinator", "Main agent", "test"));
        _chat = ChatSpec.Create("main", sessionId: "shared");
        _store.SaveChat(_chat);
        _service = new(_store);
    }

    private static Task<IntegrationResult> NoForks(IntegrationInput input, CancellationToken ct)
    {
        Assert.Empty(input.ForkIds);
        return Task.FromResult(new IntegrationResult(input.CheckId, true, "No code forks in this scope.", []));
    }

    private static Task<ModeReport> Pass(ModeStep step, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        MissionStory[]? plan = step.Session is { Mode: WorkflowMode.Ralph, Phase: ModePhase.Prd }
            ? [new("story", "A test story", ["Verified output"])] : null;
        return Task.FromResult(new ModeReport(step.Attempt.Id, ModeVerdict.Passed,
            $"Checked {step.Attempt.Phase}", step.Session.StoryId, plan));
    }

    [Theory]
    [InlineData("/autopilot Review the report", "Expansion Planning Execution Qa Validation Cleanup")]
    [InlineData("/autopilot --skip-qa --skip-validation Review the report", "Expansion Planning Execution Cleanup")]
    [InlineData("/ralph Review the report", "Prd Story Verify Review Cleanup")]
    [InlineData("/ralph --no-deslop Review the report", "Prd Story Verify Review")]
    [InlineData("/ultraqa --tests", "Check")]
    [InlineData("/ultrawork Review the report", "Working")]
    [InlineData("/team 3:executor Review the report", "Plan Prd Exec Verify")]
    public async Task ScriptedCommandsUseOnlyTypedCallbacksAndSurviveReopen(string command, string expected)
    {
        var start = _service.Start(Chat, ModeCommand.Parse(command)!);
        var calls = new List<ModePhase>();
        ModeStep? captured = null;
        Task<ModeReport> Run(ModeStep step, CancellationToken ct)
        {
            captured = step;
            var state = _service.Status(Chat)!;
            Assert.Equal(ModeStatus.Running, state.Status);
            Assert.Equal(step.Attempt.Id, state.Pending!.Id);
            Assert.Equal(state.Iterations, state.Pending.Number);
            Assert.True(state.Pending.InputRevision < state.Revision);
            Assert.False(step.IsReconciliation);
            Assert.NotEmpty(step.Directive.Instructions);
            calls.Add(step.Attempt.Phase);
            return Pass(step, ct);
        }

        var session = await _service.RunAsync(Chat, start.Id, new(Run, NoForks), Token);
        Assert.Equal(ModeStatus.Completed, session.Status);
        Assert.Equal(expected, string.Join(" ", calls));
        Assert.Equal(calls.Count, session.Iterations);
        Assert.Equal(calls.Count, session.Attempts.Select(a => a.Id).Distinct().Count());
        Assert.Null(session.Pending);
        Assert.False(session.PendingIntegration);
        Assert.Throws<InvalidOperationException>(() => captured!.RecordChild("late"));
        using var reopened = new PawStore(_root);
        var persisted = new ModeService(reopened).Status(Chat)!;
        Assert.Equal(session.Revision, persisted.Revision);
        Assert.Equal(session.LastEvidence, persisted.LastEvidence);
        Assert.Equal(ModeStatus.Completed, persisted.Status);
        Assert.Equal(session.Iterations, persisted.Attempts.Length);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("scope")]
    [InlineData("fork")]
    [InlineData("target")]
    [InlineData("unmerged")]
    [InlineData("reader")]
    public async Task BlockedIntegrationResumesAtDestinationWithoutRepeatingWork(string fault)
    {
        var start = _service.Start(Chat, WorkflowMode.Ultrawork, "Collect the artifacts");
        int workers = 0;
        Task<ModeReport> Run(ModeStep step, CancellationToken ct)
        {
            workers++;
            step.RecordChild("worker-1");
            step.RecordFork("fork-1");
            return Task.FromResult(new ModeReport(step.Attempt.Id, ModeVerdict.Passed,
                "Child settled.", SettledChildIds: ["worker-1"]));
        }

        Task<IntegrationResult> Check(IntegrationInput input, CancellationToken ct) =>
            Task.FromResult(new IntegrationResult(fault == "scope" ? "stale" : input.CheckId,
                fault != "unmerged", "Observed integration result.", fault == "fork" ? ["fork-2"] : ["fork-1"], "one"));
        var held = await _service.RunAsync(Chat, start.Id, new(Run, fault == "missing" ? null : Check,
            ReadTarget: fault == "reader" ? null : (_, _) => Task.FromResult(fault == "target" ? "other" : "one")), Token);
        Assert.Equal(ModeStatus.AwaitingIntegration, held.Status);
        Assert.Equal(ModePhase.Completed, held.Phase);
        Assert.True(held.PendingIntegration);
        Assert.Equal(1, held.Iterations);
        Assert.False(held.IsTerminal);
        Assert.Throws<InvalidOperationException>(() => _service.Resume(Chat, held.Id, start.Revision));

        using var reopened = new PawStore(_root);
        var service = new ModeService(reopened);
        service.Resume(Chat, held.Id, held.Revision);
        var done = await service.RunAsync(Chat, held.Id, new(Run, (input, _) =>
        {
            Assert.Equal(held.Id, input.Session.Id);
            Assert.Equal(held.LastAttempt!.Id, input.Session.LastAttempt!.Id);
            Assert.Equal("fork-1", Assert.Single(input.ForkIds));
            return Task.FromResult(new IntegrationResult(input.CheckId, true, "Checked updated target.",
                ["fork-1"], "two"));
        }, ReadTarget: (_, _) => Task.FromResult("two")), Token);
        Assert.Equal(ModeStatus.Completed, done.Status);
        Assert.Equal(1, workers);
        Assert.Equal(1, done.Iterations);
        Assert.Equal("two", done.IntegrationTarget);
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("unsettled")]
    [InlineData("foreign")]
    [InlineData("invalid")]
    public async Task PartialSubmissionNeedsExactReconciliationBeforeProgress(string problem)
    {
        var start = _service.Start(Chat, WorkflowMode.Team, "Prepare a report");
        int issued = 0;
        Task<ModeReport> Partial(ModeStep step, CancellationToken ct)
        {
            issued++;
            step.RecordChild("accepted-1");
            step.RecordChild("accepted-1");
            if (problem == "throw") throw new InvalidOperationException("private diagnostic");
            return Task.FromResult(new ModeReport(problem == "foreign" ? "other" : step.Attempt.Id,
                ModeVerdict.Passed, problem == "invalid" ? "" : "Reported.",
                SettledChildIds: problem == "unsettled" ? [] : ["accepted-1"]));
        }

        var interrupted = await _service.RunAsync(Chat, start.Id, new(Partial, NoForks), Token);
        Assert.Equal(ModeStatus.NeedsReconciliation, interrupted.Status);
        Assert.Equal("accepted-1", Assert.Single(interrupted.Pending!.ChildIds));
        Assert.DoesNotContain("private diagnostic", _store.Setting("modes:" + Chat));
        _service.Resume(Chat, start.Id, interrupted.Revision);
        var refused = await _service.RunAsync(Chat, start.Id, new(Partial, NoForks), Token);
        Assert.Equal(ModeStatus.NeedsReconciliation, refused.Status);
        Assert.Equal(1, issued);
        using var reopened = new PawStore(_root);
        var service = new ModeService(reopened);
        service.Resume(Chat, start.Id, refused.Revision);
        var ready = await service.RunAsync(Chat, start.Id, new(Partial, NoForks, (step, _) =>
        {
            Assert.True(step.IsReconciliation);
            Assert.Empty(step.Directive.Roles);
            Assert.Equal(interrupted.Pending.Id, step.Attempt.Id);
            Assert.Equal(interrupted.Pending.InputRevision, step.Attempt.InputRevision);
            return Task.FromResult(new ModeReport(step.Attempt.Id, ModeVerdict.Passed,
                "Confirmed accepted child outcome.", SettledChildIds: ["accepted-1"]));
        }), Token, maxSteps: 1);
        Assert.Equal(ModeStatus.Ready, ready.Status);
        Assert.Equal(ModePhase.Prd, ready.Phase);
        Assert.Equal(1, ready.Iterations);
        Assert.Equal(1, issued);
        Assert.Null(ready.Pending);
        Assert.Equal(interrupted.Pending.Id, Assert.Single(ready.Attempts).Id);
        Assert.Equal(ModeStatus.Completed, (await service.RunAsync(Chat, start.Id, new(Pass, NoForks), Token)).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptFencesNewRunnersAndDiscardsLateCompletionUntilCallbackDrains(bool cancel)
    {
        var start = _service.Start(Chat, WorkflowMode.Ultrawork, "Prepare a report");
        using var reopened = new PawStore(_root);
        var peer = new ModeService(reopened);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ModeReport> Slow(ModeStep step, CancellationToken ct)
        {
            using var registration = ct.Register(() => interrupted.TrySetResult());
            started.TrySetResult();
            await release.Task.WaitAsync(Token);
            step.RecordChild("late-child");
            return new(step.Attempt.Id, ModeVerdict.Passed, "Late output.", SettledChildIds: ["late-child"]);
        }

        var run = _service.RunAsync(Chat, start.Id, new(Slow, NoForks), Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => peer.RunAsync(Chat, start.Id, new(Pass), Token));
            var changed = cancel ? peer.Cancel(Chat, start.Id) : peer.Pause(Chat, start.Id);
            await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.False(run.IsCompleted);
            Assert.Throws<InvalidOperationException>(() => peer.Start(Chat, WorkflowMode.Ralph, "Other work"));
            Assert.Throws<InvalidOperationException>(() => peer.Resume(Chat, start.Id, changed.Revision));
        }
        finally { release.TrySetResult(); }

        var final = await run;
        Assert.Equal(cancel ? ModeStatus.Cancelled : ModeStatus.NeedsReconciliation, final.Status);
        Assert.Equal("late-child", Assert.Single(final.Pending!.ChildIds));
        Assert.Null(final.LastEvidence);
        if (!cancel) final = peer.Cancel(Chat, start.Id);
        Assert.Throws<InvalidOperationException>(() => peer.Reset(Chat, start.Id, final.Revision));
        peer.Reset(Chat, start.Id, final.Revision, final.Pending!.Id, ["late-child"]);
        Assert.Null(_service.Status(Chat));
    }

    [Fact]
    public async Task CallerCancellationIsResumableAndOnlyItsOwningChatCanControlIt()
    {
        var other = ChatSpec.Create("main", sessionId: _chat.SessionId, userId: "other-user");
        _store.SaveChat(other);
        var start = _service.Start(Chat, WorkflowMode.UltraQA, "Run the suite");
        var another = _service.Start(other.Id, WorkflowMode.Team, "Prepare a report");
        Assert.Throws<KeyNotFoundException>(() => _service.Cancel(other.Id, start.Id));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ModeReport> Wait(ModeStep step, CancellationToken ct)
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return await Pass(step, ct);
        }
        var run = _service.RunAsync(Chat, start.Id, new(Wait), cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        var state = _service.Status(Chat)!;
        Assert.Equal(ModeStatus.NeedsReconciliation, state.Status);
        Assert.NotNull(state.Pending);
        Assert.Equal(another.Revision, _service.Status(other.Id)!.Revision);
    }

    [Fact]
    public async Task StoreFaultNeverDispatchesUnreservedOrReplaysUnacknowledgedWork()
    {
        var start = _service.Start(Chat, WorkflowMode.UltraQA, "Run the suite");
        var store = System.Reflection.DispatchProxy.Create<IPawStore, Fault>();
        var fault = (Fault)store;
        fault.Store = _store;
        var service = new ModeService(store);
        int calls = 0;
        Task<ModeReport> Work(ModeStep step, CancellationToken ct)
        {
            calls++;
            fault.FailAt = 1;
            return Pass(step, ct);
        }

        // First lose the reservation, then lose the result.
        fault.FailAt = 2;
        await Assert.ThrowsAsync<IOException>(() => service.RunAsync(Chat, start.Id, new(Work), Token));
        Assert.Equal(0, calls);
        Assert.Equal(0, _service.Status(Chat)!.Iterations);
        await Assert.ThrowsAsync<IOException>(() => service.RunAsync(Chat, start.Id, new(Work), Token));
        var state = _service.Status(Chat)!;
        Assert.Equal(ModeStatus.NeedsReconciliation, state.Status);
        _service.Resume(Chat, start.Id, state.Revision);
        var done = await _service.RunAsync(Chat, start.Id, new(Work, Reconcile: Pass), Token);
        Assert.Equal(ModeStatus.Completed, done.Status);
        Assert.Equal(state.Pending!.Id, Assert.Single(done.Attempts).Id);
        Assert.Equal(1, calls);
    }

    public class Fault : System.Reflection.DispatchProxy
    {
        public IPawStore Store { get; set; } = null!;
        public int FailAt { get; set; }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IPawStore.SetSetting) && --FailAt == 0) throw new IOException();
            return method.Invoke(Store, args);
        }
    }

    [Fact]
    public async Task CheckTargetAgainBeforeResumingAfterYield()
    {
        var s = _service.Start(Chat, WorkflowMode.Team, "Prepare a report");
        string head = "first";
        Task<ModeReport> Work(ModeStep step, CancellationToken ct)
        {
            step.RecordFork("changes");
            return Pass(step, ct);
        }
        ModeHost host = new(Work,
            (i, _) => Task.FromResult(new IntegrationResult(i.CheckId, true, "Verified.", i.ForkIds, "first")),
            ReadTarget: (_, _) => Task.FromResult(head));
        var ready = await _service.RunAsync(Chat, s.Id, host, Token, maxSteps: 1);
        Assert.Equal(ModeStatus.Ready, ready.Status);
        Assert.Equal("first", ready.IntegrationTarget);
        head = "second";
        var paused = await _service.RunAsync(Chat, s.Id, host, Token);
        Assert.Equal(ModeStatus.AwaitingIntegration, paused.Status);
        Assert.Equal(1, paused.Iterations);
        Assert.Empty(ModeGuidance.Build(_service.Resume(Chat, s.Id, paused.Revision)).Roles);
    }

    public void Dispose()
    {
        _store.Dispose();
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }
}
