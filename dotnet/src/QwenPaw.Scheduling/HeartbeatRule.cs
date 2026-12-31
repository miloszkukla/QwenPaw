using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QwenPaw.Scheduling;

public enum HeartbeatTarget { Main, Inbox, Last }

/// <summary>One per-agent check. The host reads HEARTBEAT.md afresh for each occurrence.</summary>
public sealed partial record HeartbeatRule(string Every = "6h", HeartbeatTarget Target = HeartbeatTarget.Main,
    string TimeZoneId = "UTC", TimeOnly? Start = null, TimeOnly? End = null, int TimeoutSeconds = 300)
{
    [GeneratedRegex(@"^(?:(?<h>[0-9]{1,9})h)?(?:(?<m>[0-9]{1,9})m)?(?:(?<s>[0-9]{1,9})s)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Duration();

    public static string JobId(string agentId) => "heartbeat:" + agentId;

    public bool Active(DateTimeOffset time)
    {
        if (Start == null && End == null) return true;
        if (!Start.HasValue || !End.HasValue) throw new ArgumentException("Supply both active hours.");
        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(time, TimeZoneId).DateTime);
        return Start <= End ? local >= Start && local <= End : local >= Start || local <= End;
    }

    public ScheduledJob Create(string agentId, bool enabled, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Every);
        if (!Enum.IsDefined(Target) || TimeoutSeconds is < 1 or > 3600 || Start.HasValue != End.HasValue)
            throw new ArgumentException("Check the heartbeat destination, active hours and timeout (1–3600 seconds).");
        _ = TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);
        JobSchedule schedule;
        var every = Every.Trim();
        if (every.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length == 5)
            schedule = JobSchedule.Cron(every, TimeZoneId);
        else
        {
            var match = Duration().Match(every);
            long Part(string name) => match.Groups[name].Success
                ? long.Parse(match.Groups[name].Value, CultureInfo.InvariantCulture) : 0;
            long seconds = Part("h") * 3600 + Part("m") * 60 + Part("s");
            if (!match.Success || seconds is < 1 or > int.MaxValue)
                throw new ArgumentException("Enter a positive interval like 2h30m or a five-field cron expression.");
            schedule = JobSchedule.Every(now.AddSeconds(seconds), (int)seconds);
        }
        var payload = JsonSerializer.Serialize(new
        {
            AgentId = agentId, Title = "Heartbeat", Prompt = "HEARTBEAT.md", Heartbeat = this
        });
        return new(JobId(agentId), schedule, payload, enabled, TimeoutSeconds);
    }
}
