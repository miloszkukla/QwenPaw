using System.Collections.Concurrent;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Advisor.Tests;

public sealed class ConsultTests : AdvisorFixture
{
    [Fact]
    public async Task BudgetIsPerConversationAndFailedCallsStillSpendOneConsult()
    {
        var session = Session();
        var model = new Model("throw", "Compare the two daily ranges.");
        var options = Immediate with { MaxConsults = 2 };
        var first = session.StartRun(options, model.Ask);
        await first.BeforeStepAsync([User()], []);
        var failed = await first.ConsultAsync(Question());
        Assert.Contains("could not be reached", failed.Text);
        Assert.DoesNotContain("private-model-credential", failed.Text);
        Assert.Equal(1, first.ConsultsLeft);
        var second = session.StartRun(options, model.Ask);
        await second.BeforeStepAsync([User("Check the corrected month.")], []);
        var answer = await second.ConsultAsync(Question());
        Assert.Equal(Role.Tool, answer.Role);
        Assert.Equal("consult-call", answer.ToolCallId);
        Assert.Equal("consult_advisor", answer.ToolName);
        Assert.Contains("0 consultations left", answer.Text);
        Assert.Contains("Check the corrected month.", model.Requests.Last().Prompt);
        Assert.False(second.CanConsult);
        Assert.Equal(0, first.ConsultsLeft);
        Assert.Equal(2, session.ConsultsUsed);
        Assert.Contains("No consultations remain", (await second.ConsultAsync(Question())).Text);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal(2, session.Transcript.Exchanges.Count);
        Assert.Equal(AdvisorVerdict.Failed, session.Transcript.Exchanges[0].Verdict);
        Assert.Equal("Which strategy should I use?", session.Transcript.Exchanges[1].Question);
    }

