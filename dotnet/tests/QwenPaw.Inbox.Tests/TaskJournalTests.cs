using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Inbox.Tests;

public sealed class TaskJournalTests : IDisposable
{
    private readonly string _profile = Directory.CreateTempSubdirectory("paw-tasks-").FullName;
    private readonly ChatSpec _chat = ChatSpec.Create("agent", sessionId: "owner");

    [Fact]
    public void OpenWorkersSurviveReconciliationAndAbandonedTasksFailOnce()
    {
        using var second = new InboxStore(_profile);
        string id;
        using (var first = new InboxStore(_profile))
        {
            id = first.BeginTask(_chat, _chat, "first", notifyUser: true).TaskId;
            Assert.Equal(0, second.ReconcileRunning());
            Assert.Equal(TaskState.Running, second.GetTask("agent", id)!.State);
            Assert.Empty(second.Notifications("agent"));
        }
        Assert.Equal(1, second.ReconcileRunning());
        Assert.Equal(0, second.ReconcileRunning());
        var failed = second.GetTask("agent", id)!;
        Assert.Equal(TaskState.Failed, failed.State);
        Assert.Equal("Process restarted", failed.Error);
        Assert.NotNull(failed.NotifiedAt);
        Assert.Single(second.Notifications("agent"));
        Assert.Single(second.Query("agent").Events);
    }

    [Fact]
    public async Task CompetingFinishesAndSubmissionsPreserveOneRecordAndOneNotification()
    {
        var token = TestContext.Current.CancellationToken;
        using var first = new InboxStore(_profile);
        using var second = new InboxStore(_profile);
        TaskRecord Submit(InboxStore host) =>
            host.BeginTask(_chat, _chat, "title", clientRequestId: "retry-safe", notifyUser: true);
        var submissions = await Task.WhenAll(Task.Run(() => Submit(first), token), Task.Run(() => Submit(second), token));
        var id = submissions[0].TaskId;
        Assert.Equal(id, submissions[1].TaskId);
        Assert.Single(first.Tasks("agent").Tasks);
        var races = await Task.WhenAll(
            Task.Run(() => first.Finish("agent", "owner", id, new TaskResult(TaskState.Completed, "done")), token),
            Task.Run(() => second.Cancel("agent", "owner", id).Task, token));
        Assert.Equal(races[0].State, races[1].State);
        Assert.NotEqual(TaskState.Running, races[0].State);
        Assert.Equal(races[0].State, Submit(second).State);
        Assert.Single(first.Notifications("agent"));
        Assert.Single(second.Query("agent").Events);
        Assert.False(first.Cancel("agent", "owner", id).Cancelled);
        Assert.Throws<KeyNotFoundException>(() => second.Cancel("agent", "wrong", id));
        Assert.Null(second.GetTask("other", id));
    }

    [Fact]
    public void LargeResultsAreScopedAndPurgedTogetherWithTheirArtifacts()
    {
        using var inbox = new InboxStore(_profile);
        var task = inbox.BeginTask(_chat, _chat, "large");
        var text = new string('x', 35000);
        var result = JsonSerializer.SerializeToElement(new { status = "completed", output = text });
        var complete = inbox.Finish("agent", "owner", task.TaskId, new TaskResult(TaskState.Completed, text, result));
        Assert.Equal(280, complete.ResultSummary!.Length);
        var artifact = Assert.Single(complete.Artifacts);
        Assert.Equal("result.json", artifact.Name);
        Assert.True(artifact.Size > 32768);
        Assert.False(complete.Result!.Value.TryGetProperty("output", out _));
        var stored = JsonSerializer.Deserialize<JsonElement>(inbox.ReadArtifact("agent", "owner", task.TaskId));
        Assert.Equal(text, stored.GetProperty("output").GetString());
        Assert.Throws<KeyNotFoundException>(() => inbox.ReadArtifact("agent", "owner", task.TaskId, "../result.json"));
        Assert.Throws<KeyNotFoundException>(() => inbox.ReadArtifact("agent", "wrong", task.TaskId));
        Assert.Throws<KeyNotFoundException>(() => inbox.ReadArtifact("other", "owner", task.TaskId));
        var running = inbox.BeginTask(_chat, _chat, "still active");
        Assert.Equal(1, inbox.PurgeExpired(TimeSpan.Zero));
        Assert.Null(inbox.GetTask("agent", task.TaskId));
        Assert.Throws<KeyNotFoundException>(() => inbox.ReadArtifact("agent", "owner", task.TaskId));
        Assert.NotNull(inbox.GetTask("agent", running.TaskId));
        Assert.Empty(inbox.Notifications("agent"));
    }

