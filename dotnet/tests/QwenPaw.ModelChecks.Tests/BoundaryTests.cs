using System.Text.Json;
using QwenPaw.Core;
using Xunit;
using static QwenPaw.ModelChecks.Tests.ProbeFixture;

namespace QwenPaw.ModelChecks.Tests;

public sealed class BoundaryTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AlreadyCancelledCheckNeverCallsProvider()
    {
        var fixture = new ProbeFixture();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Check(token: new CancellationToken(true)));
        Assert.Empty(fixture.Requests);
        Assert.Empty(fixture.Observations);
    }

    [Fact]
    public async Task CancellationBetweenChecksPreventsTheNextCallAndNoResultIsPublished()
    {
        var fixture = new ProbeFixture();
        using var lifetime = new CancellationTokenSource();
        var checker = new ModelChecker(fixture);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checker.CheckAsync(Model, ModelProbe.All,
            progress: observation =>
            {
                fixture.Observations.Add(observation);
                lifetime.Cancel();
            }, cancellationToken: lifetime.Token));
        Assert.Single(fixture.Requests);
        Assert.Equal(ModelProbe.Text, Assert.Single(fixture.Observations).Probe);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HangingModelCannotOutliveTheCheckerOrPublishLateProgress(bool cancelCaller)
    {
        var fixture = new ProbeFixture();
        using var lifetime = new CancellationTokenSource();
        var hung = new TaskCompletionSource<TurnEvent[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observed = default;
        fixture.Reply = (_, _, token) =>
        {
            observed = token;
            return hung.Task;
        };
        var pending = fixture.Check(token: lifetime.Token);
        Assert.True(observed.CanBeCanceled);
        Assert.False(pending.IsCompleted);
        if (cancelCaller)
        {
            lifetime.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Watchdog));
            Assert.Empty(fixture.Observations);
        }
        else
        {
            fixture.Time.Advance(59999);
            Assert.False(pending.IsCompleted);
            fixture.Time.Advance(1);
            var report = await pending.WaitAsync(Watchdog);
            Assert.Equal(AvailabilityStatus.TransientError, report.Availability.Status);
            Assert.True(report.Availability.Retryable);
            Assert.Equal("unverified", report.Availability.Verification);
            Assert.Equal(60000, report.Results[0].ElapsedMilliseconds);
            Assert.Equal(60000, report.ElapsedMilliseconds);
            Assert.All(report.Results, result => Assert.Equal(CapabilityStatus.Unknown, result.Status));
            Assert.Null(report.Usage);
        }
        Assert.True(observed.IsCancellationRequested);
        int notifications = fixture.Observations.Count;
        hung.SetResult(Success(ModelProbe.Text));
        Assert.Equal(notifications, fixture.Observations.Count);
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task OptionalProbeTimeoutKeepsBaselineAndSuppressesRemainingNetworkWork()
    {
        var fixture = new ProbeFixture();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Reply = async (probe, _, token) =>
        {
            if (probe == ModelProbe.Image)
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return Success(probe);
        };
        var pending = fixture.Check();
        await started.Task.WaitAsync(Watchdog);
        fixture.Time.Advance(60000);
        var report = await pending.WaitAsync(Watchdog);
        Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Image));
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Structured));
        Assert.Equal(60000, report.Results[2].ElapsedMilliseconds);
        Assert.Contains("timed out", report.Results[2].Message);
        Assert.Contains("Skipped", report.Results[3].Message);
        Assert.Equal(3, fixture.Requests.Count);
        Assert.Equal(new TokenUsage(10, 6, 4), report.Usage);
    }

    [Fact]
    public async Task EveryRequestedTurnHasItsOwnDeadline()
    {
        var fixture = new ProbeFixture();
        fixture.Reply = (probe, _, _) =>
        {
            fixture.Time.Advance(59000);
            return Task.FromResult(Success(probe));
        };
        var report = await fixture.Check();
        Assert.Equal(236175, report.ElapsedMilliseconds);
        Assert.All(report.Results, result => Assert.Equal(CapabilityStatus.Supported, result.Status));
        Assert.Equal(4, fixture.Requests.Count);
    }

    [Fact]
    public async Task UnboundedTextReasoningAndEventFloodsAreInterrupted()
    {
        var oversized = new string('x', 65537);
        TurnEvent[][] floods =
        [
            [new(TurnEventKind.Text, oversized)],
            [new(TurnEventKind.Reasoning, oversized)],
            [Answer(oversized)],
            [new(TurnEventKind.Message, Message: new(Role.Assistant, "OK", Reasoning: oversized))],
            Enumerable.Repeat(new TurnEvent(TurnEventKind.Status, ""), 2049).ToArray()
        ];
        foreach (var events in floods)
        {
            var fixture = new ProbeFixture { Reply = (_, _, _) => Task.FromResult(events) };
            var report = await fixture.Check();
            Assert.Equal(AvailabilityStatus.Unverified, report.Availability.Status);
            Assert.Contains("limit", report.Availability.Message);
            Assert.Equal(0, fixture.Completed);
            Assert.Single(fixture.Requests);
            Assert.DoesNotContain(oversized, JsonSerializer.Serialize(report));
        }
    }

    [Fact]
    public async Task MultipleUsageFramesAreSummedAndCachedTokensRetainTheirOwnCounter()
    {
        var fixture = new ProbeFixture
        {
            Reply = (_, _, _) => Task.FromResult(new[] { Count(17, 7, 5), Count(5, 3, 0), Answer("OK") })
        };
        var report = await fixture.Check(ModelProbe.Text);
        Assert.Equal(new TokenUsage(22, 10, 5), report.Usage);
        Assert.Equal(report.Usage, Assert.Single(report.Results).Usage);
    }

    [Fact]
    public async Task UnknownInvalidOrOverflowingUsageNeverInventsAZeroOrWraps()
    {
        TurnEvent[][] invalid =
        [
            [Answer("OK")], [Count(-1), Answer("OK")], [Count(1, -2), Answer("OK")], [Count(1, 1, -2), Answer("OK")],
            [Count(1, 0, 2), Answer("OK")],
            [Count(int.MaxValue), Count(), Answer("OK")], [Count(output: int.MaxValue), Count(), Answer("OK")],
            [Count(cached: int.MaxValue), Count(), Answer("OK")]
        ];
        foreach (var sample in invalid)
        {
            var fixture = new ProbeFixture { Reply = (_, _, _) => Task.FromResult(sample) };
            var report = await fixture.Check(ModelProbe.Text);
            Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
            Assert.Null(report.Usage);
            Assert.Null(Assert.Single(report.Results).Usage);
        }
    }
}