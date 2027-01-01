using QwenPaw.Runtime;
using Xunit;
using static QwenPaw.Acp.Tests.RunnerFixture;

namespace QwenPaw.Acp.Tests;

public sealed class DelegationLifetimeTests
{
    [Fact]
    public async Task BusyTurnsCanBeObservedAndCancelledThenContinued()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var binding = pool.Bind(Chat);
        var running = Start(binding, "wait");
        await fixture.Blocked.Task.WaitAsync(fixture.Token);
        Assert.Equal("running", (await Status(binding)).Text("status"));
        await Reject(binding, new { action = "message", runner = First, message = "overlap" });
        var stopped = await Run(binding, new { action = "cancel", runner = First }, fixture.Token);
        Assert.Equal("cancelled", stopped.Text("status"));
        Assert.Equal(stopped.ToString(), (await running).ToString());
        Assert.Equal(1, fixture.Cancelled);
        await Reject(binding, new { action = "cancel", runner = First });
        var next = await Run(binding, new { action = "message", runner = First, message = "continue" });
        Assert.Equal("agent-1/turn-2 continue", next.Text("output"));
    }

    [Fact]
    public async Task CallerCancellationDrainsTheTurnWithoutCancellingAnUnrelatedSession()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var binding = pool.Bind(Chat);
        await Start(binding, runner: Second);
        using var stop = new CancellationTokenSource();
        var request = Call(new { action = "start", runner = First, message = "wait" });
        var running = binding.Execute(request, stop.Token);
        await fixture.Blocked.Task.WaitAsync(fixture.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal("cancelled", (await Status(binding)).Text("status"));
        Assert.Equal("completed", (await Status(binding, Second)).Text("status"));
        Assert.Equal(1, fixture.Cancelled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => binding.Execute(request, stop.Token));
        Assert.Equal(2, fixture.Launches.Count);
    }

    [Fact]
    public async Task PermissionExpiresWithTheTurnAndCannotBeReplayed()
    {
        await using var fixture = new RunnerFixture();
        var clock = new DeadlineClock();
        await using var pool = fixture.Create(clock: clock);
        var binding = pool.Bind(Chat);
        await Start(binding);
        var paused = await Run(binding, new { action = "message", runner = First, message = "ask", max_runtime = 0.6 });
        var id = paused.Field("permission").Text("permission_id");
        Assert.NotNull(id);
        clock.Expire(TimeSpan.FromSeconds(0.6));
        await UntilStatus(binding, "timed_out", fixture.Token);
        await Reject(binding, new { action = "respond", runner = First, permission_id = id, message = "accept" });
        Assert.DoesNotContain("accept", fixture.Decisions);
        Assert.Equal(1, fixture.Cancelled);
    }

    [Fact]
    public async Task DeadlineReturnsAnErrorAndRetainsAnAcknowledgedSession()
    {
        await using var fixture = new RunnerFixture();
        var clock = new DeadlineClock();
        await using var pool = fixture.Create(clock: clock);
        var binding = pool.Bind(Chat);
        await Start(binding);
        var pending = binding.Execute(Call(new { action = "message", runner = First, message = "wait", max_runtime = 0.3 }),
            fixture.Token);
        await fixture.Blocked.Task.WaitAsync(fixture.Token);
        clock.Expire(TimeSpan.FromSeconds(0.3));
        var result = await pending.WaitAsync(fixture.Token);
        Assert.True(result.IsError);
        Assert.Contains("timed_out", result.Text);
        Assert.Equal(1, fixture.Cancelled);
        var next = await Run(binding, new { action = "message", runner = First, message = "proceed" });
        Assert.Equal("agent-1/turn-3 proceed", next.Text("output"));
    }

    [Fact]
    public async Task ClosingAChatCancelsPendingPermissionWithoutWaitingForAUser()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var binding = pool.Bind(Chat);
        await Start(binding, "ask");
        await Task.WhenAll(pool.CloseChatAsync(Chat.Id), pool.CloseChatAsync(Chat.Id)).WaitAsync(fixture.Token);
        Assert.Equal(1, fixture.Closed);
        Assert.Equal(1, fixture.Cancelled);
        Assert.DoesNotContain("accept", fixture.Decisions);
        await Reject(binding, new { action = "start", runner = First });
    }

    [Fact]
    public async Task DisposingPoolDrainsLiveAndSuspendedTurnsAndRevokesBindings()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var binding = pool.Bind(Chat);
        var running = Start(binding, "wait");
        await fixture.Blocked.Task.WaitAsync(fixture.Token);
        await Start(binding, "ask", Second);
        await Task.WhenAll(pool.DisposeAsync().AsTask(), pool.DisposeAsync().AsTask()).WaitAsync(fixture.Token);
        Assert.Equal(2, fixture.Closed);
        Assert.Equal(2, fixture.Cancelled);
        Assert.Equal("closing", (await running).Text("status"));
        Assert.DoesNotContain("accept", fixture.Decisions);
        await Reject(binding, new { action = "list" });
    }

    [Fact]
    public async Task IdleSessionIsReapedButARunningTurnIsKept()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create(idle: TimeSpan.FromSeconds(1));
        var binding = pool.Bind(Chat);
        var live = Start(binding, "wait", Second);
        await fixture.Blocked.Task.WaitAsync(fixture.Token);
        await Start(binding);
        await UntilStatus(binding, "closed", fixture.Token);
        Assert.Equal(1, fixture.Closed);
        Assert.Equal("running", (await Status(binding, Second)).Text("status"));
        await Run(binding, new { action = "cancel", runner = Second });
        Assert.Equal("cancelled", (await live).Text("status"));
    }

    [Fact]
    public async Task DeadProcessIsReleasedAndDiagnosticsAreNotExposed()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create(maxSessions: 1);
        var binding = pool.Bind(Chat);
        var failed = await binding.Execute(Call(new { action = "start", runner = First, message = "fail" }), fixture.Token);
        Assert.True(failed.IsError);
        Assert.DoesNotContain(Secret, failed.Text);
        var lost = await binding.Execute(Call(new { action = "message", runner = First, message = "exit" }), fixture.Token);
        Assert.True(lost.IsError);
        await UntilStatus(binding, "closed", fixture.Token);
        Assert.Equal("agent-2/turn-1 hello", (await Start(binding)).Text("output"));
    }

    [Fact]
    public async Task IdleProcessExitReleasesCapacityBeforeTheNextReaperTick()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create(maxSessions: 1);
        var binding = pool.Bind(Chat);
        Assert.Equal("agent-1/turn-1 hello", (await Start(binding)).Text("output"));
        await fixture.DisconnectAsync();
        await UntilStatus(binding, "closed", fixture.Token);
        Assert.Equal("agent-2/turn-1 hello", (await Start(binding)).Text("output"));
    }

    private sealed class DeadlineClock : TimeProvider
    {
        private TimeSpan _due;
        private ITimer? _active;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _due = dueTime;
            return _active = base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        }

        public void Expire(TimeSpan expected)
        {
            Assert.Equal(expected, _due);
            Assert.True(_active!.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
        }
    }

    private static async Task UntilStatus(ToolBinding tool, string status, CancellationToken token)
    {
        while ((await Status(tool)).Text("status") != status)
            await Task.Delay(20, token);
    }
}
