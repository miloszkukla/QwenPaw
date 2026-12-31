using System.Globalization;
using Microsoft.AspNetCore.Routing;
using QwenPaw.Host;
using QwenPaw.Scheduling;

namespace QwenPaw.ManagementApi;

public sealed partial class DesktopApi
{
    private void Schedules(RouteGroupBuilder group)
    {
        const string jobs = "/cron/jobs";
        const string item = jobs + "/{jobId}";
        Map(group, "GET", "/cron/dispatch-targets", _ => new { channels = new[] { "console" }, items = Array.Empty<object>() });
        Map(group, "GET", jobs, call => _host.Jobs(call.AgentId).Select(i => Spec(i.Job)).ToArray());
        Map(group, "POST", jobs, call => SaveJob(call, null));
        Map(group, "PUT", item, call => SaveJob(call, Job(call)));
        Map(group, "GET", item, call =>
        {
            var info = Job(call);
            return new { spec = Spec(info.Job), state = State(info) };
        });
        Map(group, "GET", item + "/state", call => State(Job(call)));
        Map(group, "GET", item + "/history", call => _host.Scheduler.GetHistory(Job(call).Job.Id).Select(History).ToArray());
        Map(group, "POST", item + "/pause", call =>
        {
            call.Body.Only();
            _host.Scheduler.Pause(Job(call).Job.Id);
            return new { paused = true };
        });
        Map(group, "POST", item + "/resume", call =>
        {
            call.Body.Only("confirm");
            var job = Job(call);
            call.Confirm();
            _host.Scheduler.Resume(job.Job.Id);
            return new { resumed = true };
        });
        Map(group, "DELETE", item, call =>
        {
            call.Body.Only("confirm");
            var job = Job(call);
            call.Confirm();
            return new { deleted = _host.Scheduler.Delete(job.Job.Id) };
        });
        MapAsync(group, "POST", item + "/run", call => RunJob(call, Job(call)));

        const string heartbeat = "/config/heartbeat";
        Map(group, "GET", heartbeat, call => Heartbeat(_host.Heartbeat(call.AgentId)));
        Map(group, "PUT", heartbeat, SaveHeartbeat);
        MapAsync(group, "POST", heartbeat + "/run", call =>
        {
            var job = _host.Heartbeat(call.AgentId) ?? throw new KeyNotFoundException();
            if (JobPlan.From(job.Job).Heartbeat?.Target == HeartbeatTarget.Last)
                throw new Rejected(403, "Use a local heartbeat target.");
            return RunJob(call, job);
        });
    }

    private JobInfo Job(Call call) => _host.Jobs(call.AgentId).SingleOrDefault(i => i.Job.Id == call.Route("jobId"))
        ?? throw new KeyNotFoundException();

    private async Task<object?> RunJob(Call call, JobInfo job)
    {
        call.Body.Only("confirm");
        call.Confirm();
        if (job.Running != null) throw new InvalidOperationException();
        await _host.Scheduler.RunNowAsync(job.Job.Id, call.Token);
        return new { started = true };
    }

    private static object State(JobInfo info) => new
    {
        info.NextRunAt,
        last_run_at = (info.Running ?? info.LastRun)?.StartedAt,
        last_status = (info.Running ?? info.LastRun)?.Status,
        last_error = info.LastRun?.Error == null ? null : "See local task history."
    };

    private static object History(JobRun run) => new
    {
        run_at = run.StartedAt,
        run.Status,
        run.Trigger,
        run.FinishedAt,
        error = run.Error == null ? null : "See local task history."
    };

    private static object Spec(ScheduledJob job)
    {
        var plan = JobPlan.From(job);
        var schedule = job.Schedule;
        return new
        {
            job.Id,
            name = Display(plan.Title),
            job.Enabled,
            schedule = new
            {
                type = schedule.Expression != null ? "cron" : "once",
                cron = schedule.Expression,
                timezone = schedule.TimeZoneId,
                schedule.RunAt,
                schedule.RepeatEveryDays,
                repeat_end_type = schedule.RepeatEveryDays == null ? null :
                    schedule.RepeatCount != null ? "count" : schedule.RepeatUntil != null ? "until" : "never",
                schedule.RepeatCount,
                schedule.RepeatUntil
            },
            task_type = "agent",
            request = new { input = Display(plan.Prompt) },
            dispatch = new { channel = "console", type = "channel", target = new { user_id = "local", session_id = "cron:" + job.Id } },
            save_result_to_inbox = true,
            runtime = new { job.TimeoutSeconds, tool_safety = true }
        };
    }

