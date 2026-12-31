using System.Globalization;
using System.Text.Json;
using QwenPaw.Scheduling;

namespace QwenPaw.Portability;

public static partial class UpstreamMigration
{
    private static int ImportHeartbeat(Stage stage, JsonElement item, string agentId, JobScheduler scheduler,
        List<string> warnings)
    {
        try
        {
            var zone = "UTC";
            var config = Path.Combine(stage.Scratch, "config.json");
            if (File.Exists(config))
            {
                using var settings = Document(config);
                zone = Field(settings.RootElement, "user_timezone") ?? "UTC";
            }
            if (!Enum.TryParse<HeartbeatTarget>(Field(item, "target") ?? "main", true, out var target))
                throw new InvalidDataException("Unknown heartbeat destination.");
            if (!item.TryGetProperty("activeHours", out var window)) item.TryGetProperty("active_hours", out window);
            TimeOnly? Hour(string key) => window.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null :
                TimeOnly.ParseExact(Field(window, key) ?? "", "HH:mm", CultureInfo.InvariantCulture);
            var rule = new HeartbeatRule(Field(item, "every") ?? "6h", target, zone, Hour("start"), Hour("end"),
                Number(item, "timeoutSeconds") ?? Number(item, "timeout_seconds") ?? 300);
            scheduler.Upsert(rule.Create(agentId, false, DateTimeOffset.UtcNow));
            warnings.Add($"Imported {agentId} heartbeat paused. Review the checklist, time zone and destination before enabling.");
            return 1;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException or
            FormatException or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            warnings.Add($"Skipped invalid heartbeat settings for {agentId}.");
            return 0;
        }
    }

    private static int ImportJobs(string root, string agentId, JobScheduler scheduler, List<string> warnings,
        List<string> included, CancellationToken token)
    {
        var path = Path.Combine(root, "jobs.json");
        if (!File.Exists(path)) return 0;
        using var document = Document(path);
        if (!document.RootElement.TryGetProperty("jobs", out var jobs) ||
            jobs.ValueKind != JsonValueKind.Array || jobs.GetArrayLength() > 10000)
            throw new InvalidDataException("Invalid upstream schedule registry.");
        var ids = new HashSet<string>();
        var ordinal = 0;
        foreach (var job in jobs.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            ordinal++;
            try
            {
                var title = Field(job, "name") ?? $"Imported job {ordinal}";
                var rawId = Field(job, "id") ?? ordinal.ToString(CultureInfo.InvariantCulture);
                var id = "import-" + Transfer.Hash(agentId + "\n" + rawId)[..32];
                var type = Field(job, "task_type") ?? "agent";
                var prompt = type switch
                {
                    "agent" when job.TryGetProperty("request", out var request) &&
                        request.TryGetProperty("input", out var input) => Prompt(input),
                    "text" => Field(job, "text"),
                    _ => null
                };
                if (title.Length is 0 or > 500 || title.Any(char.IsControl) || Credentials.IsMatch(title) ||
                    string.IsNullOrWhiteSpace(prompt) || prompt.Length > 1000000 || Credentials.IsMatch(prompt) ||
                    !job.TryGetProperty("schedule", out var schedule) || ids.Contains(id))
                    throw new InvalidDataException("Invalid or duplicate schedule.");
                var runtime = job.TryGetProperty("runtime", out var options) ? options : default;
                var timeout = Number(runtime, "timeout_seconds") ?? 120;
                var grace = Number(runtime, "misfire_grace_seconds") ?? 600;
                var payload = JsonSerializer.Serialize(new
                {
                    AgentId = agentId,
                    Title = title,
                    Prompt = prompt,
                    UpstreamTaskType = type
                });
                scheduler.Upsert(new ScheduledJob(id, Schedule(schedule), payload, Enabled: false,
                    TimeoutSeconds: timeout, MisfireGraceSeconds: grace));
                ids.Add(id);
                if (type == "text")
                    warnings.Add($"{agentId} job {ordinal} is a paused text reminder. Review it as a model prompt before enabling.");
            }
            catch (Exception ex) when (ex is InvalidDataException or FormatException or ArgumentException or
                InvalidOperationException or TimeZoneNotFoundException or InvalidTimeZoneException or OverflowException)
            {
                warnings.Add($"Skipped {agentId} job {ordinal}. Check its schedule, task type and prompt.");
            }
        }
        if (ids.Count > 0) included.Add("jobs.json");
        return ids.Count;
    }

    private static int? Number(JsonElement item, string key)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(key, out var value) ||
            value.ValueKind == JsonValueKind.Null) return null;
        return value.GetInt32();
    }

    private static string? Prompt(JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.String) return input.GetString();
        if (input.ValueKind != JsonValueKind.Array) return null;
        var parts = new List<string>();
        foreach (var message in input.EnumerateArray())
        {
            if (Field(message, "role") is not (null or "user") || !message.TryGetProperty("content", out var content))
                return null;
            if (content.ValueKind == JsonValueKind.String) parts.Add(content.GetString()!);
            else if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in content.EnumerateArray())
                {
                    if (Field(block, "type") != "text" || Field(block, "text") is not { } text)
                        return null;
                    parts.Add(text);
                }
            }
            else return null;
        }
        return string.Join("\n", parts);
    }

    private static JobSchedule Schedule(JsonElement item)
    {
        var zone = Field(item, "timezone") ?? "UTC";
        if (Field(item, "type") is null or "cron")
        {
            var fields = Field(item, "cron")?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields is not { Length: >= 3 and <= 5 })
                throw new InvalidDataException("Expected 3 to 5 cron fields.");
            return JobSchedule.Cron(string.Join(' ', Enumerable.Repeat("0", 5 - fields.Length).Concat(fields)), zone);
        }
        if (Field(item, "type") != "once" || Field(item, "run_at") is not { } runAt)
            throw new InvalidDataException("Unsupported job schedule.");
        var interval = Number(item, "repeat_every_days");
        var end = interval is null ? "never" : Field(item, "repeat_end_type") ?? "never";
        int? count = end == "count" ? Number(item, "repeat_count")
            ?? throw new InvalidDataException("Missing repeat count.") : null;
        DateTimeOffset? until = end == "until" ? Instant(Field(item, "repeat_until")
            ?? throw new InvalidDataException("Missing repeat date."), zone) : null;
        if (end is not ("never" or "count" or "until")) throw new InvalidDataException("Invalid repeat limit.");
        var first = Instant(runAt, zone);
        return HasZone(runAt) ? JobSchedule.Once(first, interval, count, until)
            : JobSchedule.OnceLocal(first.DateTime, zone, interval, count, until);
    }

    private static bool HasZone(string value) =>
        value.Length > 10 && value.AsSpan(10).IndexOfAny('Z', '+', '-') >= 0;

    private static DateTimeOffset Instant(string value, string timeZone)
    {
        if (HasZone(value))
            return DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.None);
        var wall = DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.None);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        if (wall.Kind != DateTimeKind.Unspecified || zone.IsAmbiguousTime(wall) || zone.IsInvalidTime(wall))
            throw new InvalidDataException("The schedule needs an explicit UTC offset.");
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }
}