    [Fact]
    public async Task WaitAnyAndWaitAllPreserveOrderAndCascadeCrossesFinishedIntermediateNodes()
    {
        var token = TestContext.Current.CancellationToken;
        using var inbox = new InboxStore(_profile);
        var parent = inbox.BeginTask(_chat, _chat, "parent", notifyUser: true);
        var child = inbox.BeginTask(_chat, _chat, "child", parentTaskId: parent.TaskId, notifyUser: true);
        var leaf = inbox.BeginTask(_chat, _chat, "leaf", parentTaskId: child.TaskId, notifyUser: true);
        Assert.Equal(parent.TaskId, leaf.RootTaskId);
        Assert.Equal(2, leaf.Depth);
        Assert.False(leaf.NotifyUser);
        Assert.Equal(3, inbox.Tasks("agent", rootTaskId: parent.TaskId).Tasks.Count);
        var first = inbox.Tasks("agent", limit: 1);
        Assert.Equal(leaf.TaskId, Assert.Single(first.Tasks).TaskId);
        Assert.NotNull(first.NextCursor);
        var remaining = inbox.Tasks("agent", cursor: first.NextCursor);
        Assert.Equal([child.TaskId, parent.TaskId], remaining.Tasks.Select(t => t.TaskId));
        inbox.Cancel("agent", "owner", child.TaskId, CancelPolicy.Abandon);
        string[] ids = [parent.TaskId, child.TaskId, leaf.TaskId];
        var any = await inbox.WaitAsync("agent", "owner", ids, true, 0, token);
        Assert.False(any.TimedOut);
        var all = await inbox.WaitAsync("agent", "owner", ids, false, 0, token);
        Assert.True(all.TimedOut);
        var cancelled = inbox.Cancel("agent", "owner", parent.TaskId);
        Assert.Equal(leaf.TaskId, Assert.Single(cancelled.Descendants).TaskId);
        var done = await inbox.WaitAsync("agent", "owner", ids, false, 1, token);
        Assert.False(done.TimedOut);
        Assert.Equal(ids, done.Tasks.Select(t => t.TaskId));
        Assert.All(done.Tasks, task => Assert.Equal(TaskState.Cancelled, task.State));
        Assert.Single(inbox.Notifications("agent"));
    }

    [Fact]
    public void InvalidMetadataAndForeignParentsCannotCreateTasks()
    {
        using var inbox = new InboxStore(_profile);
        var owner = inbox.BeginTask(_chat, _chat, "owner");
        var other = ChatSpec.Create("agent", sessionId: "other");
        Assert.Throws<KeyNotFoundException>(() => inbox.BeginTask(other, other, "forged", parentTaskId: owner.TaskId));
        var nested = JsonSerializer.SerializeToElement(new { a = new { b = new { c = new { d = "value" } } } });
        Assert.Throws<ArgumentException>(() => inbox.BeginTask(_chat, _chat, "deep", metadata: nested));
        Assert.Throws<ArgumentException>(() => inbox.BeginTask(_chat, _chat, "bad", clientRequestId: "line\nbreak"));
        Assert.Throws<ArgumentOutOfRangeException>(() => inbox.BeginTask(_chat, _chat, "infinite", timeoutSeconds: double.NaN));
        Assert.Throws<ArgumentException>(() => inbox.Tasks("agent", cursor: "-1"));
        Assert.Single(inbox.Tasks("agent").Tasks);
    }

    public void Dispose() => Directory.Delete(_profile, recursive: true);
}
