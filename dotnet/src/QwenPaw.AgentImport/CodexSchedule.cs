using System.Globalization;

namespace QwenPaw.AgentImport;

internal static class CodexSchedule
{
    private static readonly Dictionary<string, string> Weekdays = new()
    {
        ["MO"] = "mon", ["TU"] = "tue", ["WE"] = "wed", ["TH"] = "thu",
        ["FR"] = "fri", ["SA"] = "sat", ["SU"] = "sun"
    };

    internal static Draft Draft(ImportScan scan, string id, string name, string prompt,
        string? rule, string? runAt, string? zone)
    {
        string? schedule = null;
        bool recurring = !string.IsNullOrWhiteSpace(rule);
        if (recurring && rule!.Length <= 4096)
            schedule = Cron(rule, ref zone);
        if (string.IsNullOrWhiteSpace(zone))
        {
            zone = TimeZoneInfo.Local.Id;
            scan.Warn("Inferred the local time zone for a Codex automation.");
        }
        zone = zone.Trim();
        if (zone.Length > 100 || zone.Any(char.IsControl) || zone.StartsWith('/') ||
            zone.Contains("..", StringComparison.Ordinal) || zone.Contains('\\') ||
            !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var timeZone))
        {
            zone = null;
            schedule = null;
        }
        else if (!recurring)
            schedule = Once(runAt, timeZone);
        if (schedule == null)
            scan.Warn("A Codex automation needs manual schedule review.");
        return new(ImportKind.Schedule, id, name, prompt, schedule, zone);
    }

    private static string? Once(string? value, TimeZoneInfo zone)
    {
        if (value is not { Length: > 0 and <= 256 } || value.Any(char.IsControl))
            return null;
        string text = value.Trim().Replace(' ', 'T');
        string[] formats = ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss",
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"];
        if (DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            if (zone.IsAmbiguousTime(local) || zone.IsInvalidTime(local))
                return null;
            var offset = zone.GetUtcOffset(local);
            if (local.Ticks - offset.Ticks < 0 || local.Ticks - offset.Ticks > DateTime.MaxValue.Ticks)
                return null;
            return new DateTimeOffset(local, offset).ToString("O", CultureInfo.InvariantCulture);
        }
        return DateTimeOffset.TryParseExact(text, formats.Skip(1).Select(f => f + "K").ToArray(),
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var offsetDate)
            ? offsetDate.ToString("O", CultureInfo.InvariantCulture) : null;
    }

    // Only convert recurrences whose phase, frequency and calendar constraints fit five-field cron.
    private static string? Cron(string value, ref string? zone)
    {
        var unfolded = new List<string>();
        foreach (var line in value.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Length > 0 && line[0] is ' ' or '\t' && unfolded.Count > 0)
                unfolded[^1] += line.Trim();
            else if (!string.IsNullOrWhiteSpace(line))
                unfolded.Add(line.Trim());
        }
        if (unfolded.Count != 1)
            return null;
        var rule = unfolded[0];
        if (rule.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
            rule = rule[6..];
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in rule.Split(';'))
        {
            int split = part.IndexOf('=');
            if (split <= 0 || !fields.TryAdd(part[..split].Trim(), part[(split + 1)..].Trim()) ||
                string.IsNullOrWhiteSpace(part[(split + 1)..]))
                return null;
        }
        if (fields.Remove("TZID", out var hint) && string.IsNullOrWhiteSpace(zone))
            zone = hint;
        if (!fields.Remove("FREQ", out var freq) ||
            fields.Remove("INTERVAL", out var interval) && (!Number(interval, 1, out var step) || step != 1))
            return null;
        freq = freq.ToUpperInvariant();
        if (freq == "MINUTELY")
            return fields.Count == 0 ? "* * * * *" : null;

        var minutes = Numbers(fields.GetValueOrDefault("BYMINUTE") ?? (freq == "HOURLY" ? "0" : ""), 59);
        fields.Remove("BYMINUTE");
        if (minutes == null)
            return null;
        if (freq == "HOURLY")
            return fields.Count == 0 ? $"{minutes} * * * *" : null;
        if (freq is not ("DAILY" or "WEEKLY") || !fields.Remove("BYHOUR", out var hour) ||
            Numbers(hour, 23) is not { } hours)
            return null;
        string days = "*";
        if (fields.Remove("BYDAY", out var byDay))
        {
            var names = byDay.ToUpperInvariant().Split(',').Distinct().ToArray();
            if (names.Any(day => !Weekdays.ContainsKey(day)))
                return null;
            days = string.Join(',', names.Select(day => Weekdays[day]));
        }
        else if (freq == "WEEKLY")
            return null;
        return fields.Count == 0 ? $"{minutes} {hours} * * {days}" : null;
    }

    private static bool Number(string raw, int max, out int number) =>
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number <= max;

    private static string? Numbers(string raw, int max)
    {
        var numbers = new List<int>();
        foreach (var value in raw.Split(','))
        {
            if (!Number(value, max, out int n))
                return null;
            if (!numbers.Contains(n))
                numbers.Add(n);
        }
        return string.Join(',', numbers);
    }
}
