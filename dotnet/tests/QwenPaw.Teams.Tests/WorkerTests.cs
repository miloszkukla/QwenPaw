using QwenPaw.Core;
using QwenPaw.Inbox;

namespace QwenPaw.Teams.Tests;

public sealed class WorkerTests
{
    [Fact]
    public async Task DefaultWorkerStartsFreshAndForkCopiesOnlyVisibleSettledDialogue()
    {
        using var profile = new TeamProfile();
        await using var app = profile.Open();
        app.Store.Append(app.Id, new ChatMessage(Role.User, "prior user request"));
        app.Store.Append(app.Id, new ChatMessage(Role.Assistant, "prior answer\n⟦internal marker⟧", Reasoning: "hidden thoughts"));
        app.Store.Append(app.Id, new ChatMessage(Role.Tool, "private tool data", ToolCallId: "orphan"));
        app.Store.Append(app.Id, new ChatMessage(Role.Assistant, "unfinished", IsPartial: true));

        var fresh = await app.Team.RunSubagentAsync(app.Id, new("work", AllowedTools: []), app.Token);
        Assert.Equal("reply to work", fresh.Text);
        Assert.True(app.Requests.TryPeek(out var request));
        Assert.Empty(request.Tools);
        Assert.DoesNotContain(request.History, m => m.Text.Contains("prior", StringComparison.Ordinal));
        var fork = await app.Team.RunSubagentAsync(app.Id, new("different work", Fork: true,
            AllowedTools: ["list_files", "get_current_time"]), app.Token);
        var child = app.Store.GetChat(fork.Task.TargetChatId)!;
        Assert.Equal(app.Id, child.ParentChatId);
        Assert.Equal("main", child.AgentId);
        Assert.Equal("subagent", child.Source);
        Assert.Empty(app.Team.Bind(child));
        Assert.NotEqual(fresh.Task.TargetChatId, fork.Task.TargetChatId);
        var inherited = app.Store.History(child.Id).Take(2).ToArray();
        Assert.Equal(["prior user request", "prior answer"], inherited.Select(m => m.Text));
        Assert.All(inherited, message => Assert.Null(message.Reasoning));
        Assert.DoesNotContain(app.Store.History(child.Id), m => m.IsPartial || m.Role == Role.Tool);
        Assert.Equal(["get_current_time", "list_files"], app.Requests.Last().Tools.Select(t => t.Name).Order());
        Assert.Equal(4, app.Store.History(app.Id).Count);
    }

