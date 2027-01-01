namespace QwenPaw.Checkpoints.Tests;

public sealed class AutomaticTests : CheckpointFixture
{
    [Fact]
    public async Task DisabledByDefaultAndOnlyCapturesChangedNonCommandTurns()
    {
        Write("initial");
        Assert.Equal(new CheckpointOptions(), await Service.GetOptionsAsync());
        Assert.Null(await Service.TryAutoSnapshotAsync("user message"));
        Assert.Empty(await Service.ListAsync());
        var settings = new CheckpointOptions(Automatic: true, DebounceSeconds: 0);
        Assert.Equal(settings, await Service.SetOptionsAsync(settings));
        Assert.Equal(settings, await Reopen().GetOptionsAsync());
        Assert.False((await Reopen("other").GetOptionsAsync()).Automatic);
        Assert.Null(await Reopen().TryAutoSnapshotAsync("  /checkpoint reset"));
        var entry = Assert.IsType<CheckpointInfo>(await Reopen().TryAutoSnapshotAsync("synthetic private question"));
        Assert.Null(await Service.TryAutoSnapshotAsync("same workspace"));
        var row = Assert.Single(await Service.TimelineAsync());
        Assert.Equal(entry, row.Info);
        Assert.Equal(CheckpointKind.Automatic, row.Kind);
        Assert.DoesNotContain("private question", row.Name);
        Assert.DoesNotContain("private question", File.ReadAllText(Path.Combine(SessionFolder(entry.Id), ".native-checkpoints-v1.json")));
        Assert.Empty(Directory.GetFiles(Storage, "*.tmp", SearchOption.AllDirectories));
        Write("updated");
        await Service.SetOptionsAsync(settings with { Automatic = false });
        Assert.Null(await Service.TryAutoSnapshotAsync());
        Assert.Single(await Reopen().ListAsync());
    }

    [Fact]
    public async Task AutomaticHardLimitAppliesPerSessionAndNeverExpiresManualSnapshots()
    {
        await Service.SetOptionsAsync(new(Automatic: true, DebounceSeconds: 0, MaxAutomatic: 2));
        var manual = await Service.SnapshotAsync("Auto checkpoint after response");
        var first = await Capture("one");
        var second = await Capture("two");
        var third = await Capture("three");
        var latest = await Reopen().TimelineAsync();
        Assert.Equal([third.Id, second.Id, manual.Id], latest.Select(x => x.Id));
        Assert.DoesNotContain(latest, item => item.Id == first.Id);
        Assert.Equal(CheckpointKind.Manual, latest[^1].Kind);
        Assert.Equal([CheckpointKind.Automatic, CheckpointKind.Automatic], latest.Take(2).Select(x => x.Kind));
        Assert.Equal(second.Id, latest[0].ParentId);
        Assert.Empty(await Reopen("two").ListAsync());
    }

    [Fact]
    public async Task AutomaticRetentionProtectsRecoveryArchivesEvenAfterTheirAgeThreshold()
    {
        await Service.SetOptionsAsync(new(true, KeepCount: 1, KeepDays: 0, PreRestoreDays: 0, DebounceSeconds: 0));
        var original = await Capture("first");
        await Capture("second");
        Assert.Single(await Service.ListAsync());
        await Assert.ThrowsAsync<FileNotFoundException>(() => Service.DiffAsync(original.Id));
        Write("current");
        var plan = await Service.PreviewRestoreAsync("#1");
        var recovery = await Service.RestoreSelectedAsync(plan, ["note.md"]);
        var head = await Capture("third");
        var after = await Service.TimelineAsync();
        Assert.Equal([head.Id, recovery.Id], after.Select(item => item.Id));
        Assert.Equal(recovery.Id, Assert.Single((await Service.PreviewCleanupAsync()).Remove).Id);
    }

