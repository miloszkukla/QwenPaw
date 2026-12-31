using QwenPaw.Memory;
using QwenPaw.Scheduling;

namespace QwenPaw.Host.Tests;

public sealed class MemoryRoutineTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-memory-task-");
    private readonly PawHost _host;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public MemoryRoutineTests() => _host = new(_root.FullName);

    [Fact]
    public async Task DreamScheduleUsesLocalNotesAndPublishesAResultWithoutStartingAChat()
    {
        const string agent = "default";
        var memory = _host.Memory(agent);
        string path = $"memory/{DateTime.Now:yyyy-MM-dd}/staging.md";
        var note = await memory.SaveAsync(path, "# Production release procedure\n\nValidate staging before release.",
            cancellationToken: Token);
        var routine = new MemoryRoutine(MemoryRoutineKind.Dream, new());
        var job = _host.SaveMemorySchedule(agent, routine, JobSchedule.Cron("0 2 * * *"), false);
        Assert.Empty(_host.Jobs(agent));
        Assert.False(job.Enabled);
        Assert.Null(_host.MemorySchedule(agent, routine.Kind)!.NextRunAt);
        await _host.Scheduler.RunNowAsync(job.Id, Token);
        var history = Assert.Single(_host.Scheduler.GetHistory(job.Id));
        Assert.Equal(JobStatus.Success, history.Status);
        Assert.Empty(_host.Store.Chats(agent));
        Assert.False(_host.Models.IsRunning);
        Assert.Equal(note.Revision, (await memory.LoadAsync(path, Token)).Revision);
        var item = Assert.Single(_host.Inbox.Query(agent).Events);
        Assert.Equal("memory", item.SourceType);
        Assert.Equal("success", item.Status);
        Assert.Contains("Updated 1", item.Body);
        Assert.Equal(item.Id, Assert.Single(_host.Inbox.Notifications(agent)).InboxEventId);
        await _host.DisposeAsync();
        await using var reopened = new PawHost(_root.FullName);
        var restored = reopened.MemorySchedule(agent, routine.Kind)!;
        Assert.False(restored.Job.Enabled);
        Assert.Equal(routine, JobPlan.From(restored.Job).Memory);
        Assert.Equal(history, restored.LastRun);
        var second = await reopened.RunMemoryAsync(agent, routine, token: Token);
        Assert.Empty(second.Changes);
    }

    [Fact]
    public async Task PublicImportsRequireSpecificConsentAndNeverRunWhileSaving()
    {
        var schedule = JobSchedule.Cron("0 9 * * *");
        var papers = new MemoryRoutine(MemoryRoutineKind.Papers, new(Enabled: true, Topics: "Robotics"));
        var finance = new MemoryRoutine(MemoryRoutineKind.Finance, new(Enabled: true, WindowHours: 6));
        var job = _host.SaveMemorySchedule("default", papers, schedule, false);
        var other = _host.SaveMemorySchedule("default", finance, schedule, false);
        Assert.NotEqual(job.Id, other.Id);
        Assert.Empty(_host.Jobs("default"));
        Assert.Empty(_host.Store.Chats("default"));
        Assert.Empty(_host.Inbox.Query("default").Events);
        Assert.Throws<ArgumentException>(() => _host.SaveJob(new("default", "Prompt", "Talk"), schedule, job.Id));
        Assert.Throws<ArgumentException>(() => _host.SaveJob(JobPlan.From(job), schedule));
        Assert.Throws<ArgumentException>(() => _host.SaveMemorySchedule("default", papers with
            { Options = new(Enabled: true, Force: true) }, schedule, true));
        Assert.Throws<ArgumentException>(() => _host.SaveMemorySchedule("default", finance with
            { Options = new(Enabled: true, UseHfMirror: true) }, schedule, true));
        Assert.Throws<ArgumentException>(() => _host.SaveMemorySchedule("default", finance with
            { Options = new(Enabled: true, WindowHours: 0) }, schedule, true));
        await Assert.ThrowsAsync<ArgumentException>(() => _host.RunMemoryAsync("default",
            papers with { Options = new() }, token: Token));
        await Assert.ThrowsAsync<ArgumentException>(() => _host.RunMemoryAsync("default",
            finance, MemoryService.CurrentAutoFinDay.AddDays(-1), Token));
        Assert.False(_host.MemorySchedule("default", papers.Kind)!.Job.Enabled);
        Assert.Equal(papers, JobPlan.From(_host.MemorySchedule("default", papers.Kind)!.Job).Memory);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _root.Delete(true);
    }
}
