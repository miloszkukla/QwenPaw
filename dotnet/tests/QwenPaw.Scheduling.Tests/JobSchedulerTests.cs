using Xunit;

namespace QwenPaw.Scheduling.Tests;

public sealed class JobSchedulerTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-03-02T13:59:30Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("qwenpaw-scheduler-");
    private string State => Path.Combine(_root.FullName, "state.json");

    private JobScheduler Open(Func<JobExecution, CancellationToken, Task>? execute = null) =>
        new(State, execute ?? ((_, _) => Task.CompletedTask), _clock);

    private ScheduledJob Once(string id = "once") => new(id, JobSchedule.Once(_clock.Now), "payload");

    [Fact]
    public async Task OnceIsConsumedExactlyOnceAcrossReopenAndIdenticalUpsert()
    {
        int calls = 0;
        var job = Once();
        using (var scheduler = Open((_, _) => { calls++; return Task.CompletedTask; }))
        {
            scheduler.Upsert(job);
            await scheduler.RunDueAsync();
        }

        using var restarted = Open((_, _) => { calls++; return Task.CompletedTask; });
        restarted.Upsert(job);
        await restarted.RunDueAsync();
        Assert.Equal(1, calls);
        Assert.Null(Assert.Single(restarted.ListJobs()).NextRunAt);
        Assert.Equal(JobStatus.Success, Assert.Single(restarted.GetHistory(job.Id)).Status);
    }

    [Fact]
    public async Task InterruptedClaimIsRecoveredWithoutRedispatch()
    {
        var copy = Path.Combine(_root.FullName, "interrupted.json");
        using (var scheduler = Open((_, _) =>
        {
            File.Copy(State, copy);
            return Task.CompletedTask;
        }))
        {
            scheduler.Upsert(Once());
            await scheduler.RunDueAsync();
        }
        int calls = 0;
        using var restarted = new JobScheduler(copy, (_, _) => { calls++; return Task.CompletedTask; }, _clock);
        await restarted.RunDueAsync();
        Assert.Equal(0, calls);
        Assert.Null(Assert.Single(restarted.ListJobs()).Running);
        Assert.Equal(JobStatus.Cancelled, Assert.Single(restarted.GetHistory("once")).Status);
    }

    [Fact]
    public async Task ZonedCronCoalescesAndAdvancesAfterRestart()
    {
        using (var scheduler = Open())
        {
            scheduler.Upsert(new ScheduledJob("daily", JobSchedule.Cron("0 9 * * 1-5", "America/New_York"), "report"));
            Assert.Equal(DateTimeOffset.Parse("2026-03-02T14:00:00Z"), Assert.Single(scheduler.ListJobs()).NextRunAt);
        }
        _clock.Now = DateTimeOffset.Parse("2026-03-09T13:00:05Z");
        JobExecution? execution = null;
        using var restarted = Open((run, _) => { execution = run; return Task.CompletedTask; });
        await restarted.RunDueAsync();
        await restarted.RunDueAsync();
        Assert.NotNull(execution);
        Assert.Equal("report", execution.Job.Payload);
        Assert.Equal(JobTrigger.Scheduled, execution.Trigger);
        Assert.Equal(DateTimeOffset.Parse("2026-03-09T13:00:00Z"), execution.ScheduledAt);
        Assert.Equal(DateTimeOffset.Parse("2026-03-10T13:00:00Z"), Assert.Single(restarted.ListJobs()).NextRunAt);
        Assert.Single(restarted.GetHistory("daily"));
    }

    [Fact]
    public async Task GraceSkipsLateJobAndRepeatCountIncludesInitialRun()
    {
        int calls = 0;
        using var scheduler = Open((_, _) => { calls++; return Task.CompletedTask; });
        scheduler.Upsert(new ScheduledJob("repeat", JobSchedule.Once(_clock.Now, 2, 3), "repeat"));
        _clock.Now = _clock.Now.AddDays(2).AddMinutes(11);
        await scheduler.RunDueAsync();
        Assert.Equal(0, calls);
        Assert.Equal(JobStatus.Skipped, Assert.Single(scheduler.GetHistory("repeat")).Status);
        _clock.Now = _clock.Now.AddDays(2).AddMinutes(-11);
        await scheduler.RunDueAsync();
        Assert.Equal(1, calls);
        Assert.Null(Assert.Single(scheduler.ListJobs()).NextRunAt);
        Assert.Equal(JobStatus.Success, scheduler.GetHistory("repeat")[0].Status);
    }

    [Fact]
    public async Task PausedJobCanBeTriggeredManuallyWithoutLosingItsCursor()
    {
        using (var scheduler = Open())
        {
            scheduler.Upsert(Once());
            scheduler.Pause("once");
        }
        using var reopened = Open();
        await reopened.RunDueAsync();
        Assert.Empty(reopened.GetHistory("once"));
        await reopened.RunNowAsync("once");
        Assert.Equal(JobTrigger.Manual, Assert.Single(reopened.GetHistory("once")).Trigger);
        reopened.Resume("once");
        await reopened.RunDueAsync();
        Assert.Equal(JobTrigger.Scheduled, reopened.GetHistory("once")[0].Trigger);
        Assert.True(reopened.Delete("once"));
        Assert.False(reopened.Delete("once"));
        Assert.Throws<KeyNotFoundException>(() => reopened.GetHistory("once"));
    }

    [Fact]
    public async Task OverlapIsSkippedAndCallerCancellationPersists()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        using (var scheduler = Open(async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }))
        {
            scheduler.Upsert(Once());
            var active = scheduler.RunNowAsync("once", stop.Token);
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await scheduler.RunDueAsync();
                Assert.Equal(JobStatus.Skipped, Assert.Single(scheduler.GetHistory("once")).Status);
                Assert.NotNull(Assert.Single(scheduler.ListJobs()).Running);
            }
            finally
            {
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
            }
        }

        using var restarted = Open();
        Assert.Equal(JobStatus.Cancelled, restarted.GetHistory("once")[0].Status);
        Assert.Null(Assert.Single(restarted.ListJobs()).Running);
    }

    [Fact]
    public async Task CallbackCancellationDoesNotStopSubsequentPolls()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var scheduler = Open((execution, _) =>
        {
            if (execution.Job.Id == "cancel")
                throw new OperationCanceledException();
            delivered.TrySetResult();
            return Task.CompletedTask;
        });
        scheduler.Upsert(Once("cancel"));
        var loop = scheduler.RunAsync(stop.Token);
        scheduler.Upsert(Once("other"));
        try
        {
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(JobStatus.Cancelled, Assert.Single(scheduler.GetHistory("cancel")).Status);
            Assert.False(loop.IsCompleted);
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
        }
    }

    [Fact]
    public async Task TimeoutCancelsCallbackAndRecordsError()
    {
        using var scheduler = Open((_, token) => Task.Delay(Timeout.Infinite, token));
        scheduler.Upsert(Once() with { TimeoutSeconds = 1 });
        await scheduler.RunDueAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var run = Assert.Single(scheduler.GetHistory("once"));
        Assert.Equal(JobStatus.Error, run.Status);
        Assert.Contains("Timed out", run.Error);
    }

    [Fact]
    public async Task FailureIsRecordedAndHistoryIsBoundedNewestFirst()
    {
        using var scheduler = Open((_, _) => throw new InvalidOperationException("Delivery failed"));
        scheduler.Upsert(Once());
        for (int i = 0; i < 51; i++)
        {
            _clock.Now = _clock.Now.AddSeconds(1);
            await scheduler.RunNowAsync("once");
        }

        var history = scheduler.GetHistory("once");
        Assert.Equal(50, history.Count);
        Assert.Equal(JobStatus.Error, history[0].Status);
        Assert.Equal("Delivery failed", history[0].Error);
        Assert.Equal(_clock.Now, history[0].StartedAt);
        Assert.Equal(_clock.Now.AddSeconds(-49), history[^1].StartedAt);
    }

    [Fact]
    public void SingleOwnerAndInvalidReplacementPreserveExistingJob()
    {
        using var scheduler = Open();
        scheduler.Upsert(Once());
        Assert.Throws<IOException>(() => Open());
        Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.Upsert(Once() with { TimeoutSeconds = 0 }));
        Assert.Equal(Once(), Assert.Single(scheduler.ListJobs()).Job);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
