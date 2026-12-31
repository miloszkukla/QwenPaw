using System.Globalization;

namespace QwenPaw.Scheduling;

internal sealed class CronExpression
{
    private static readonly string[] Months =
        ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];
    private static readonly string[] Weekdays = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

    private readonly int[] _minutes;
    private readonly int[] _hours;
    private readonly int[] _days;
    private readonly int[] _months;
    private readonly int[] _weekdays;
    private readonly TimeZoneInfo _zone;

    public CronExpression(string expression, string timeZoneId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);
        _zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        string[] fields = expression.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        fields = fields.Length switch
        {
            3 => ["0", "0", .. fields],
            4 => ["0", .. fields],
            5 => fields,
            _ => throw new FormatException("Cron requires 3 to 5 fields, without seconds.")
        };
        _minutes = ParseField(fields[0], 0, 59);
        _hours = ParseField(fields[1], 0, 23);
        _days = ParseField(fields[2], 1, 31);
        _months = ParseField(fields[3], 1, 12, Months);
        _weekdays = ParseField(fields[4], 0, 7, Weekdays).Select(n => n % 7).Distinct().ToArray();
        if (!_months.Any(m => _days.Any(d => d <= DateTime.DaysInMonth(2000, m))))
            throw new FormatException("Cron expression never matches a calendar date.");
    }

    private static int[] ParseField(string field, int min, int max, string[]? names = null)
    {
        int Value(string text)
        {
            if (names != null)
            {
                int index = Array.IndexOf(names, text.ToLowerInvariant());
                if (index >= 0)
                    return index + min;
            }
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                && value >= min && value <= max)
                return value;
            throw new FormatException($"Invalid cron value '{text}' in '{field}'.");
        }

        var values = new SortedSet<int>();
        foreach (var token in field.Split(','))
        {
            var parts = token.Split('/');
            int step = 1;
            if (parts.Length > 2 || parts.Length == 2 &&
                (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out step)
                    || step < 1 || step > max - min + 1))
                throw new FormatException($"Invalid cron step in '{field}'.");

            var range = parts[0].Split('-');
            bool wildcard = parts[0] == "*";
            int first = wildcard ? min : Value(range[0]);
            int last = range.Length == 2 ? Value(range[1])
                : wildcard || parts.Length == 2 ? max : first;
            if (range.Length > 2 || first > last)
                throw new FormatException($"Invalid cron range in '{field}'.");
            for (int i = first; i <= last; i += step)
                values.Add(i);
        }
        return [.. values];
    }

    // Search in local calendar order. Within a date both occurrences of a repeated
    // wall time count, so compare the actual instants before choosing a result.
    public DateTimeOffset? Find(DateTimeOffset now, bool forward)
    {
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _zone).DateTime);
        int direction = forward ? 1 : -1;
        const int gregorianCycleDays = 146097;
        for (int i = 0; i <= gregorianCycleDays; i++)
        {
            if (_months.Contains(date.Month) && _days.Contains(date.Day)
                && _weekdays.Contains((int)date.DayOfWeek))
            {
                DateTimeOffset? best = null;
                foreach (int hour in _hours)
                {
                    foreach (int minute in _minutes)
                    {
                        DateTime local = date.ToDateTime(new TimeOnly(hour, minute));
                        if (_zone.IsInvalidTime(local))
                            continue;
                        if (_zone.IsAmbiguousTime(local))
                        {
                            foreach (var offset in _zone.GetAmbiguousTimeOffsets(local))
                                Consider(local, offset);
                        }
                        else
                        {
                            Consider(local, _zone.GetUtcOffset(local));
                        }
                    }
                }
                if (best.HasValue)
                    return best;

                void Consider(DateTime local, TimeSpan offset)
                {
                    long ticks = local.Ticks - offset.Ticks;
                    if (ticks < 0 || ticks > DateTime.MaxValue.Ticks)
                        return;
                    var candidate = new DateTimeOffset(ticks, TimeSpan.Zero);
                    if (forward ? candidate > now && (best == null || candidate < best)
                        : candidate <= now && (best == null || candidate > best))
                        best = candidate;
                }
            }

            if (date == (forward ? DateOnly.MaxValue : DateOnly.MinValue))
                break;
            date = date.AddDays(direction);
        }
        return null;
    }
}
