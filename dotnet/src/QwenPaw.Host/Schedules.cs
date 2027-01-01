using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Runtime;
using QwenPaw.Scheduling;
using QwenPaw.Scroll;

namespace QwenPaw.Host;

public sealed record JobPlan(string AgentId, string Title, string Prompt)
{
    public HeartbeatRule? Heartbeat { get; init; }
    public MemoryRoutine? Memory { get; init; }

    public static JobPlan From(ScheduledJob job) => JsonSerializer.Deserialize<JobPlan>(job.Payload)
        ?? throw new InvalidDataException("This schedule has no task.");
}

public sealed partial class PawHost
{
    public void StartSchedules()
    {
        if (_scheduled != null) return;
        var scheduler = Scheduler;
        _scheduled = Task.Run(() => scheduler.RunAsync(_stop.Token));
        StartSuggestions();
    }

    public ScheduledJob SaveJob(JobPlan plan, JobSchedule schedule, string? id = null, bool enabled = true,
        int timeoutSeconds = 600)
    {
        Agent(plan.AgentId);
        if (plan.Heartbeat != null || id?.StartsWith("heartbeat:", StringComparison.Ordinal) == true)
            throw new ArgumentException("Use the dedicated heartbeat settings for the agent.");
        if (plan.Memory != null || id?.StartsWith("memory:", StringComparison.Ordinal) == true)
            throw new ArgumentException("Use the dedicated memory schedule for the agent.");
        ArgumentException.ThrowIfNullOrWhiteSpace(plan.Title);
        ArgumentException.ThrowIfNullOrWhiteSpace(plan.Prompt);
        if (id != null && Scheduler.ListJobs().FirstOrDefault(j => j.Job.Id == id) is { } existing &&
            JobPlan.From(existing.Job).AgentId != plan.AgentId)
            throw new InvalidOperationException("The schedule belongs to another agent.");
        var job = new ScheduledJob(id ?? Guid.NewGuid().ToString("N"), schedule,
            JsonSerializer.Serialize(plan), enabled, timeoutSeconds);
        Scheduler.Upsert(job);
        return job;
    }

    public IReadOnlyList<JobInfo> Jobs(string agentId) =>
        Scheduler.ListJobs().Where(j => JobPlan.From(j.Job) is { Heartbeat: null, Memory: null } plan && plan.AgentId == agentId).ToArray();

    private async Task ExecuteJobAsync(JobExecution execution, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var job = execution.Job;
        var plan = JobPlan.From(job);
        if (plan.Memory is { } routine)
        {
            if (plan.Heartbeat != null || job.Id != routine.Id(plan.AgentId))
                throw new InvalidDataException("Invalid memory schedule owner.");
            await ExecuteMemoryScheduleAsync(plan.AgentId, routine, token).ConfigureAwait(false);
            return;
        }
        if (plan.Heartbeat is { } heartbeat)
        {
            if (job.Id != HeartbeatRule.JobId(plan.AgentId)) throw new InvalidDataException("Invalid heartbeat owner.");
            await ExecuteHeartbeatAsync(plan.AgentId, heartbeat, token).ConfigureAwait(false);
            return;
        }
        var session = "cron:" + job.Id;
        var chat = Store.FindChat(plan.AgentId, session, "local", "console");
        if (chat == null)
        {
            chat = ChatSpec.Create(plan.AgentId, plan.Title, session, source: "cron") with { GroupId = "cron" };
            Store.SaveChat(chat);
        }
        var run = Runtime.Start(chat.Id, plan.Prompt, options: new(Interactive: false, AllowDelegation: false));
        using var stop = token.Register(() => Runtime.Stop(chat.Id, run.Snapshot.Info.Id));
        var info = await run.Completion.ConfigureAwait(false);
        var messages = Store.Messages(chat.Id, info.Id, limit: 1001).Select(m => m.Message).ToArray();
        var status = info.State.ToString().ToLowerInvariant();
        var reply = messages.LastOrDefault(m => m.Role == Role.Assistant && !m.IsPartial);
        var summary = info.Error ?? (reply == null ? status : TextBounds.Clip(EvictionIndex.VisibleText(reply), 1024));
        Inbox.SaveTrace(plan.AgentId, info.Id, messages, status, info.Error);
        Inbox.Publish(new InboxMessage(plan.AgentId, "cron", job.Id, "cron_finished", status, plan.Title,
            summary, RunId: info.Id, SessionId: chat.SessionId));
        token.ThrowIfCancellationRequested();
        if (info.State != RunState.Completed)
            throw new InvalidOperationException(info.Error ?? $"Task ended with {info.State}.");
    }

    private IEnumerable<ToolBinding> ScheduleTools(ChatSpec chat)
    {
        yield return new(new("list_schedules", "List this agent's scheduled tasks.",
            """{"type":"object","properties":{}}"""), (_, _) =>
        {
            var jobs = Jobs(chat.AgentId).Select(j => new
            {
                j.Job.Id, JobPlan.From(j.Job).Title, j.Job.Enabled, j.NextRunAt
            });
            return Task.FromResult(new ChatMessage(Role.Tool, JsonSerializer.Serialize(jobs)));
        });
        yield return new(new("schedule_task", "Schedule an agent prompt. Use five-field cron or ISO 8601 run_at with offset.",
            """
            {"type":"object","properties":{"title":{"type":"string"},"prompt":{"type":"string"},"cron":{"type":"string"},"timezone":{"type":"string"},"run_at":{"type":"string"}},"required":["title","prompt"]}
            """, RequiresApproval: true), (call, token) =>
        {
            token.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(call.Arguments);
            var obj = doc.RootElement;
            var zone = obj.TryGetProperty("timezone", out var tz) ? UserTimeZone.Resolve(tz.GetString()!).Id : TimeZone.Id;
            var schedule = obj.TryGetProperty("cron", out var cron)
                ? JobSchedule.Cron(cron.GetString()!, zone)
                : JobSchedule.OnceInZone(obj.GetProperty("run_at").GetString()!, zone);
            var job = SaveJob(new(chat.AgentId, obj.GetProperty("title").GetString()!,
                obj.GetProperty("prompt").GetString()!), schedule);
            return Task.FromResult(new ChatMessage(Role.Tool, "Scheduled " + job.Id));
        });
    }
}
