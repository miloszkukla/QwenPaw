using Xunit;

namespace QwenPaw.Scheduling.Tests;

public sealed class UserTimeZoneTests
{
    [Theory]
    [InlineData("2026-03-08T02:30")]
    [InlineData("2026-11-01T01:30")]
    [InlineData("tomorrow")]
    public void WallTimesNeedAnUnambiguousInstant(string timestamp)
    {
        Assert.Throws<FormatException>(() => JobSchedule.OnceInZone(timestamp, "America/New_York"));
        Assert.Throws<FormatException>(() => JobSchedule.OnceInZone("2026-01-03T08:30", "America/New_York", 1, null, timestamp));
    }

    [Theory]
    [InlineData("2026-11-01T01:30:00-05:00", 6)]
    [InlineData("2026-11-01 01:30 -04:00", 5)]
    [InlineData("2026-11-01 01:30:00 -04:00", 5)]
    [InlineData("2026-11-01T08:30:00.0000000Z", 8)]
    [InlineData("2026-11-01T09:30", 14)]
    [InlineData("2026-11-01 09:30", 14)]
    public void ExplicitOffsetWinsAndOffsetFreeTimestampsUseTheGivenZone(string value, int expected)
    {
        var job = JobSchedule.OnceInZone(value, "America/New_York", 2, null, "2026-11-07T08:30:00");
        Assert.Equal("America/New_York", job.TimeZoneId);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, expected, 30, 0, TimeSpan.Zero), job.RunAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 7, 13, 30, 0, TimeSpan.Zero), job.RepeatUntil);
    }
}
