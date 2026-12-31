using Xunit;

namespace QwenPaw.Scheduling.Tests;

public class JobScheduleTests
{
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
