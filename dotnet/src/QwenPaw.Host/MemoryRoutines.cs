using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Inbox;
using QwenPaw.Memory;
using QwenPaw.Runtime;
using QwenPaw.Scheduling;
using QwenPaw.Workspace;

namespace QwenPaw.Host;

public enum MemoryRoutineKind { Dream, Papers, Finance }

public sealed record MemoryRoutine(MemoryRoutineKind Kind, AutoResourceOptions Options, string? Hint = null)
{
    [JsonIgnore]
    public string Name => Kind switch
    {
        MemoryRoutineKind.Dream => "Auto-Dream",
        MemoryRoutineKind.Papers => "Daily Paper",
        MemoryRoutineKind.Finance => "Auto Fin",
        _ => throw new ArgumentException("Choose a known memory task.")
    };

    internal string Id(string agentId) => $"memory:{agentId}:{Kind}";

    public void Validate()
    {
        if (!Enum.IsDefined(Kind)) throw new ArgumentException("Choose a known memory task.");
        ArgumentNullException.ThrowIfNull(Options);
        Options.Validate();
        if (Kind != MemoryRoutineKind.Dream && !Options.Enabled)
            throw new ArgumentException("Enable this public resource before retrieving it.");
        if (Hint != null && (Kind != MemoryRoutineKind.Dream || Hint.Length > 1000 || WorkspaceService.ContainsCredentials(Hint)))
            throw new ArgumentException("Only Auto-Dream accepts a short hint without credentials.");
        if (Kind != MemoryRoutineKind.Papers && Options.UseHfMirror)
            throw new ArgumentException("Only Daily Paper can use a Hugging Face mirror.");
        if (Kind == MemoryRoutineKind.Dream && (Options.Force || Options.Topics.Length != 0))
            throw new ArgumentException("Use an Auto-Dream hint instead of resource filters.");
    }
}

public sealed record MemoryRun(DateOnly Date, string[] Changes, IReadOnlyList<ResourceEvidence> Evidence,
    string? DigestPath, string? Reason, int Failed = 0)
{
    [JsonIgnore]
    public string Summary => Reason ?? (DigestPath == null ? $"Updated {Changes.Length} digest topics. {Failed} inputs failed."
        : $"Updated {Changes.Length} files from {Evidence.Count} sources. Open {DigestPath}.");
}

public sealed partial class PawHost
{
    public JobInfo? MemorySchedule(string agentId, MemoryRoutineKind kind)
    {
        var owner = Agent(agentId).Id;
        return Scheduler.ListJobs().SingleOrDefault(info => info.Job.Id == $"memory:{owner}:{kind}" &&
            JobPlan.From(info.Job) is { Memory: { } plan } entry && entry.AgentId == owner && plan.Kind == kind);
    }

    public ScheduledJob SaveMemorySchedule(string agentId, MemoryRoutine routine, JobSchedule schedule, bool enabled)
    {
        var id = Agent(agentId).Id;
        routine.Validate();
        if (routine.Options.Force)
            throw new ArgumentException("Force is available only for one-time imports.");
        var plan = new JobPlan(id, routine.Name, routine.Name) { Memory = routine };
        var job = new ScheduledJob(routine.Id(id), schedule, JsonSerializer.Serialize(plan), enabled, TimeoutSeconds: 600);
        Scheduler.Upsert(job);
        return job;
    }

    public async Task<MemoryRun> RunMemoryAsync(string agentId, MemoryRoutine routine, DateOnly? date = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        routine.Validate();
        var id = Agent(agentId).Id;
        using var lease = WorkspaceLease.Acquire(Root, id);
        var memory = Memory(id, routine.Options.UseSummarizer);
        if (routine.Kind == MemoryRoutineKind.Dream)
        {
            var day = date ?? DateOnly.FromDateTime(DateTime.Now);
            var dream = await memory.AutoDreamAsync(day, routine.Hint, token).ConfigureAwait(false);
            return new(day, dream.Changes.Select(item => item.Path).ToArray(), [], null, null, dream.Failures.Count);
        }
        var when = date ?? MemoryService.CurrentAutoFinDay;
        var report = routine.Kind == MemoryRoutineKind.Papers
            ? await memory.DailyPaperAsync(when, routine.Options, token).ConfigureAwait(false)
            : await memory.AutoFinAsync(when, routine.Options, token).ConfigureAwait(false);
        return new(when, report.Changes.Select(item => item.Path).ToArray(), report.Evidence,
            report.DigestPath, report.Reason);
    }

    private async Task ExecuteMemoryScheduleAsync(string agentId, MemoryRoutine routine, CancellationToken token)
    {
        MemoryRun result;
        try { result = await RunMemoryAsync(agentId, routine, token: token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Inbox.Publish(new InboxMessage(agentId, "memory", routine.Id(agentId), "memory_finished",
                "error", routine.Name, "The memory task failed. Review its schedule history before retrying.", "error"));
            throw;
        }
        var status = result.Failed > 0 ? "error" : result.Reason != null ? "skipped" : "success";
        Inbox.Publish(new InboxMessage(agentId, "memory", routine.Id(agentId), "memory_finished",
            status, routine.Name, result.Summary, result.Failed > 0 ? "error" : "info"));
        if (result.Failed > 0) throw new InvalidOperationException(result.Summary);
        if (result.Reason != null) throw new SkipJobException(result.Reason);
    }
}
