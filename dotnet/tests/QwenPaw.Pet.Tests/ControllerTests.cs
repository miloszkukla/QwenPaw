namespace QwenPaw.Pet.Tests;

public class ControllerTests
{
    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public void Advance(long milliseconds) => ticks += milliseconds * TimeSpan.TicksPerMillisecond;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            throw new InvalidOperationException("The pet must never schedule its own work.");
    }

    [Fact]
    public void ReceivedHoldDefersThinkingWithoutDelayingTheFirstToken()
    {
        var clock = new Clock();
        using var controller = new PetController(clock);
        Assert.Equal(PetEvent.Idle, controller.Snapshot("a").Event);
        var run = controller.BeginRun("a");
        Assert.True(controller.Apply("a", run, PetEvent.Running));
        clock.Advance(1499);
        var hold = controller.Snapshot("a");
        Assert.Equal(PetState.Jumping, hold.State);
        Assert.Equal("New message", hold.Bubble);
        Assert.Equal(1, hold.NextUpdateMilliseconds);
        clock.Advance(1);
        Assert.Equal(PetState.Running, controller.Snapshot("a").State);
        var second = controller.BeginRun("a");
        Assert.True(controller.Apply("a", second, PetEvent.FirstToken));
        Assert.False(controller.Apply("a", second, PetEvent.FirstToken));
        clock.Advance(1600);
        Assert.Equal(PetState.RunningRight, controller.Snapshot("a").State);
        Assert.Equal("Replying", controller.Snapshot("a").Bubble);
    }

    [Fact]
    public void IndependentChatsAndGenerationsSuppressDelayedEvents()
    {
        using var controller = new PetController();
        var a = controller.BeginRun("a");
        var b = controller.BeginRun("b");
        Assert.False(controller.Apply("a", b, PetEvent.Error));
        Assert.True(controller.Apply("a", a, PetEvent.ToolDetected, sequence: 10));
        Assert.False(controller.Apply("a", a, PetEvent.FirstToken, sequence: 9));
        Assert.False(controller.Apply("a", a, PetEvent.ToolResult, sequence: 10));
        Assert.Equal(PetEvent.ToolDetected, controller.Snapshot("a").Event);
        Assert.True(controller.Apply("b", b, PetEvent.ApprovalPending, "b1"));
        Assert.Equal(0, controller.Snapshot("a").PendingApprovals);
        var current = controller.BeginRun("a");
        Assert.False(controller.Apply("a", a, PetEvent.Done, sequence: 500));
        Assert.True(controller.Apply("a", current, PetEvent.FirstToken, sequence: 1));
        Assert.Equal(PetEvent.ApprovalPending, controller.Snapshot("b").Event);
        Assert.False(controller.Apply("unknown", current, PetEvent.FirstToken));
        Assert.False(controller.Forget("unknown"));
    }

    [Fact]
    public void ApprovalRequiresTheCorrectChatAndIdAndCannotLeakEither()
    {
        using var controller = new PetController();
        const string chat = "chat-id-private-42";
        const string request = "request-id-private-128";
        var first = controller.BeginRun(chat);
        var second = controller.BeginRun("other");
        Assert.True(controller.Apply(chat, first, PetEvent.ApprovalPending, request));
        Assert.False(controller.Apply(chat, first, PetEvent.ApprovalPending, request));
        Assert.True(controller.Apply(chat, first, PetEvent.ApprovalPending, "additional"));
        Assert.False(controller.Apply("other", second, PetEvent.ApprovalApproved, request));
        Assert.False(controller.Apply(chat, first, PetEvent.ApprovalResolved, "missing"));
        Assert.False(controller.Apply(chat, first, PetEvent.ToolResult));
        Assert.False(controller.Apply(chat, first, PetEvent.Idle));
        Assert.False(controller.Apply(chat, first, PetEvent.Running));
        var pending = controller.Snapshot(chat);
        Assert.Equal(2, pending.PendingApprovals);
        Assert.Equal("Approval required", pending.Bubble);
        Assert.DoesNotContain(chat, pending.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(request, pending.ToString(), StringComparison.Ordinal);
        Assert.True(controller.Apply(chat, first, PetEvent.ApprovalApproved, request));
        Assert.Equal(1, controller.Snapshot(chat).PendingApprovals);
        Assert.Equal(PetEvent.ApprovalPending, controller.Snapshot(chat).Event);
        Assert.False(controller.Apply(chat, first, PetEvent.ApprovalPending, request));
        Assert.True(controller.Apply(chat, first, PetEvent.ApprovalDenied, "additional"));
        Assert.Equal("Denied", controller.Snapshot(chat).Bubble);
        Assert.Equal(0, controller.Snapshot(chat).PendingApprovals);
    }

    [Theory]
    [InlineData(PetEvent.ApprovalApproved, 1500)]
    [InlineData(PetEvent.ApprovalDenied, 1200)]
    [InlineData(PetEvent.ApprovalResolved, 900)]
    [InlineData(PetEvent.ApprovalTimedOut, 1500)]
    [InlineData(PetEvent.ApprovalBulkCancel, 900)]
    public void ApprovalResultExpiresAndAnonymousRequestsCanRecur(PetEvent resolution, int duration)
    {
        var clock = new Clock();
        using var controller = new PetController(clock);
        var run = controller.BeginRun("a");
        Assert.True(controller.Apply("a", run, PetEvent.ApprovalPending));
        clock.Advance(86_400_000);
        Assert.Equal(1, controller.Snapshot("a").PendingApprovals);
        Assert.True(controller.Apply("a", run, resolution));
        Assert.False(controller.Apply("a", run, resolution));
        clock.Advance(duration - 1);
        Assert.Equal(resolution, controller.Snapshot("a").Event);
        clock.Advance(1);
        Assert.Equal(PetEvent.Running, controller.Snapshot("a").Event);
        Assert.True(controller.Apply("a", run, PetEvent.ApprovalPending));
    }

    [Theory]
    [InlineData(PetEvent.Done, 3500)]
    [InlineData(PetEvent.Cancelled, 1200)]
    [InlineData(PetEvent.Error, 2500)]
    public void TerminalStateClosesTheRunAndExpiresCleanly(PetEvent terminal, int duration)
    {
        var clock = new Clock();
        using var controller = new PetController(clock);
        var run = controller.BeginRun("a");
        Assert.True(controller.Apply("a", run, PetEvent.ApprovalPending, "req"));
        Assert.True(controller.Apply("a", run, terminal));
        Assert.False(controller.Apply("a", run, PetEvent.ToolResult));
        Assert.False(controller.Apply("a", run, PetEvent.ApprovalApproved, "req"));
        clock.Advance(duration - 1);
        var done = controller.Snapshot("a");
        Assert.Equal(terminal, done.Event);
        Assert.False(done.IsRunning);
        Assert.Equal(0, done.PendingApprovals);
        Assert.Equal(1, done.NextUpdateMilliseconds);
        clock.Advance(1);
        Assert.Equal(PetState.Idle, controller.Snapshot("a").State);
        Assert.Empty(controller.Snapshot("a").Bubble);
        Assert.False(controller.Apply("a", run, PetEvent.FirstToken));
    }

    [Fact]
    public void ReducedMotionKeepsEventDeadlinesAndOptionalCaptions()
    {
        var clock = new Clock();
        using var controller = new PetController(clock) { ReducedMotion = true, NotificationsEnabled = false };
        Assert.Equal(0, controller.Snapshot("a").NextUpdateMilliseconds);
        var run = controller.BeginRun("a");
        Assert.Equal(1500, controller.Snapshot("a").NextUpdateMilliseconds);
        clock.Advance(1600);
        var running = controller.Snapshot("a");
        Assert.Equal(PetState.Running, running.State);
        Assert.Equal(0, running.Frame.Index);
        Assert.Equal(0, running.Frame.DelayMilliseconds);
        Assert.Equal(0, running.NextUpdateMilliseconds);
        Assert.Empty(running.Bubble);
        controller.NotificationsEnabled = true;
        Assert.Equal("Thinking", controller.Snapshot("a").Bubble);
        controller.ReducedMotion = false;
        clock.Advance(25);
        Assert.Equal(1, controller.Snapshot("a").Frame.Index);
        Assert.True(controller.Apply("a", run, PetEvent.Done));
        controller.ReducedMotion = true;
        Assert.Equal(3500, controller.Snapshot("a").NextUpdateMilliseconds);
    }

    [Fact]
    public void BulkCancellationAndEarlyResolutionGuardAgainstReorderedEvents()
    {
        using var controller = new PetController();
        var run = controller.BeginRun("a");
        Assert.False(controller.Apply("a", run, PetEvent.ApprovalResolved, "late"));
        Assert.False(controller.Apply("a", run, PetEvent.ApprovalPending, "late"));
        Assert.True(controller.Apply("a", run, PetEvent.ApprovalPending, "first"));
        Assert.True(controller.Apply("a", run, PetEvent.ApprovalPending, "second"));
        Assert.True(controller.Apply("a", run, PetEvent.ApprovalBulkCancel));
        Assert.False(controller.Apply("a", run, PetEvent.ApprovalPending, "first"));
        Assert.False(controller.Apply("a", run, PetEvent.ApprovalPending, "second"));
        Assert.Equal(0, controller.Snapshot("a").PendingApprovals);
    }

    [Fact]
    public void BoundedTrackingNeverEvictsAnActiveChatOrRevivesAnOldRun()
    {
        using var controller = new PetController();
        var first = controller.BeginRun("first");
        for (var i = 1; i < PetController.MaximumChats; i++)
            controller.BeginRun($"chat{i}");
        Assert.Throws<InvalidOperationException>(() => controller.BeginRun("overflow"));
        Assert.True(controller.Apply("first", first, PetEvent.Done));
        var last = controller.BeginRun("overflow");
        Assert.False(controller.Forget("first"));
        for (var i = 0; i < PetController.MaximumApprovalsPerRun; i++)
            Assert.True(controller.Apply("overflow", last, PetEvent.ApprovalPending, $"req{i}"));
        Assert.False(controller.Apply("overflow", last, PetEvent.ApprovalPending, "extra"));
        Assert.True(controller.Apply("overflow", last, PetEvent.ApprovalBulkCancel));
        controller.Clear();
        var newRun = controller.BeginRun("first");
        Assert.NotEqual(first, newRun);
        Assert.False(controller.Apply("first", first, PetEvent.Done));
    }

    [Fact]
    public void CleanupInvalidatesRunsAndReleasesAllKeys()
    {
        var controller = new PetController();
        var run = controller.BeginRun("chat");
        Assert.True(controller.Forget("chat"));
        Assert.False(controller.Apply("chat", run, PetEvent.Done));
        Assert.Equal(PetEvent.Idle, controller.Snapshot("chat").Event);
        Assert.Throws<ArgumentException>(() => controller.BeginRun(" "));
        Assert.Throws<ArgumentException>(() => controller.BeginRun(new string('x', 257)));
        Assert.Throws<ArgumentException>(() => controller.Apply("chat", run, PetEvent.ApprovalPending, "bad\nkey"));
        Assert.Throws<ArgumentOutOfRangeException>(() => controller.Apply("chat", run, (PetEvent)888));
        Assert.Throws<ArgumentOutOfRangeException>(() => controller.Apply("chat", run, PetEvent.Running, sequence: -1));
        controller.Dispose();
        controller.Dispose();
        Assert.Throws<ObjectDisposedException>(() => controller.BeginRun("chat"));
        Assert.Throws<ObjectDisposedException>(() => controller.Apply("chat", run, PetEvent.Done));
        Assert.Throws<ObjectDisposedException>(() => controller.Snapshot("chat"));
        Assert.Throws<ObjectDisposedException>(() => controller.Clear());
    }

    [Fact]
    public void ParallelApprovalEventsAreCountedExactlyOnceEach()
    {
        using var controller = new PetController();
        var run = controller.BeginRun("chat");
        Parallel.For(0, 100, i => controller.Apply("chat", run, PetEvent.ApprovalPending, $"req{i % 50}"));
        Assert.Equal(50, controller.Snapshot("chat").PendingApprovals);
        Parallel.For(0, 100, i => controller.Apply("chat", run, PetEvent.ApprovalApproved, $"req{i % 50}"));
        Assert.Equal(0, controller.Snapshot("chat").PendingApprovals);
        Assert.Equal(PetEvent.ApprovalApproved, controller.Snapshot("chat").Event);
    }
}
