using System.Globalization;
using System.Text.Json.Serialization;

namespace QwenPaw.Scheduling;

/// <summary>A zoned cron rule or an absolute instant optionally repeated on an elapsed interval.</summary>
public sealed record JobSchedule
{
    public string? Expression { get; }
    public string TimeZoneId { get; }
    public DateTimeOffset? RunAt { get; }
    public int? RepeatEveryDays { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RepeatEverySeconds { get; }
    public int? RepeatCount { get; }
    public DateTimeOffset? RepeatUntil { get; }

    [JsonConstructor]
    private JobSchedule(string? expression, string timeZoneId, DateTimeOffset? runAt,
        int? repeatEveryDays, int? repeatCount, DateTimeOffset? repeatUntil, int? repeatEverySeconds = null)
    {
        if ((expression == null) == (runAt == null))
            throw new ArgumentException("Specify either a cron expression or a run time.");
        if (expression != null)
            _ = new CronExpression(expression, timeZoneId);
        else
            _ = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        if (repeatEveryDays is <= 0 or > 3652059 || repeatEverySeconds is <= 0 || repeatCount is <= 0
            || repeatUntil <= runAt || repeatCount != null && repeatUntil != null
            || repeatEveryDays == null && repeatEverySeconds == null && (repeatCount != null || repeatUntil != null)
            || expression != null && (repeatEveryDays != null || repeatEverySeconds != null)
            || repeatEveryDays != null && repeatEverySeconds != null)
            throw new ArgumentException("Invalid interval or repeat limit.");

        Expression = expression;
        TimeZoneId = timeZoneId;
        RunAt = runAt?.ToUniversalTime();
        RepeatEveryDays = repeatEveryDays;
        RepeatEverySeconds = repeatEverySeconds;
        RepeatCount = repeatCount;
        RepeatUntil = repeatUntil?.ToUniversalTime();
    }

    public static JobSchedule Cron(string expression, string timeZoneId = "UTC") =>
        new(expression, timeZoneId, null, null, null, null);

    public static JobSchedule Every(DateTimeOffset first, int seconds) =>
        new(null, "UTC", first, null, null, null, seconds);

    public static JobSchedule Once(DateTimeOffset runAt, int? repeatEveryDays = null,
        int? repeatCount = null, DateTimeOffset? repeatUntil = null) =>
        new(null, "UTC", runAt, repeatEveryDays, repeatCount, repeatUntil);

    public static JobSchedule OnceInZone(string runAt, string timeZoneId, int? repeatEveryDays = null,
        int? repeatCount = null, string? repeatUntil = null)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        return new(null, timeZoneId, Instant(runAt), repeatEveryDays, repeatCount,
            repeatUntil == null ? null : Instant(repeatUntil));

        DateTimeOffset Instant(string value)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (value.EndsWith('Z') || value.Length >= 6 && value[^6] is '+' or '-' && value[^3] == ':')
                return DateTimeOffset.ParseExact(value,
                    ["yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
                        "yyyy-MM-dd HH:mm zzz", "yyyy-MM-dd HH:mm:ss zzz"], CultureInfo.InvariantCulture, DateTimeStyles.None);
            var wall = DateTime.ParseExact(value,
                ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
                    "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None);
            if (zone.IsInvalidTime(wall) || zone.IsAmbiguousTime(wall))
                throw new FormatException("Specify a UTC offset for an ambiguous or missing local time.");
            return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
        }
    }

    public static JobSchedule OnceLocal(DateTime localTime, string timeZoneId, int? repeatEveryDays = null,
        int? repeatCount = null, DateTimeOffset? repeatUntil = null)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        if (localTime.Kind != DateTimeKind.Unspecified || zone.IsInvalidTime(localTime)
            || zone.IsAmbiguousTime(localTime))
            throw new ArgumentException("Use an unambiguous wall time or Once with an explicit offset.", nameof(localTime));
        return new(null, timeZoneId, new DateTimeOffset(localTime, zone.GetUtcOffset(localTime)),
            repeatEveryDays, repeatCount, repeatUntil);
    }

    /// <summary>Returns the next UTC instant strictly after the argument, or null when exhausted.</summary>
    public DateTimeOffset? NextAfter(DateTimeOffset instant)
    {
        if (Expression != null)
            return new CronExpression(Expression, TimeZoneId).Find(instant, forward: true);
        if (instant < RunAt)
            return RunAt;
        return Due(instant).Next;
    }

    internal (DateTimeOffset Latest, DateTimeOffset? Next) Due(DateTimeOffset now)
    {
        if (Expression != null)
        {
            var cron = new CronExpression(Expression, TimeZoneId);
            var latest = cron.Find(now, forward: false) ?? throw new InvalidDataException("No prior cron occurrence.");
            return (latest, cron.Find(now, forward: true));
        }

        DateTimeOffset start = RunAt!.Value;
        if (RepeatEveryDays == null && RepeatEverySeconds == null)
            return (start, null);

        long interval = RepeatEverySeconds is { } seconds
            ? TimeSpan.TicksPerSecond * seconds : TimeSpan.TicksPerDay * RepeatEveryDays!.Value;
        long last = ((RepeatUntil ?? DateTimeOffset.MaxValue) - start).Ticks / interval;
        if (RepeatCount.HasValue)
            last = Math.Min(last, RepeatCount.Value - 1);
        long index = Math.Min(last, (now - start).Ticks / interval);
        var latestRun = start.AddTicks(index * interval);
        return (latestRun, index < last ? latestRun.AddTicks(interval) : null);
    }
}
