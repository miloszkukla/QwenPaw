using System.Net;

namespace QwenPaw.ManagementApi.Tests;

public sealed class UserTimeZoneTests
{
    private const string Clock = "config/user-timezone";

    [Fact]
    public async Task ProfileDefaultFollowsTheOwnerAndOnlyAffectsNewSchedules()
    {
        await using var api = await DesktopServer.Open();
        Assert.True((await api.Get(Clock)).GetProperty("system").GetBoolean());
        var changed = await api.Send(HttpMethod.Put, Clock, new { timezone = "Asia/Beijing" });
        Assert.Equal("Asia/Shanghai", changed.GetProperty("timezone").GetString());
        Assert.False(changed.GetProperty("system").GetBoolean());
        Assert.Equal("Asia/Shanghai", (await api.Get("agents/other/config/heartbeat")).GetProperty("timezone").GetString());
        var heartbeat = await api.Send(HttpMethod.Put, "config/heartbeat", new { every = "30m" });
        Assert.Equal("Asia/Shanghai", heartbeat.GetProperty("timezone").GetString());

        object Job() => new
        {
            name = "Notes",
            confirm = true,
            schedule = new { type = "once", run_at = "2050-01-03T08:30:00" },
            request = new { input = "Write notes" }
        };
        var task = await api.Post("cron/jobs", Job());
        string id = task.GetProperty("id").GetString()!;
        Assert.Equal("Asia/Shanghai", task.GetProperty("schedule").GetProperty("timezone").GetString());
        Assert.Equal(new DateTimeOffset(2050, 1, 3, 0, 30, 0, TimeSpan.Zero),
            task.GetProperty("schedule").GetProperty("run_at").GetDateTimeOffset());
        await api.Send(HttpMethod.Put, Clock, new { timezone = "UTC" });
        var updated = await api.Send(HttpMethod.Put, "cron/jobs/" + id, Job());
        Assert.Equal("Asia/Shanghai", updated.GetProperty("schedule").GetProperty("timezone").GetString());
        Assert.Equal("Asia/Shanghai", (await api.Get("config/heartbeat")).GetProperty("timezone").GetString());
        Assert.Equal("UTC", (await api.Get("agents/other/config/heartbeat")).GetProperty("timezone").GetString());
        Assert.Equal("UTC", (await api.Post("cron/jobs", Job())).GetProperty("schedule").GetProperty("timezone").GetString());
        var reset = await api.Send(HttpMethod.Put, Clock, new { system = true });
        Assert.True(reset.GetProperty("system").GetBoolean());
        Assert.True(api.Host.UsesSystemTimeZone);
        Assert.Empty(api.Model.Requests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"timezone":null}""")]
    [InlineData("""{"timezone":"not-a-zone"}""")]
    [InlineData("""{"system":false}""")]
    [InlineData("""{"timezone":"UTC","system":true}""")]
    [InlineData("""{"timezone":"UTC","agent":"default"}""")]
    public async Task InvalidClockRequestsHaveNoSideEffects(string body)
    {
        await using var api = await DesktopServer.Open();
        await api.Send(HttpMethod.Put, Clock, body, HttpStatusCode.BadRequest);
        Assert.True(api.Host.UsesSystemTimeZone);
    }

    [Fact]
    public async Task ProfileClockIsNotAnAgentScopedOperationOrAMemberRoute()
    {
        await using var owner = await DesktopServer.Open();
        var body = new { timezone = "Europe/Warsaw" };
        await owner.Send(HttpMethod.Put, Clock, body, HttpStatusCode.BadRequest, "default");
        await owner.Send(HttpMethod.Put, Clock + "?agent_id=other", body, HttpStatusCode.BadRequest);
        await owner.Send(HttpMethod.Put, "agents/other/" + Clock, body, HttpStatusCode.NotFound);
        Assert.True(owner.Host.UsesSystemTimeZone);
        await using var limited = await DesktopServer.Open(limited: true);
        await limited.Send(HttpMethod.Put, Clock, body, HttpStatusCode.NotFound);
        Assert.True(limited.Host.UsesSystemTimeZone);
    }
}
