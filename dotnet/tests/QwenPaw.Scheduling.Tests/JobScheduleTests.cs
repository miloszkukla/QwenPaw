using Xunit;

namespace QwenPaw.Scheduling.Tests;

public class JobScheduleTests
{
    [Theory]
    [InlineData("30m", 1800)]
    [InlineData("2h30m", 9000)]
    [InlineData("1h25s", 3625)]
    [InlineData(" 90s ", 90)]
    public void HeartbeatDurationsAndOvernightWindows(string value, int seconds)
    {
        var now = DateTimeOffset.Parse("2026-03-08T03:30:00Z");
        var rule = new HeartbeatRule(value, TimeZoneId: "America/New_York", Start: new(22, 0), End: new(7, 30));
        var job = rule.Create("main", false, now);
        Assert.Equal(now.AddSeconds(seconds), job.Schedule.RunAt);
        Assert.True(rule.Active(now));
        Assert.True(rule.Active(now.AddHours(8)));
        Assert.False(rule.Active(now.AddHours(8).AddSeconds(1)));
        Assert.False(rule.Active(now.AddHours(12)));
        Assert.True(rule.Active(now.AddHours(23)));
    }

    [Fact]
    public void HeartbeatRejectsMalformedConfigurationAndSchedulesZonedCron()
    {
        var now = DateTimeOffset.Parse("2026-02-02T10:00:00Z");
        var rule = new HeartbeatRule("0 9 * * mon-fri", TimeZoneId: "America/New_York");
        Assert.Equal(now.AddHours(4), rule.Create("main", true, now).Schedule.NextAfter(now));
        foreach (var invalid in new[] { "0", "0h", "1m-2s", "5h5h", "1 2 3", "999999999h" })
            Assert.Throws<ArgumentException>(() => new HeartbeatRule(invalid).Create("main", true, now));
        Assert.Throws<ArgumentException>(() => new HeartbeatRule(Start: new(20, 0)).Create("main", true, now));
        Assert.Throws<ArgumentException>(() => new HeartbeatRule(TimeoutSeconds: 3601).Create("main", true, now));
    }

    [Fact]
    public void ElapsedIntervalsStayAlignedAndSurviveSerialization()
    {
        var first = DateTimeOffset.Parse("2026-03-08T01:59:30-05:00");
        var schedule = JobSchedule.Every(first, 90);
        var json = System.Text.Json.JsonSerializer.Serialize(schedule);
        Assert.Equal(schedule, System.Text.Json.JsonSerializer.Deserialize<JobSchedule>(json));
        Assert.Equal(first, schedule.NextAfter(first.AddSeconds(-1)));
        Assert.Equal(first.AddSeconds(90), schedule.NextAfter(first));
        Assert.Equal(first.AddSeconds(270), schedule.NextAfter(first.AddSeconds(240)));
        Assert.Null(schedule.NextAfter(DateTimeOffset.MaxValue));
        Assert.Throws<ArgumentException>(() => JobSchedule.Every(first, 0));
    }

    [Theory]
    [InlineData("0 9 * * 1-5", 5, 9, 0)]
    [InlineData("9 * * mon", 5, 9, 0)]
    [InlineData("* * 2", 6, 0, 0)]
    [InlineData("0 9 * * 0", 4, 9, 0)]
    [InlineData("0 9 * * 7", 4, 9, 0)]
    [InlineData("15,45 9-15/2 * JAN sat", 3, 11, 15)]
    [InlineData("*/10 * * * *", 3, 10, 10)]
    [InlineData("0 9 12 * Mon", 12, 9, 0)]
    public void NormalizesFieldsAndMatchesCalendar(string expression, int day, int hour, int minute)
    {
        var saturday = new DateTimeOffset(2026, 1, 3, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(new DateTimeOffset(2026, 1, day, hour, minute, 0, TimeSpan.Zero),
            JobSchedule.Cron(expression).NextAfter(saturday));
    }

    [Theory]
    [InlineData("5 9")]
    [InlineData("* * * * * *")]
    [InlineData("60 * * * *")]
    [InlineData("0 24 * * *")]
    [InlineData("*/0 * * * *")]
    [InlineData("* * * * 1-8")]
    [InlineData("* * 30 feb *")]
    [InlineData("0 0 * * fri-mon")]
    [InlineData("1, * * * *")]
    [InlineData("0 * * * unknown")]
    public void RejectsInvalidCron(string expression)
    {
        Assert.Throws<FormatException>(() => JobSchedule.Cron(expression));
    }

    [Fact]
    public void SpringGapIsSkippedAndBothFallInstantsAreReal()
    {
        var spring = JobSchedule.Cron("30 2 * * *", "America/New_York");
        Assert.Equal(DateTimeOffset.Parse("2026-03-09T06:30:00Z"),
            spring.NextAfter(DateTimeOffset.Parse("2026-03-08T05:00:00Z")));

        var fall = JobSchedule.Cron("30 1 * * *", "America/New_York");
        var first = fall.NextAfter(DateTimeOffset.Parse("2026-11-01T04:00:00Z"));
        Assert.Equal(DateTimeOffset.Parse("2026-11-01T05:30:00Z"), first);
        Assert.Equal(DateTimeOffset.Parse("2026-11-01T06:30:00Z"), fall.NextAfter(first!.Value));
    }

    [Fact]
    public void ExplicitLocalOnceRequiresUnambiguousWallTime()
    {
        const string zone = "America/New_York";
        Assert.Equal(DateTimeOffset.Parse("2026-01-03T14:00:00Z"),
            JobSchedule.OnceLocal(new DateTime(2026, 1, 3, 9, 0, 0), zone).RunAt);
        Assert.Throws<ArgumentException>(() => JobSchedule.OnceLocal(new DateTime(2026, 3, 8, 2, 30, 0), zone));
        Assert.Throws<ArgumentException>(() => JobSchedule.OnceLocal(new DateTime(2026, 11, 1, 1, 30, 0), zone));
        Assert.Throws<TimeZoneNotFoundException>(() => JobSchedule.Cron("* * *", "Unknown/Invalid"));
    }

    [Fact]
    public void RepeatIntervalUsesInclusiveLimitsAndExhausts()
    {
        var start = DateTimeOffset.Parse("2026-01-01T10:00:00+05:00");
        var until = JobSchedule.Once(start, repeatEveryDays: 2, repeatUntil: start.AddDays(4));
        Assert.Equal(start, until.NextAfter(start.AddDays(-1)));
        Assert.Equal(start.AddDays(4), until.NextAfter(start.AddDays(3)));
        Assert.Null(until.NextAfter(start.AddDays(4)));
        Assert.Null(JobSchedule.Once(start, repeatEveryDays: 2, repeatCount: 1).NextAfter(start));
        Assert.Throws<ArgumentException>(() => JobSchedule.Once(start, repeatEveryDays: 0));
        Assert.Throws<ArgumentException>(() => JobSchedule.Once(start, repeatCount: 2));
        Assert.Throws<ArgumentException>(() => JobSchedule.Once(start, 1, 2, start.AddDays(3)));
        Assert.Throws<ArgumentException>(() => JobSchedule.Once(start, 1, repeatUntil: start));
    }
}
