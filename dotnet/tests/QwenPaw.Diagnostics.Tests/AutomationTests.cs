using System.Text.Json;
using System.Text.Json.Nodes;
using QwenPaw.Host;
using QwenPaw.Scheduling;

namespace QwenPaw.Diagnostics.Tests;

public sealed partial class DoctorTests
{
    private string Schedules => Path.Combine(Root, "jobs.json");

    [Fact]
    public async Task RealCronAndHeartbeatRemainUnscheduledDuringInspection()
    {
        await using var host = Ready();
        host.SaveJob(new JobPlan("default", Secret, Secret), JobSchedule.Cron("0 9 * * 1-5"));
        host.SaveHeartbeat("default", new HeartbeatRule("2h"), true);
        var before = Fingerprint();

        var report = await PawDoctor.InspectAsync(host, cancellationToken: Token);

        Status(report, "schedule.file", DoctorStatus.Pass);
        Assert.Equal(before, Fingerprint());
        Assert.All(host.Scheduler.ListJobs(), job =>
        {
            Assert.Null(job.Running);
            Assert.Null(job.LastRun);
        });
        Redacted(report);
    }

    [Fact]
    public async Task UnfinishedRunIsReportedWithoutTakingTheSchedulerLeaseOrReconcilingIt()
    {
        await using (var host = Ready())
            host.SaveJob(new JobPlan("default", Secret, Secret), JobSchedule.Cron("30 8 * * *"));
        var state = JsonNode.Parse(await File.ReadAllBytesAsync(Schedules, Token))!;
        var job = state["Jobs"]![0]!;
        var old = DateTimeOffset.UtcNow.AddDays(-1);
        var run = new { Trigger = "Manual", ScheduledAt = old, StartedAt = old, Status = "Running", FinishedAt = (DateTimeOffset?)null, Error = Secret };
        job["Running"] = JsonSerializer.SerializeToNode(run);
        job["History"] = JsonSerializer.SerializeToNode(new[] { run with { Status = "Error", FinishedAt = old } });
        await File.WriteAllTextAsync(Schedules, state.ToJsonString(), Token);
        File.Delete(Schedules + ".lock");
        var before = Fingerprint();

        var report = await PawDoctor.InspectAsync(Root, cancellationToken: Token);

        Status(report, "schedule.file", DoctorStatus.Pass);
        Status(report, "schedule.overdue", DoctorStatus.Warning);
        Status(report, "schedule.failures", DoctorStatus.Warning);
        Assert.Equal(before, Fingerprint());
        Assert.False(File.Exists(Schedules + ".lock"));
        Redacted(report);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("malformed")]
    [InlineData("duplicate")]
    [InlineData("timeout")]
    [InlineData("zone")]
    [InlineData("cron")]
    [InlineData("payload")]
    [InlineData("heartbeat")]
    public async Task BrokenSchedulesDoNotPreventOtherReadinessChecks(string problem)
    {
        await using (var host = Ready()) host.SaveHeartbeat("default", new HeartbeatRule("0 10 * * *"), true);
        var state = JsonNode.Parse(await File.ReadAllBytesAsync(Schedules, Token))!;
        var job = state["Jobs"]![0]!["Job"]!;
        switch (problem)
        {
            case "owner": job["Payload"] = JsonSerializer.Serialize(new JobPlan(Secret, Secret, Secret)); break;
            case "duplicate": state["Jobs"]!.AsArray().Add(state["Jobs"]![0]!.DeepClone()); break;
            case "timeout": job["TimeoutSeconds"] = 0; break;
            case "zone": job["Schedule"]!["TimeZoneId"] = Secret; break;
            case "cron": job["Schedule"]!["Expression"] = Secret; break;
            case "payload": job["Payload"] = Secret; break;
            case "heartbeat": job["Id"] = Secret; break;
        }
        await File.WriteAllTextAsync(Schedules, problem == "malformed" ? "{" + Secret : state.ToJsonString(), Token);
        var before = Fingerprint();
        var report = await PawDoctor.InspectAsync(Root, cancellationToken: Token);
        Status(report, "schedule.file", DoctorStatus.Error);
        Status(report, "scroll.options", DoctorStatus.Pass);
        Status(report, "connector.config", DoctorStatus.Skipped);
        Assert.Equal(before, Fingerprint());
        Redacted(report);
    }

    [Fact]
    public async Task ConnectorReadinessOnlyChecksLocalConfiguration()
    {
        await using var host = Ready();
        string path = Path.Combine(_temp.FullName, Secret);
        host.SaveConnector("default", new Connector("stdio", path, [Secret]));
        host.SaveConnector("default", new Connector("remote", "https://example.invalid/?access=" + Secret,
            TokenVariable: MissingVariable()));
        host.SaveConnector("default", new Connector("local", "http://127.0.0.1:1/" + Secret));
        var before = Fingerprint();
        var report = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(report, "connector.config", DoctorStatus.Pass);
        Status(report, "connector.command", DoctorStatus.Warning);
        Status(report, "connector.credentials", DoctorStatus.Warning);
        Status(report, "connector.query", DoctorStatus.Warning);
        Assert.Equal(before, Fingerprint());
        Assert.All(host.Connectors("default"), c => Assert.False(host.IsConnected("default", c.Name)));
        Redacted(report);
    }

    [Theory]
    [InlineData("http://example.invalid/")]
    [InlineData("https://user:password@example.invalid/")]
    [InlineData("https://example.invalid/#fragment")]
    [InlineData("file:///example.invalid/")]
    [InlineData("relative-path")]
    [InlineData("//example.invalid/")]
    public async Task InvalidConnectorLocationsAreRejectedBeforeAnyTransport(string endpoint)
    {
        await using var host = Ready();
        host.Store.SetSetting("mcp:default", JsonSerializer.Serialize(new[] { new Connector(Secret, endpoint + Secret) }));

        var report = await PawDoctor.InspectAsync(host, cancellationToken: Token);

        Status(report, "connector.config", DoctorStatus.Error);
        Assert.False(host.IsConnected("default", Secret));
        Redacted(report);
    }

    [Fact]
    public async Task OwnerCredentialVariablesCannotBeProbedByConnectors()
    {
        await using var host = Ready();
        host.SaveConnector("default", new Connector("remote", "https://example.invalid/", TokenVariable: "QWENPAW_API_TOKEN"));
        var report = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(report, "connector.config", DoctorStatus.Error);
        Redacted(report);
    }
}
