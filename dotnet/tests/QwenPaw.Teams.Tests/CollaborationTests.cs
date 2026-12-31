using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Inbox;

namespace QwenPaw.Teams.Tests;

public sealed class CollaborationTests
{
    [Fact]
    public async Task SessionsAreCreatedInTheTargetWorkspaceAndCanOnlyBeContinuedByTheSameCaller()
    {
        using var profile = new TeamProfile();
        await using var app = profile.Open();
        Assert.Equal("other", Assert.Single(app.Team.Agents(app.Id)).Id);
        await app.Workspace("main").WriteTextAsync("MEMORY.md", "main notes", app.Token);
        await app.Workspace("other").WriteTextAsync("MEMORY.md", "other notes", app.Token);
        var reply = await app.Team.ChatAsync(app.Id, new("other", "first"), app.Token);
        Assert.Equal(TaskState.Completed, reply.Task.State);
        Assert.Equal("reply to [Agent main requesting] first", reply.Text);
        var request = Assert.Single(app.Requests);
        Assert.Contains(request.History, m => m.Text.Contains("other notes", StringComparison.Ordinal));
        Assert.DoesNotContain(request.History, m => m.Text.Contains("main notes", StringComparison.Ordinal));
        Assert.DoesNotContain(request.Tools, t => t.Name is "spawn_subagent" or "delegate_to_agent");
        var next = await app.Team.ChatAsync(app.Id, new("other", "second", reply.Task.TargetSessionId), app.Token);
        Assert.Equal(reply.Task.TargetChatId, next.Task.TargetChatId);
        Assert.Contains(app.Requests.Last().History, m => m.Text.Contains("requesting] first", StringComparison.Ordinal));
        var fresh = await app.Team.ChatAsync(app.Id, new("other", "third"), app.Token);
        Assert.NotEqual(reply.Task.TargetChatId, fresh.Task.TargetChatId);
        Assert.Empty(app.Store.History(app.Id));
        Assert.Throws<ArgumentException>(() => app.Team.Submit(app.Id, new("main", "self")));
        Assert.Throws<ArgumentException>(() => app.Team.Submit(app.Id, new("unknown", "bad")));
        Assert.Throws<UnauthorizedAccessException>(() => app.Team.Submit(reply.Task.TargetChatId, new("main", "call back")));
    }

    [Fact]
    public async Task DifferentConversationsCannotReadContinueWaitOnOrCancelAnOwnedTask()
    {
        using var profile = new TeamProfile();
        await using var app = profile.Open();
        var task = app.Team.Submit(app.Id, new("other", "hold"));
        var rivals = new[]
        {
            ChatSpec.Create("main", sessionId: app.Caller.SessionId, userId: "another-user"),
            ChatSpec.Create("main", sessionId: app.Caller.SessionId, channel: "email"),
            ChatSpec.Create("main"),
            ChatSpec.Create("other", sessionId: app.Caller.SessionId)
        };
        foreach (var rival in rivals)
        {
            app.Store.SaveChat(rival);
            Assert.Empty(app.Team.List(rival.Id).Tasks);
            Assert.Throws<KeyNotFoundException>(() => app.Team.Progress(rival.Id, task.TaskId));
            Assert.Throws<KeyNotFoundException>(() => app.Team.Retrieve(rival.Id, task.TaskId));
            var target = rival.AgentId == "other" ? "main" : "other";
            Assert.Throws<KeyNotFoundException>(() => app.Team.Submit(rival.Id, new(target, "steal", task.TargetSessionId)));
            await Assert.ThrowsAsync<KeyNotFoundException>(() => app.Team.WaitAsync(rival.Id, [task.TaskId], cancellationToken: app.Token));
            await Assert.ThrowsAsync<KeyNotFoundException>(() => app.Team.CancelAsync(rival.Id, task.TaskId, cancellationToken: app.Token));
        }
        Assert.Equal(TaskState.Running, app.Team.Get(app.Id, task.TaskId).State);
        var stopped = await app.Team.CancelAsync(app.Id, task.TaskId, CancelPolicy.Terminate, app.Token);
        Assert.True(stopped.Cancelled);
        Assert.Equal(TaskState.Cancelled, stopped.Task.State);
        Assert.False((await app.Team.CancelAsync(app.Id, task.TaskId, cancellationToken: app.Token)).Cancelled);
    }

