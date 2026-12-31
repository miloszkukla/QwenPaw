namespace QwenPaw.Scheduling;

/// <summary>
/// Single-owner local scheduler. A scheduled occurrence is consumed before dispatch.
/// The host callback must honor cancellation and report failures by throwing.
/// </summary>
public sealed class JobScheduler : IDisposable
{
    private readonly Lock _gate = new();
    private readonly JobStore _store;
    private readonly Func<JobExecution, CancellationToken, Task> _execute;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _stop = new();
    private bool _disposed;
    private int _active;

    public JobScheduler(string stateFile, Func<JobExecution, CancellationToken, Task> execute,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _execute = execute;
        _clock = clock ?? TimeProvider.System;
        _store = new JobStore(stateFile, _clock.GetUtcNow());
    }

    public IReadOnlyList<JobInfo> ListJobs()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _store.Jobs.Select(s => new JobInfo(s.Job, s.Job.Enabled ? s.NextRunAt : null,
                s.Running, s.History.FirstOrDefault())).ToArray();
        }
    }

    public IReadOnlyList<JobRun> GetHistory(string id)
    {
        lock (_gate)
            return Get(id).History.ToArray();
    }

    private StoredJob Get(string id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _store.Find(id) ?? throw new KeyNotFoundException($"Unknown job '{id}'.");
    }

    /// <summary>Replacing a payload keeps the current cursor. Change the schedule to rearm a finished job.</summary>
    public void Upsert(ScheduledJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        job.Validate();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var prior = _store.Find(job.Id);
            var schedule = job.Schedule;
            var next = prior?.Job.Schedule == schedule ? prior.NextRunAt
                : schedule.RunAt ?? schedule.NextAfter(_clock.GetUtcNow());
            if ((schedule.Expression != null || schedule.RepeatEverySeconds != null) && job.Enabled && prior?.Job.Enabled == false)
                next = schedule.NextAfter(_clock.GetUtcNow());
            _store.Update(new StoredJob(job, next, prior?.Running, prior?.History ?? []));
        }
    }

    public void Pause(string id)
    {
        lock (_gate)
            Upsert(Get(id).Job with { Enabled = false });
    }

    public void Resume(string id)
    {
        lock (_gate)
            Upsert(Get(id).Job with { Enabled = true });
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var entry = _store.Find(id);
            if (entry == null)
                return false;
            if (entry.Running != null)
                throw new InvalidOperationException("Wait for the running job to finish before deleting it.");
            _store.Delete(id);
            return true;
        }
    }

    /// <summary>Manual runs are allowed while paused and do not consume a scheduled occurrence.</summary>
    public Task RunNowAsync(string id, CancellationToken cancellationToken = default) =>
        ExecuteAsync(id, JobTrigger.Manual, cancellationToken);

    /// <summary>Scan once, coalescing overdue occurrences to the latest slot for each job.</summary>
    public Task RunDueAsync(CancellationToken cancellationToken = default)
    {
        string[] ids;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            var now = _clock.GetUtcNow();
            ids = _store.Jobs.Where(s => s.Job.Enabled && s.NextRunAt <= now).Select(s => s.Job.Id).ToArray();
        }
        return Task.WhenAll(ids.Select(id => ExecuteAsync(id, JobTrigger.Scheduled, cancellationToken)));
    }

    /// <summary>Poll once per second without delaying unrelated jobs behind a long callback.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var lifetime = Link(cancellationToken);
        var pending = new List<Task>();
        try
        {
            while (true)
            {
                pending.Add(RunDueAsync(lifetime.Token));
                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    if (pending[i].IsCompleted)
                    {
                        await pending[i].ConfigureAwait(false);
                        pending.RemoveAt(i);
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(1), _clock, lifetime.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }

    private CancellationTokenSource Link(CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            return CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        }
    }

    private async Task ExecuteAsync(string id, JobTrigger trigger, CancellationToken cancellationToken)
    {
        using var lifetime = Link(cancellationToken);
        ScheduledJob job;
        JobRun run;
        lock (_gate)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            var now = _clock.GetUtcNow();
            var entry = _store.Find(id);
            var scheduledAt = now;
            if (trigger == JobTrigger.Scheduled)
            {
                // A concurrent scan, pause, or edit may already have changed the cursor.
                if (entry == null || !entry.Job.Enabled || !(entry.NextRunAt <= now))
                    return;
                var due = entry.Job.Schedule.Due(now);
                scheduledAt = due.Latest;
                entry = entry with { NextRunAt = due.Next };
            }
            else if (entry == null)
            {
                throw new KeyNotFoundException($"Unknown job '{id}'.");
            }

            job = entry.Job;
            run = new JobRun(trigger, scheduledAt, now, JobStatus.Running);
            if (entry.Running != null || now - scheduledAt > TimeSpan.FromSeconds(job.MisfireGraceSeconds))
            {
                _store.Update(entry.Append(run with
                {
                    Status = JobStatus.Skipped,
                    FinishedAt = now,
                    Error = entry.Running != null ? "Job already running." : "Misfire grace period exceeded."
                }));
                return;
            }

            _store.Update(entry with { Running = run });
            _active++;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(job.TimeoutSeconds), _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, timeout.Token);
            try
            {
                await Task.Yield();
                linked.Token.ThrowIfCancellationRequested();
                await _execute(new JobExecution(job, trigger, run.ScheduledAt), linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                run = run with { Status = JobStatus.Success };
            }
            catch (SkipJobException ex)
            {
                run = run with { Status = JobStatus.Skipped, Error = ex.Message };
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !lifetime.IsCancellationRequested)
            {
                run = run with { Status = JobStatus.Error, Error = $"Timed out after {job.TimeoutSeconds}s." };
            }
            catch (OperationCanceledException)
            {
                run = run with { Status = JobStatus.Cancelled, Error = "Job cancelled." };
                if (lifetime.IsCancellationRequested)
                    throw;
            }
            catch (Exception ex)
            {
                run = run with { Status = JobStatus.Error, Error = ex.Message };
            }
        }
        finally
        {
            lock (_gate)
            {
                try
                {
                    var current = _store.Find(id)!;
                    _store.Update(current.Append(run with { FinishedAt = _clock.GetUtcNow() }) with { Running = null });
                }
                finally
                {
                    if (--_active == 0 && _disposed)
                        _store.Dispose();
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_active == 0)
                _store.Dispose();
        }
        try
        {
            _stop.Cancel();
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
