using System.Globalization;
using QwenPaw.Host;
using QwenPaw.Scheduling;

namespace QwenPaw.ManagementApi;

public sealed partial class DesktopApi
{
    private object Heartbeat(JobInfo? job)
    {
        var rule = job == null ? new HeartbeatRule(TimeZoneId: _host.TimeZone.Id) : JobPlan.From(job.Job).Heartbeat!;
        return new Dictionary<string, object?>
        {
            ["enabled"] = job?.Job.Enabled == true,
            ["every"] = rule.Every,
            ["target"] = rule.Target.ToString().ToLowerInvariant(),
            ["timezone"] = rule.TimeZoneId,
            ["timeoutSeconds"] = rule.TimeoutSeconds,
            ["activeHours"] = rule.Start == null ? null : new
            {
                start = rule.Start?.ToString("HH:mm", CultureInfo.InvariantCulture),
                end = rule.End?.ToString("HH:mm", CultureInfo.InvariantCulture)
            }
        };
    }

    private object SaveHeartbeat(Call call)
    {
        var body = call.Body;
        body.Only("enabled", "every", "target", "timezone", "timeoutSeconds", "timeout_seconds", "activeHours",
            "active_hours", "confirm");
        if (body.Has("timeoutSeconds") && body.Has("timeout_seconds") || body.Has("activeHours") && body.Has("active_hours"))
            throw new Rejected(400, "Specify each heartbeat setting only once.");
        var previous = _host.Heartbeat(call.AgentId);
        var prior = previous == null ? new HeartbeatRule(TimeZoneId: _host.TimeZone.Id) : JobPlan.From(previous.Job).Heartbeat!;
        var enabled = body.Flag("enabled") ?? previous?.Job.Enabled ?? false;
        if (enabled) call.Confirm();
        var target = body.Text("target") switch
        {
            null => prior.Target,
            "main" => HeartbeatTarget.Main,
            "inbox" => HeartbeatTarget.Inbox,
            "last" when !enabled && prior.Target == HeartbeatTarget.Last => HeartbeatTarget.Last,
            _ => throw new Rejected(403, "Use a local heartbeat target.")
        };
        if (enabled && target == HeartbeatTarget.Last) throw new Rejected(403, "Use a local heartbeat target.");
        var hours = body.Object("activeHours") ?? body.Object("active_hours");
        hours?.Only("start", "end");
        bool updateHours = body.Has("activeHours") || body.Has("active_hours");
        TimeOnly? Time(string name) => hours == null ? null :
            TimeOnly.ParseExact(hours.Need(name, 5), "HH:mm", CultureInfo.InvariantCulture);
        var rule = new HeartbeatRule(body.Text("every", 256) ?? prior.Every, target,
            body.Text("timezone", 128) ?? prior.TimeZoneId, updateHours ? Time("start") : prior.Start,
            updateHours ? Time("end") : prior.End,
            body.Number("timeoutSeconds") ?? body.Number("timeout_seconds") ?? prior.TimeoutSeconds);
        _host.SaveHeartbeat(call.AgentId, rule, enabled);
        return Heartbeat(_host.Heartbeat(call.AgentId));
    }
}
