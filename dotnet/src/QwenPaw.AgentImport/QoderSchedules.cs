using System.Globalization;
using System.Text.Json;

namespace QwenPaw.AgentImport;

internal static partial class QoderReader
{
    private const string Store = "globalStorage/aicoding.aicoding-agent/schedule/";
    private static readonly string[] Days = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

    private static void ReadSchedules(ImportScan scan, SourceTree data)
    {
        // Even a damaged v2 store supersedes v1. Falling back could revive a removed task.
        int version = data.Exists(Store + "tasks.v2.json") ? 2 : 1;
        string path = Store + (version == 2 ? "tasks.v2.json" : "tasks.v1.json");
        if (!data.Exists(path)) return;
        try
        {
            if (data.Text(path, 32 << 20) is not { } json) throw new JsonException();
            using var store = JsonDocument.Parse(json, Strict);
            var root = store.RootElement;
            var tasks = Field(root, "tasks");
            if (Integer(Field(root, "version")) != version ||
                tasks.ValueKind != JsonValueKind.Array || tasks.GetArrayLength() > 5_000 ||
                version == 2 && Field(root, "runs").ValueKind != JsonValueKind.Array) throw new JsonException();
            HashSet<string> ids = new(StringComparer.Ordinal);
            foreach (var task in tasks.EnumerateArray())
            {
                scan.Token.ThrowIfCancellationRequested();
                string? id = Text(task, "id")?.Trim();
                if (id == null || !ValidId(id) || !ids.Add(id))
                {
                    scan.Warn("Skipped a Qoder schedule with an invalid or repeated identifier.");
                    continue;
                }
                if (Present(Field(task, "deletedAt")) || Present(Field(task, "cancelledAt"))) continue;
                var status = Text(task, "status")?.Trim().ToLowerInvariant();
                var lifecycle = version == 2 ? Text(task, "lifecycle")?.Trim().ToLowerInvariant() : null;
                if (string.IsNullOrEmpty(lifecycle) ? status != "pending" : lifecycle is not ("active" or "paused"))
                    continue;

                var prompt = Text(task, "prompt");
                if (string.IsNullOrWhiteSpace(prompt)) prompt = Text(Field(task, "payload"), "message");
                if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 20_000 ||
                    prompt.Any(c => char.GetUnicodeCategory(c) == UnicodeCategory.Format ||
                        char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
                {
                    scan.Warn("Skipped a Qoder schedule with an absent, unsafe or oversized instruction.");
                    continue;
                }
                var title = Title(Text(task, "title")) ?? Title("Qoder schedule " + id)!;
                var schedule = version == 2 ? Field(task, "schedule") : default;
                string? name = Text(schedule, "timezone");
                if (string.IsNullOrWhiteSpace(name)) name = Text(task, "timezone");
                var zone = Zone(name?.Trim());
                var timing = zone == null ? null : Timing(version == 1 ? task : schedule, version, zone);
                if (timing == null) scan.Warn("Retained a disabled Qoder draft with unsupported timing for review.");
                scan.Add(new Draft(ImportKind.Schedule, "qoder:schedule:" + id, title, prompt.Trim(),
                    timing, zone == null ? null : name?.Trim()));
            }
        }
        catch (JsonException)
        {
            scan.Warn(version == 2
                ? "Skipped a damaged or unsupported Qoder v2 schedule store. V1 was not used."
                : "Skipped a damaged or unsupported Qoder v1 schedule store.");
        }
    }

    private static TimeZoneInfo? Zone(string? name)
    {
        if (name is not { Length: > 0 and <= 100 } ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '_' or '/')) ||
            name.Split('/').Any(string.IsNullOrEmpty)) return null;
        return TimeZoneInfo.TryFindSystemTimeZoneById(name, out var zone) ? zone : null;
    }

    private static int? Integer(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) &&
            number is >= int.MinValue and <= int.MaxValue && number == decimal.Truncate(number) ? (int)number : null;

    private static string? Timing(JsonElement schedule, int version, TimeZoneInfo zone)
    {
        var date = Field(schedule, version == 1 ? "fireAt" : "startAt");
        if (StringValue(date) is not { Length: > 10 and <= 256 } iso ||
            iso.AsSpan(10).IndexOfAny('Z', '+', '-') < 0 || !date.TryGetDateTimeOffset(out var at))
            return null;
        var repeat = Field(schedule, "repeat");
        string? frequency = version == 1 ? "none" : Text(repeat, "frequency")?.Trim();
        switch (frequency)
        {
            case "none":
                return at.ToString("O", CultureInfo.InvariantCulture);
            case "interval":
                return Interval(Integer(Field(repeat, "minutes")), TimeZoneInfo.ConvertTime(at, zone));
            case "every-hour":
                int? minute = Integer(Field(repeat, "minute"));
                return minute is >= 0 and <= 59 ? $"{minute} * * * *" : null;
            case "daily" or "weekly":
                // TimeOnly accepts 24:00 as midnight, while Qoder restricts hours to 00 through 23.
                var clock = Text(repeat, "time")?.Trim();
                if (clock is not { Length: 5 } || clock.StartsWith("24", StringComparison.Ordinal)) return null;
                if (!TimeOnly.TryParseExact(clock, "HH:mm",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return null;
                if (frequency == "daily") return $"{time.Minute} {time.Hour} * * *";
                var days = Field(repeat, "weekdays");
                if (days.ValueKind != JsonValueKind.Array || days.GetArrayLength() is < 1 or > 7) return null;
                SortedSet<int> weekdays = [];
                foreach (var value in days.EnumerateArray())
                {
                    if (Integer(value) is not int day || day is < 0 or > 6) return null;
                    weekdays.Add(day);
                }
                return $"{time.Minute} {time.Hour} * * {string.Join(',', weekdays.Select(day => Days[day]))}";
            default:
                return null;
        }
    }

    private static string? Interval(int? minutes, DateTimeOffset local)
    {
        // Only intervals expressible by one exact five-field pattern retain a cron.
        if (minutes is not int step || step is < 1 or > 1440 || local.Ticks % TimeSpan.TicksPerMinute != 0)
            return null;
        if (step < 60)
            return 60 % step == 0 ? $"{Phase(60, step, local.Minute)} * * * *" : null;
        if (step % 60 != 0 || 1440 % step != 0) return null;
        var hours = step == 1440 ? local.Hour.ToString(CultureInfo.InvariantCulture) : Phase(24, step / 60, local.Hour);
        return $"{local.Minute} {hours} * * *";
    }

    private static string Phase(int cycle, int step, int start)
    {
        if (step == 1) return "*";
        int offset = start % step;
        return offset == 0 ? $"*/{step}" : string.Join(',', Enumerable.Range(0, cycle / step)
            .Select(i => offset + step * i));
    }
}