    [Fact]
    public async Task DebounceCoalescesRequestsAcrossInstancesAndReleasesTheWorkspaceLock()
    {
        await Service.SetOptionsAsync(new(Automatic: true, DebounceSeconds: 0.3));
        Write("before");
        var first = new DebounceClock();
        var second = new DebounceClock();
        var pending = WithClock(first).TryAutoSnapshotAsync("first");
        var earlier = await first.WaitForDelayAsync(0.3);
        Write("after");
        var latest = WithClock(second).TryAutoSnapshotAsync("second");
        var later = await second.WaitForDelayAsync(0.3);
        Assert.True(earlier.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
        Assert.Null(await pending);
        Assert.True(later.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
        Assert.NotNull(await latest);
        var captured = Assert.Single(await Service.TimelineAsync());
        Assert.Empty(await Service.DiffAsync(captured.Id));
    }

    [Fact]
    public async Task CompetingAutomaticRequestsWaitForTheLeaseButManualCommandsStillFailFast()
    {
        await Service.SetOptionsAsync(new(Automatic: true, DebounceSeconds: 0));
        Write("overlap");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Reopen("other", new Guard(() =>
        {
            entered.SetResult();
            return release.Task;
        })).SnapshotAsync("under lock");
        Task<CheckpointInfo?> pending;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            pending = Service.TryAutoSnapshotAsync("automatic");
            Assert.False(pending.IsCompleted);
            using var cancel = new CancellationTokenSource();
            var interrupted = Reopen().TryAutoSnapshotAsync("other", cancel.Token);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted);
            await Assert.ThrowsAsync<IOException>(() => Reopen().GetOptionsAsync());
        }
        finally { release.SetResult(); }
        await holder;
        Assert.NotNull(await pending);
        Assert.Single(await Service.ListAsync());
    }

    [Fact]
    public async Task UnchangedDebouncedRequestClearsItsPendingMarker()
    {
        Write("unchanged");
        await Service.SetOptionsAsync(new(Automatic: true, DebounceSeconds: 0.01));
        var first = Assert.IsType<CheckpointInfo>(await Service.TryAutoSnapshotAsync());
        Assert.Null(await Service.TryAutoSnapshotAsync());
        string path = Path.Combine(SessionFolder(first.Id), ".native-checkpoints-v1.json");
        using var settings = System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync(path));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, settings.RootElement.GetProperty("Pending").ValueKind);
    }

    [Fact]
    public async Task DisablingAutomaticModeSupersedesAPendingRequest()
    {
        var settings = await Service.SetOptionsAsync(new(Automatic: true, DebounceSeconds: 0.3));
        var clock = new DebounceClock();
        var pending = WithClock(clock).TryAutoSnapshotAsync("first");
        var timer = await clock.WaitForDelayAsync(0.3);
        await Reopen().SetOptionsAsync(settings with { Automatic = false });
        Assert.True(timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
        Assert.Null(await pending);
        Assert.Empty(await Service.ListAsync());
    }

    private WorkspaceCheckpoints WithClock(DebounceClock clock) => new(Workspace, Storage, "one") { DebounceClock = clock };

    // The timer is armed after publishing the pending request and releasing the workspace lock.
    private sealed class DebounceClock : TimeProvider
    {
        private readonly TaskCompletionSource<(ITimer Timer, TimeSpan Delay)> armed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
            armed.SetResult((timer, dueTime));
            return timer;
        }

        public async Task<ITimer> WaitForDelayAsync(double seconds)
        {
            var (timer, delay) = await armed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TimeSpan.FromSeconds(seconds), delay);
            return timer;
        }
    }

    [Fact]
    public async Task CancellingDebouncedSnapshotCannotPublishAnArchive()
    {
        await Service.SetOptionsAsync(new(Automatic: true, DebounceSeconds: 5));
        Write("before");
        using var cancellation = new CancellationTokenSource();
        var clock = new DebounceClock();
        var pending = WithClock(clock).TryAutoSnapshotAsync("first", cancellation.Token);
        await clock.WaitForDelayAsync(5);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(await Service.ListAsync());
        Assert.Empty(Directory.GetFiles(Storage, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DiscardInvalidSettingsWithoutChangingLatestStoredVersion()
    {
        var original = await Service.SetOptionsAsync(new(Automatic: true, KeepCount: 3));
        CheckpointOptions[] invalid =
        [
            original with { MaxAutomatic = 0 }, original with { MaxAutomatic = 10_001 },
            original with { KeepCount = -1 }, original with { KeepDays = -1 }, original with { PreRestoreDays = 36_501 },
            original with { DebounceSeconds = -0.5 }, original with { DebounceSeconds = double.NaN },
            original with { DebounceSeconds = double.PositiveInfinity }, original with { DebounceSeconds = 301 }
        ];
        foreach (var settings in invalid)
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Service.SetOptionsAsync(settings));
        Assert.Equal(original, await Reopen().GetOptionsAsync());
    }
}