    [Fact]
    public async Task SkillWhitelistOmitsOtherSkillsMemoryAndAllIndirectFileTools()
    {
        using var profile = new TeamProfile();
        await using var app = profile.Open();
        var workspace = app.Workspace("main");
        await workspace.WriteTextAsync("MEMORY.md", "workspace-secret", app.Token);
        workspace.SaveSkill("one", "# first instruction");
        workspace.SaveSkill("two", "# unrelated instruction");
        workspace.SetSkillEnabled("one", true);
        workspace.SetSkillEnabled("two", true);
        await app.Team.RunSubagentAsync(app.Id, new("study", Skills: ["one"]), app.Token);
        var request = Assert.Single(app.Requests);
        Assert.Contains(request.History, m => m.Text.Contains("first instruction", StringComparison.Ordinal));
        Assert.DoesNotContain(request.History, m => m.Text.Contains("unrelated instruction", StringComparison.Ordinal) ||
            m.Text.Contains("workspace-secret", StringComparison.Ordinal));
        Assert.Equal(["get_current_time", "get_token_usage"], request.Tools.Select(t => t.Name).Order());
        Assert.Throws<ArgumentException>(() => app.Team.Spawn(app.Id, new("bypass", AllowedTools: ["read_file"], Skills: ["one"])));
        workspace.SetSkillEnabled("one", false);
        Assert.Throws<ArgumentException>(() => app.Team.Spawn(app.Id, new("bypass", Skills: ["one"])));
        var empty = await app.Team.RunSubagentAsync(app.Id, new("none", Skills: [], AllowedTools: []), app.Token);
        Assert.Equal(TaskState.Completed, empty.Task.State);
        Assert.Empty(app.Requests.Last().Tools);
        Assert.DoesNotContain(app.Requests.Last().History, m => m.Text.Contains("workspace-secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWorkerCannotMutateFilesWithoutAnInteractiveApproval()
    {
        using var profile = new TeamProfile();
        await using var app = profile.Open();
        var task = await app.Finished(app.Team.Spawn(app.Id, new("try write", AllowedTools: ["write_file"])));
        var outcome = Assert.Single(app.Store.History(task.TargetChatId), m => m.Role == Role.Tool);
        Assert.True(outcome.IsError);
        Assert.Empty(app.Inbox.Pending("main"));
        Assert.DoesNotContain(app.Workspace("main").ListFiles(), f => f.Name == "output.md");
    }

    [Fact]
    public async Task InvalidBatchIsRejectedBeforeAnyWorkerStarts()
    {
        using var profile = new TeamProfile();
        await using var app = profile.Open();
        await Assert.ThrowsAsync<ArgumentException>(() => app.Team.SpawnBatchAsync(app.Id,
            [new("ok"), new("invalid", TimeoutSeconds: -1)], app.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => app.Team.SpawnBatchAsync(app.Id,
            [new("a", ClientRequestId: "same"), new("b", ClientRequestId: "same")], app.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => app.Team.SpawnBatchAsync(app.Id,
            Enumerable.Repeat(new SubagentRequest("worker"), 11).ToArray(), app.Token));
        Assert.Empty(app.Team.List(app.Id).Tasks);
        Assert.Single(app.Store.Chats("main"));
        Assert.Empty(app.Requests);
    }

    [Fact]
    public async Task CapacityIsSharedAcrossHostsAndReleasingOneTaskAllowsANewOne()
    {
        using var profile = new TeamProfile();
        await using var app = profile.Open();
        await using var other = profile.Open();
        var requests = Enumerable.Range(0, 10).Select(i => new SubagentRequest($"{i} hold", AllowedTools: [])).ToArray();
        var results = await app.Team.SpawnBatchAsync(app.Id, requests, app.Token);
        Assert.All(results, r =>
        {
            Assert.Null(r.Error);
            Assert.Equal(requests[r.Index].Task, r.Task!.Title);
        });
        Assert.Equal(10, results.Select(r => r.Task!.TargetSessionId).Distinct().Count());
        Assert.Throws<InvalidOperationException>(() => other.Team.Spawn(other.Id, new("eleventh")));
        var cancelled = await app.Team.CancelAsync(app.Id, results[0].Task!.TaskId, CancelPolicy.Terminate, app.Token);
        Assert.True(cancelled.Cancelled);
        var next = other.Team.Spawn(other.Id, new("new worker"));
        Assert.Equal(TaskState.Completed, (await other.Finished(next)).State);
        var page = other.Team.List(other.Id, TaskState.Running, limit: 3);
        Assert.Equal(3, page.Tasks.Count);
        Assert.NotNull(page.NextCursor);
        var more = other.Team.List(other.Id, TaskState.Running, cursor: page.NextCursor);
        Assert.Equal(6, more.Tasks.Count);
        Assert.Empty(more.Tasks.Select(t => t.TaskId).Intersect(page.Tasks.Select(t => t.TaskId)));
        app.Continue.SetResult();
        var joined = await app.Team.WaitAsync(app.Id, results.Select(r => r.Task!.TaskId).ToArray(),
            timeoutSeconds: 15, cancellationToken: app.Token);
        Assert.False(joined.TimedOut);
        Assert.Equal(9, joined.Tasks.Count(t => t.State == TaskState.Completed));
    }

    [Fact]
    public async Task ConcurrentDuplicateSubmissionsCreateOneWorkerAndOneRun()
    {
        using var profile = new TeamProfile();
        await using var first = profile.Open();
        await using var second = profile.Open();
        var request = new SubagentRequest("once", ClientRequestId: "request-key");
        var tasks = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            (i % 2 == 0 ? first : second).Team.Spawn(first.Id, request), first.Token)));
        var task = await first.Finished(tasks[0]);
        Assert.All(tasks, other => Assert.Equal(task.TaskId, other.TaskId));
        Assert.Equal(2, first.Store.Chats("main").Count);
        Assert.Single(first.Store.Runs(task.TargetChatId));
        Assert.Equal(1, first.Requests.Count + second.Requests.Count);
    }
}
