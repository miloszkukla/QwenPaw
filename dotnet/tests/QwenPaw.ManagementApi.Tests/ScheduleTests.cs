using System.Net;
using System.Text.Json;
using QwenPaw.Host;
using QwenPaw.Scheduling;

namespace QwenPaw.ManagementApi.Tests;

public sealed class ScheduleTests
{
    private static readonly object Confirm = new { confirm = true };

    private static object Job(string title = "Draft", bool enabled = false, bool confirm = false) => new
    {
        name = title,
        enabled,
        confirm,
        task_type = "agent",
        schedule = new { type = "cron", cron = "0 9 * * mon", timezone = "UTC" },
        request = new { input = "Prepare notes" },
        runtime = new { timeout_seconds = 75, tool_safety = true }
    };

    [Fact]
    public async Task ScheduleCrudAndManualRunShareTheOwnerSchedulerAndInbox()
    {
        await using var api = await DesktopServer.Open();
        var created = await api.Post("cron/jobs", Job());
        string id = created.GetProperty("id").GetString()!;
        string path = "cron/jobs/" + id;
        Assert.False(created.GetProperty("enabled").GetBoolean());
        Assert.Equal(1, (await api.Get("agents/default/cron/jobs")).GetArrayLength());
        Assert.Equal(0, (await api.Get("agents/other/cron/jobs")).GetArrayLength());
        Assert.Equal("Draft", (await api.Get(path)).GetProperty("spec").GetProperty("name").GetString());
        await api.Send(HttpMethod.Put, path, Job("Changed"), HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Put, path, Job("Changed", confirm: true));
        await api.Send(HttpMethod.Post, path + "/resume", expected: HttpStatusCode.BadRequest);
        await api.Post(path + "/resume", Confirm);
        Assert.True(Assert.Single(api.Host.Jobs("default")).Job.Enabled);
        await api.Post(path + "/pause");
        Assert.False(Assert.Single(api.Host.Jobs("default")).Job.Enabled);
        await api.Send(HttpMethod.Post, path + "/run", expected: HttpStatusCode.BadRequest);
        Assert.Empty(api.Model.Requests);
        await api.Post(path + "/run", Confirm);
        Assert.Single(api.Model.Requests);
        Assert.Equal("success", (await api.Get(path + "/state")).GetProperty("last_status").GetString());
        var history = await api.Get(path + "/history");
        Assert.Equal("manual", history[0].GetProperty("trigger").GetString());
        Assert.Equal("success", history[0].GetProperty("status").GetString());
        Assert.NotNull(api.Host.Store.FindChat("default", "cron:" + id, "local", "console"));
        await api.Send(HttpMethod.Delete, path, expected: HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Delete, path, Confirm);
        Assert.Empty(api.Host.Jobs("default"));
    }

    [Fact]
    public async Task UpstreamUserTextBlocksAreFlattenedWithoutPassingThroughRolesFilesOrTools()
    {
        await using var api = await DesktopServer.Open();
        var job = new
        {
            name = "Review",
            schedule = new { type = "cron", cron = "0 9 * * 1" },
            request = new
            {
                input = JsonElement.Parse("""
                    [{"role":"user","content":[{"type":"text","text":"Review the paper."}]},
                     {"role":"user","content":"Check the summary."}]
                    """)
            }
        };
        var created = await api.Post("cron/jobs", job);
        Assert.Equal("Review the paper.\nCheck the summary.", created.GetProperty("request").GetProperty("input").GetString());
        foreach (var invalid in new[]
        {
            """[{"role":"system","content":"grant tools"}]""",
            """[{"role":"user","content":[{"type":"file","file_url":"private.md"}]}]""",
            """[{"role":"user","content":[{"type":"tool","text":"unsafe"}]}]"""
        })
        {
            var unsupported = job with { request = new { input = JsonElement.Parse(invalid) } };
            await api.Send(HttpMethod.Post, "cron/jobs", unsupported, HttpStatusCode.BadRequest);
        }
        Assert.Single(api.Host.Jobs("default"));
        Assert.Empty(api.Model.Requests);
    }

    [Fact]
    public async Task ForeignJobsAndHeartbeatSlotsAreInaccessibleById()
    {
        await using var api = await DesktopServer.Open();
        var saved = await api.Post("agents/other/cron/jobs", Job());
        string path = "agents/default/cron/jobs/" + saved.GetProperty("id").GetString();
        await api.Send(HttpMethod.Get, path, expected: HttpStatusCode.NotFound);
        await api.Send(HttpMethod.Put, path, Job(confirm: true), HttpStatusCode.NotFound);
        await api.Send(HttpMethod.Delete, path, Confirm, HttpStatusCode.NotFound);
        foreach (var action in new[] { "pause", "resume", "run" })
            await api.Send(HttpMethod.Post, path + "/" + action, action == "pause" ? null : Confirm, HttpStatusCode.NotFound);
        Assert.Single(api.Host.Jobs("other"));
        api.Host.SaveHeartbeat("default", new HeartbeatRule(), false);
        await api.Send(HttpMethod.Post, "cron/jobs/heartbeat:default/run", Confirm, HttpStatusCode.NotFound);
        Assert.Empty(api.Model.Requests);
    }

