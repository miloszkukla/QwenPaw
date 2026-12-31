namespace QwenPaw.Scheduling;

/// <summary>Payload is supplied by the host. Store references to secrets rather than credentials.</summary>
public sealed record ScheduledJob(string Id, JobSchedule Schedule, string Payload, bool Enabled = true,
    int TimeoutSeconds = 120, int MisfireGraceSeconds = 600)
{
    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Id);
        ArgumentNullException.ThrowIfNull(Schedule);
        ArgumentNullException.ThrowIfNull(Payload);
        if (TimeoutSeconds is < 1 or > 4294967)
            throw new ArgumentOutOfRangeException(nameof(TimeoutSeconds));
        if (MisfireGraceSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(MisfireGraceSeconds));
    }
}

public enum JobTrigger { Scheduled, Manual }
public enum JobStatus { Running, Success, Error, Cancelled, Skipped }

public sealed class SkipJobException(string reason) : Exception(reason);

public sealed record JobExecution(ScheduledJob Job, JobTrigger Trigger, DateTimeOffset ScheduledAt);

public sealed record JobRun(JobTrigger Trigger, DateTimeOffset ScheduledAt, DateTimeOffset StartedAt,
    JobStatus Status, DateTimeOffset? FinishedAt = null, string? Error = null);

public sealed record JobInfo(ScheduledJob Job, DateTimeOffset? NextRunAt, JobRun? Running, JobRun? LastRun);

internal sealed record StoredJob(ScheduledJob Job, DateTimeOffset? NextRunAt, JobRun? Running, JobRun[] History)
{
    internal StoredJob Append(JobRun run) => this with { History = [run, .. History.Take(49)] };
}