    [Fact]
    public async Task ConsultAnswerResetsFailuresButPreservesTheAutomaticBudget()
    {
        var session = Session();
        var model = new Model("CONTINUE", "Check the heading.", "ADJUST\nChange inputs.");
        var run = session.StartRun(Immediate with
        {
            Intervention = new(ConsecutiveFailures: 2, WindowFailures: 3, MaxInterventions: 2)
        }, model.Ask);
        await run.BeforeStepAsync([User()], []);
        Assert.NotNull(await run.BeforeStepAsync([Failure("a"), Failure("b")], []));
        Assert.Null(await run.BeforeStepAsync([Failure("c")], []));
        var answer = await run.ConsultAsync(Question("Where is the discrepancy?"));
        Assert.Contains("Check the heading.", answer.Text);
        Assert.Null(await run.BeforeStepAsync([Failure("d")], []));
        var advice = await run.BeforeStepAsync([Failure("e")], []);
        Assert.Equal(AdvisorVerdict.Adjust, advice!.Verdict);
        Assert.Equal(2, run.Interventions);
        Assert.Null(await run.BeforeStepAsync([Failure("f"), Failure("g")], []));
        Assert.Equal(1, session.ConsultsUsed);
        var next = session.StartRun(Immediate, model.Ask);
        Assert.Equal(0, next.Interventions);
        Assert.Equal(31, next.ConsultsLeft);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("invalid")]
    [InlineData("{\"question\":true}")]
    [InlineData("{\"question\":\"  \"}")]
    [InlineData("{\"question\":\"x\",\"question\":\"y\"}")]
    [InlineData("{\"question\":\"x\",\"workspace\":\"other\"}")]
    [InlineData("{\"question\":\"\\uD800\"}")]
    public async Task InvalidToolRequestsNeverUseTheBudget(string args)
    {
        var session = Session();
        var model = new Model("unexpected");
        var run = session.StartRun(Enabled, model.Ask);
        var reply = await run.ConsultAsync(new("id", "consult_advisor", args));
        Assert.True(reply.IsError);
        Assert.True((await run.ConsultAsync(new("id", "wrong", """{"question":"x"}"""))).IsError);
        Assert.True((await run.ConsultAsync(Question(new string('x', 2049)))).IsError);
        Assert.Equal(0, session.ConsultsUsed);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task SimultaneousTurnsShareOnePlanAndCannotRacePastTheConsultLimit()
    {
        var session = Session();
        var options = Enabled with { MaxConsults = 5 };
        var model = new Model("One shared plan", "Advice");
        var runs = Enumerable.Range(0, 20).Select(_ => session.StartRun(options, model.Ask)).ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var plans = await Task.WhenAll(runs.Select(run => run.BeforeStepAsync([User()], [], timeout.Token)));
        Assert.Single(plans, decision => decision?.Inject == true);
        var replies = await Task.WhenAll(runs.Select(run => run.ConsultAsync(Question(), timeout.Token)));
        Assert.Equal(5, replies.Count(reply => reply.Text.StartsWith("Advice", StringComparison.Ordinal)));
        Assert.Equal(15, replies.Count(reply => reply.Text.StartsWith("No consultations", StringComparison.Ordinal)));
        Assert.Equal(5, session.ConsultsUsed);
        Assert.Equal(6, model.Requests.Count);
        Assert.Equal(6, session.Transcript.Exchanges.Count);
    }

    [Fact]
    public async Task ResetCancelsTheRunningAndQueuedCallsAndDiscardsLateAnswers()
    {
        var session = Session();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<AdvisorReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model
        {
            Handler = (_, _) =>
            {
                start.SetResult();
                return late.Task;
            }
        };
        var run = session.StartRun(Enabled, model.Ask);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var planning = run.BeforeStepAsync([User()], [], limit.Token);
        await start.Task.WaitAsync(limit.Token);
        var queued = run.ConsultAsync(Question(), limit.Token);
        session.Reset();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => planning);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.BeforeStepAsync([User()], []));
        late.SetResult(new("discarded"));
        Assert.Empty(session.Transcript.Exchanges);
        Assert.Empty(session.Plan);
        Assert.Equal(0, session.ConsultsUsed);
        var fresh = session.StartRun(Enabled, new Model("Fresh plan").Ask);
        await fresh.BeforeStepAsync([User()], [], limit.Token);
        Assert.Equal("Fresh plan", session.Plan);
    }

    [Fact]
    public async Task ExternalCancellationPropagatesWhileModelIgnoresIt()
    {
        var session = Session();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ignored = new TaskCompletionSource<AdvisorReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = session.StartRun(Enabled, (_, _) =>
        {
            reached.SetResult();
            return ignored.Task;
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var task = run.BeforeStepAsync([User()], [], stop.Token);
        await reached.Task.WaitAsync(stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        ignored.TrySetException(new IOException("late error"));
        Assert.Empty(session.Plan);
        Assert.Empty(session.Transcript.Exchanges);
    }

    [Fact]
    public async Task WholeConversationExchangeHasOneDeadlineForAllRetries()
    {
        var session = Session();
        var pending = new TaskCompletionSource<AdvisorReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = session.StartRun(Enabled with { TimeoutSeconds = 1 }, (_, _) => pending.Task);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var decision = await run.BeforeStepAsync([User()], [], limit.Token);
        pending.TrySetResult(new("late"));
        Assert.Equal(AdvisorVerdict.Failed, decision!.Verdict);
        Assert.Equal(1, decision.Attempts);
        Assert.False(decision.Inject);
        Assert.Contains("time limit", decision.Text);
        Assert.Empty(session.Plan);
    }

    [Fact]
    public async Task StreamingSignalsAreBoundedAndIgnoreLateDeltas()
    {
        var session = Session();
        var signals = new ConcurrentQueue<AdvisorSignal>();
        AdvisorRequest? captured = null;
        var run = session.StartRun(Enabled, (request, _) =>
        {
            captured = request;
            request.ReportDelta("start");
            request.ReportDelta(new string('a', 10000));
            request.ReportDelta("excess");
            return Task.FromResult(new AdvisorReply("Ready."));
        }, observer: signal =>
        {
            signals.Enqueue(signal);
            if (signal.Stage == AdvisorStage.Started)
                throw new InvalidOperationException("display failure");
        });
        var decision = await run.BeforeStepAsync([User()], []);
        captured!.ReportDelta("too late");
        Assert.True(decision!.Inject);
        Assert.Equal(AdvisorStage.Started, signals.First().Stage);
        Assert.Equal(AdvisorStage.Completed, signals.Last().Stage);
        Assert.Equal("Ready.", signals.Last().Text);
        var streamed = string.Concat(signals.Where(s => s.Stage == AdvisorStage.Delta).Select(s => s.Text));
        Assert.StartsWith("start", streamed);
        Assert.True(streamed.Length <= 8192);
        Assert.DoesNotContain("excess", streamed);
        Assert.DoesNotContain("too late", streamed);
    }
}