    private object SaveJob(Call call, JobInfo? existing)
    {
        var body = call.Body;
        body.Only("id", "name", "enabled", "schedule", "task_type", "request", "dispatch", "runtime",
            "save_result_to_inbox", "confirm");
        if (body.Text("id") is { } id && id != existing?.Job.Id) throw new Rejected(400, "Invalid job ID.");
        var enabled = body.Flag("enabled") ?? existing?.Job.Enabled ?? false;
        if (existing != null || enabled) call.Confirm();
        if (body.Text("task_type") is not (null or "agent") || body.Flag("save_result_to_inbox") == false)
            throw new Rejected(400, "Only local agent tasks with inbox results are supported.");
        var request = body.Object("request") ?? throw new Rejected(400, "Provide request.input.");
        request.Only("input");
        if (body.Object("dispatch") is { } dispatch)
        {
            dispatch.Only("type", "channel", "target");
            var target = dispatch.Object("target");
            target?.Only("user_id", "session_id");
            if (dispatch.Text("channel") != "console" || dispatch.Text("type") is not (null or "channel") ||
                target?.Text("user_id") is not (null or "local") ||
                target?.Text("session_id") is { } session && (existing == null || session != "cron:" + existing.Job.Id))
                throw new Rejected(403, "Schedules can deliver only to their own local conversation.");
        }
        var runtime = body.Object("runtime") ?? Payload.Empty;
        runtime.Only("timeout_seconds", "tool_safety");
        if (runtime.Flag("tool_safety") == false) throw new Rejected(403, "Tool safeguards cannot be disabled.");
        var plan = new JobPlan(call.AgentId, body.Need("name", 256), request.Prompt());
        if (plan.Title.Any(char.IsControl) || Protected(plan.Title) || Protected(plan.Prompt))
            throw new Rejected(400, "Use a plain title and a prompt without embedded credentials.");
        var schedule = Schedule(body.Object("schedule") ?? throw new Rejected(400, "Provide a schedule."));
        return Spec(_host.SaveJob(plan, schedule, existing?.Job.Id, enabled,
            runtime.Number("timeout_seconds") ?? existing?.Job.TimeoutSeconds ?? 600));
    }

    private static JobSchedule Schedule(Payload input)
    {
        input.Only("type", "cron", "timezone", "run_at", "repeat_every_days", "repeat_count", "repeat_until", "repeat_end_type");
        var zone = input.Text("timezone", 128) ?? "UTC";
        var type = input.Text("type") ?? "cron";
        var days = input.Number("repeat_every_days");
        var count = input.Number("repeat_count");
        var until = input.Text("repeat_until", 48);
        var end = input.Text("repeat_end_type");
        if (type == "cron" && input.Text("run_at") == null && days == null && count == null && until == null && end == null)
            return JobSchedule.Cron(input.Need("cron"), zone);
        if (type != "once" || input.Text("cron") != null ||
            end != null && end != (count != null ? "count" : until != null ? "until" : "never"))
            throw new Rejected(400, "Invalid schedule type or repeat limit.");
        var run = input.Need("run_at", 48);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(zone);
        DateTimeOffset? stop = until == null ? null : Instant(until, timeZone);
        if (!HasOffset(run)) return JobSchedule.OnceLocal(WallTime(run), zone, days, count, stop);
        var instant = Instant(run, timeZone);
        if (timeZone.Equals(TimeZoneInfo.Utc)) return JobSchedule.Once(instant, days, count, stop);
        var wall = TimeZoneInfo.ConvertTime(instant, timeZone).DateTime;
        if (days == null && timeZone.IsAmbiguousTime(wall)) return JobSchedule.Once(instant);
        return JobSchedule.OnceLocal(wall, zone, days, count, stop);
    }

    private static bool HasOffset(string value) => value.EndsWith('Z') ||
        value.Length >= 6 && value[^6] is '+' or '-' && value[^3] == ':';

    private static DateTime WallTime(string value) => DateTime.ParseExact(value,
        ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"],
        CultureInfo.InvariantCulture, DateTimeStyles.None);

    private static DateTimeOffset Instant(string value, TimeZoneInfo zone)
    {
        if (HasOffset(value)) return DateTimeOffset.ParseExact(value,
            ["yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
            CultureInfo.InvariantCulture, DateTimeStyles.None);
        var time = WallTime(value);
        if (zone.IsInvalidTime(time) || zone.IsAmbiguousTime(time)) throw new FormatException();
        return new DateTimeOffset(time, zone.GetUtcOffset(time));
    }
}
