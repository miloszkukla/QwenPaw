using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scheduling;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    [Theory]
    [InlineData("PRC", "Asia/Shanghai")]
    [InlineData("Asia/Beijing", "Asia/Shanghai")]
    [InlineData("Asia/Calcutta", "Asia/Kolkata")]
    [InlineData("Europe/Kiev", "Europe/Kyiv")]
    [InlineData("  UTC ", "UTC")]
    public void ProfileTimeZoneUsesCanonicalAliases(string input, string id)
    {
        _host.SetTimeZone(input);
        Assert.Equal(id, _host.TimeZone.Id);
        Assert.False(_host.UsesSystemTimeZone);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../Europe/Warsaw")]
    [InlineData("/usr/share/zoneinfo/America/New_York")]
    [InlineData("America//New_York")]
    [InlineData("Europe/Paw")]
    [InlineData("Pacific Standard Time")]
    public void BadTimeZoneCannotReplaceTheLastValidClock(string bad)
    {
        _host.SetTimeZone("Europe/Warsaw");
        Assert.ThrowsAny<ArgumentException>(() => _host.SetTimeZone(bad));
        Assert.Equal("Europe/Warsaw", _host.TimeZone.Id);
    }

    [Fact]
    public async Task CachedWorkspaceClocksSeeUpdatesAcrossOwnersAndSupportOneShotOverrides()
    {
        Assert.True(_host.UsesSystemTimeZone);
        var workspace = _host.Workspace("default");
        await using var other = new PawHost(_root.FullName, _loop);
        other.SetTimeZone("Asia/Beijing");
        var first = await workspace.ExecuteAsync(new("first", "get_current_time", "{}"), Token);
        Assert.False(first.IsError);
        Assert.EndsWith("+08:00 (Asia/Shanghai)", first.Text);
        var utc = await workspace.ExecuteAsync(new("utc", "get_current_time", """{"timezone_name":"UTC"}"""), Token);
        Assert.EndsWith("+00:00 (UTC)", utc.Text);
        Assert.Equal("Asia/Shanghai", _host.TimeZone.Id);
        _host.SetTimeZone(null);
        Assert.True(other.UsesSystemTimeZone);
        Assert.Equal(UserTimeZone.SystemZone.Id, other.TimeZone.Id);
    }

    [Fact]
    public void TimeZoneClockConvertsTheInstantAndDaylightSavingsOffset()
    {
        var zone = UserTimeZone.Resolve("America/New_York");
        Assert.Equal("Wednesday · 2025-12-31T19:00:00.0000000-05:00 (America/New_York)",
            UserTimeZone.Describe(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), zone));
        Assert.EndsWith("-04:00 (America/New_York)",
            UserTimeZone.Describe(new(2026, 7, 1, 0, 0, 0, TimeSpan.Zero), zone));
        _host.Store.SetSetting("user-timezone", "Missing/Zone");
        Assert.Equal("UTC", _host.TimeZone.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelTimeZoneChangesRequireTheExactInteractiveDecision(bool allow)
    {
        _host.SetTimeZone("UTC");
        var chat = _host.CreateChat("default");
        _loop.Call = new("clock", "set_user_timezone", """{"timezone_name":"Europe/Warsaw"}""");
        var run = _host.StartTurn(chat.Id, "Change the time zone.");
        bool seen = false;
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (frame.Approval is not { } decision || seen) continue;
            Assert.Equal(_loop.Call, decision.Call);
            Assert.Equal("UTC", _host.TimeZone.Id);
            seen = _host.Tasks.Decide(decision, allow);
        }
        Assert.True(seen);
        Assert.Equal(!allow, _loop.Result!.IsError);
        Assert.Equal(allow ? "Europe/Warsaw" : "UTC", _host.TimeZone.Id);
    }

    [Fact]
    public async Task ProfileTimeZoneToolIsAbsentFromRestrictedTurnsAndHonorsRevocation()
    {
        var chat = _host.CreateChat("default");
        await _host.StartTurn(chat.Id, "Read", options: RunOptions.SelectTools(["get_current_time"])).Completion.WaitAsync(Token);
        Assert.Equal("get_current_time", Assert.Single(_loop.Tools).Name);
        await _host.StartTurn(chat.Id, "Read", options: new RunOptions(Interactive: false)).Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "set_user_timezone");
        _host.SaveAgent(_host.CurrentAgent with { DisabledTools = ["set_user_timezone"] });
        await _host.StartTurn(chat.Id, "Read").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "set_user_timezone");
    }

    [Fact]
    public async Task ScheduleToolUsesTheCurrentTimeZoneOnce()
    {
        _host.Store.SetSetting("scheduling-tools:default", "1");
        _host.SetTimeZone("Asia/Kathmandu");
        var chat = _host.CreateChat("default");
        _loop.Call = new("clock", "schedule_task", """{"title":"Test","prompt":"Check","cron":"0 9 * * *"}""");
        var run = _host.StartTurn(chat.Id, "Schedule this");
        await foreach (var frame in run.WatchAsync(Token))
            if (frame.Approval is { } decision) _host.Tasks.Decide(decision, true);
        Assert.False(_loop.Result!.IsError, _loop.Result.Text);
        _host.SetTimeZone("UTC");
        Assert.Equal("Asia/Kathmandu", Assert.Single(_host.Jobs("default")).Job.Schedule.TimeZoneId);
    }
}