    [Fact]
    public async Task RetryDoesNotAllocateAnotherChatAndMetadataIsAvailableAfterRestart()
    {
        using var profile = new TeamProfile();
        var request = new AgentRequest("other", "large", ClientRequestId: "stable-key",
            Metadata: JsonSerializer.SerializeToElement(new { batch = "audit" }), NotifyUser: true);
        TaskRecord task;
        await using (var app = profile.Open())
        {
            task = await app.Finished(app.Team.Submit(app.Id, request));
            Assert.Single(task.Artifacts);
            Assert.Single(app.Inbox.Notifications("main"));
            Assert.Single(app.Requests);
        }

        await using var restarted = profile.Open();
        var restored = restarted.Team.Submit(restarted.Id, request);
        Assert.Equal(task.TaskId, restored.TaskId);
        Assert.Throws<InvalidOperationException>(() => restarted.Team.Submit(restarted.Id, request with { Text = "changed" }));
        Assert.Single(restarted.Store.Chats("other"));
        Assert.Empty(restarted.Requests);
        Assert.Equal(new string('x', 40000) + "🙂", restarted.Team.Retrieve(restarted.Id, task.TaskId).Text);
        var result = await restarted.Call("check_agent_task",
            JsonSerializer.Serialize(new { task_id = task.TaskId, offset = 39997, limit = 5 }));
        Assert.Contains("audit", result.Text);
        Assert.EndsWith("xxx🙂", result.Text);
        Assert.DoesNotContain("private", result.Text);
    }

    [Fact]
    public async Task LiveProgressUsesTheRightRunAndCrossHostCancellationCannotBeOverwritten()
    {
        using var profile = new TeamProfile();
        await using var owner = profile.Open();
        var task = owner.Team.Submit(owner.Id, new("other", "hold"));
        await owner.Wait(() => owner.Team.Progress(owner.Id, task.TaskId).Preview == "partial reply");
        await using var viewer = profile.Open();
        Assert.Equal(TaskState.Running, viewer.Team.Get(viewer.Id, task.TaskId).State);
        Assert.DoesNotContain("private", viewer.Team.Progress(viewer.Id, task.TaskId).Preview ?? "");
        var waiting = await viewer.Team.WaitAsync(viewer.Id, [task.TaskId], timeoutSeconds: 0, cancellationToken: viewer.Token);
        Assert.True(waiting.TimedOut);
        Assert.True((await viewer.Team.CancelAsync(viewer.Id, task.TaskId, cancellationToken: viewer.Token)).Cancelled);
        await owner.Wait(() => owner.Runtime.Find(task.TargetChatId) == null);
        Assert.Equal(RunState.Cancelled, owner.Store.GetRun(task.RunId!)!.State);
        Assert.Equal(TaskState.Cancelled, owner.Team.Get(owner.Id, task.TaskId).State);
    }

    [Fact]
    public async Task RestartMarksAPreviouslyOwnedUnboundTaskFailedWithoutReplayingIt()
    {
        using var profile = new TeamProfile();
        string orphan;
        await using (var app = profile.Open())
        {
            var completed = await app.Finished(app.Team.Submit(app.Id, new("other", "example")));
            var target = app.Store.GetChat(completed.TargetChatId)!;
            orphan = app.Inbox.BeginTask(app.Caller, target, "interrupted", metadata: completed.Metadata).TaskId;
        }
        await using var restarted = profile.Open();
        var task = restarted.Team.Get(restarted.Id, orphan);
        Assert.Equal(TaskState.Failed, task.State);
        Assert.Empty(restarted.Requests);
        Assert.Empty(restarted.Team.List(restarted.Id, TaskState.Running).Tasks);
    }

    [Fact]
    public async Task ForegroundCancellationStopsTheChildAndTimeoutAndFailureRemainDistinct()
    {
        using var profile = new TeamProfile();
        await using var app = profile.Open();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(app.Token);
        var active = app.Team.ChatAsync(app.Id, new("other", "hold"), stop.Token);
        await app.Wait(() => app.Requests.Count == 1);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        Assert.Equal(TaskState.Cancelled, Assert.Single(app.Team.List(app.Id).Tasks).State);
        Assert.Empty(app.Runtime.Active);
        var timedOut = await app.Team.ChatAsync(app.Id, new("other", "hold", TimeoutSeconds: 0.1), app.Token);
        Assert.Equal(TaskState.TimedOut, timedOut.Task.State);
        var failed = await app.Team.ChatAsync(app.Id, new("other", "fail"), app.Token);
        Assert.Equal(TaskState.Failed, failed.Task.State);
        Assert.DoesNotContain("private", failed.Task.Error ?? "");
        Assert.Null(failed.Text);
    }
}