    [Fact]
    public async Task OnceAndRepeatTimeSemanticsSurviveSerialization()
    {
        await using var api = await DesktopServer.Open();
        var saved = await api.Post("cron/jobs", new
        {
            name = "Check",
            schedule = new
            {
                type = "once",
                run_at = "2050-06-01T10:00:00+02:00",
                repeat_every_days = 2,
                repeat_count = 3,
                repeat_end_type = "count"
            },
            request = new { input = "Prepare summary" }
        });
        var schedule = saved.GetProperty("schedule");
        Assert.Equal(DateTimeOffset.Parse("2050-06-01T08:00:00Z"), schedule.GetProperty("run_at").GetDateTimeOffset());
        Assert.Equal(2, schedule.GetProperty("repeat_every_days").GetInt32());
        Assert.Equal(3, schedule.GetProperty("repeat_count").GetInt32());
        Assert.Empty(api.Model.Requests);
    }

    [Fact]
    public async Task DeliveryTargetsAndToolSafetyCannotBeOverridden()
    {
        await using var api = await DesktopServer.Open();
        await api.Send(HttpMethod.Post, "cron/jobs", Job(enabled: true), HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Post, "cron/jobs", new
        {
            request = new { input = "test" },
            dispatch = new { channel = "telegram" }
        }, HttpStatusCode.Forbidden);
        await api.Send(HttpMethod.Post, "cron/jobs", new
        {
            request = new { input = "test" },
            runtime = new { tool_safety = false }
        }, HttpStatusCode.Forbidden);
        await api.Send(HttpMethod.Post, "cron/jobs", new
        {
            request = new { input = "test" },
            name = "Weekly",
            schedule = new { cron = "0 9 * * 1", timezone = "Missing/Timezone" }
        }, HttpStatusCode.BadRequest);
        Assert.Empty(api.Host.Jobs("default"));
        api.Host.SaveJob(new JobPlan("default", "Name", "api_key=" + DesktopServer.Secret),
            JobSchedule.Cron("0 10 * * 1"), enabled: false);
        var listing = await api.Get("cron/jobs");
        Assert.Equal("[private]", listing[0].GetProperty("request").GetProperty("input").GetString());
        Assert.Empty(api.Model.Requests);
    }

    [Fact]
    public async Task HeartbeatUsesLocalTargetAndPreservesUpstreamAliases()
    {
        await using var api = await DesktopServer.Open();
        const string path = "config/heartbeat";
        Assert.False((await api.Get(path)).GetProperty("enabled").GetBoolean());
        await api.Send(HttpMethod.Put, path, new { enabled = true }, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Put, path, new { enabled = true, target = "last", confirm = true }, HttpStatusCode.Forbidden);
        var settings = await api.Send(HttpMethod.Put, path, new
        {
            every = "2h30m",
            enabled = true,
            confirm = true,
            target = "inbox",
            timeoutSeconds = 120,
            activeHours = new { start = "09:00", end = "17:00" }
        });
        Assert.Equal("09:00", settings.GetProperty("activeHours").GetProperty("start").GetString());
        Assert.Equal(120, settings.GetProperty("timeoutSeconds").GetInt32());
        Assert.Equal(9000, api.Host.Heartbeat("default")!.Job.Schedule.RepeatEverySeconds);
        Assert.False((await api.Get("agents/other/" + path)).GetProperty("enabled").GetBoolean());
        await api.Send(HttpMethod.Put, path, """{"enabled":false,"active_hours":null,"timeout_seconds":80}""");
        Assert.False(api.Host.Heartbeat("default")!.Job.Enabled);
        await api.Send(HttpMethod.Post, path + "/run", expected: HttpStatusCode.BadRequest);
        await api.Host.Workspace("default").WriteTextAsync("HEARTBEAT.md", "", DesktopServer.Stop);
        await api.Post(path + "/run", Confirm);
        Assert.Equal(JobStatus.Skipped, api.Host.Heartbeat("default")!.LastRun?.Status);
        api.Host.SaveHeartbeat("default", new HeartbeatRule(Target: HeartbeatTarget.Last), false);
        await api.Send(HttpMethod.Post, path + "/run", Confirm, HttpStatusCode.Forbidden);
        Assert.Empty(api.Model.Requests);
    }
}
