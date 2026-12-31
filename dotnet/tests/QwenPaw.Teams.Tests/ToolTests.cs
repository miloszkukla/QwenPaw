using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Inbox;

namespace QwenPaw.Teams.Tests;

public sealed class ToolTests
{
    [Fact]
    public async Task OptInCatalogUsesTheExistingRuntimeForOnlyOneExactApproval()
    {
        using var profile = new TeamProfile();
        await using var app = profile.Open();
        var tools = app.Team.Bind(app.Caller);
        Assert.Equal(7, tools.Count);
        Assert.Equal(["cancel_agent_task", "chat_with_agent", "spawn_subagent", "submit_to_agent"],
            tools.Where(t => t.Definition.RequiresApproval).Select(t => t.Definition.Name).Order());
        Assert.DoesNotContain(tools, t => t.Definition.Name is "list_agents" or "delegate_to_agent");

        var denied = app.Runtime.Start(app.Id, "parent");
        await app.Wait(() => denied.Snapshot.Approval != null || denied.Snapshot.IsTerminal);
        var first = denied.Snapshot.Approval!;
        Assert.NotNull(first);
        Assert.Empty(app.Team.List(app.Id).Tasks);
        Assert.False(app.Tasks.Decide(first with { Call = first.Call with { Arguments = "{}" } }, true));
        Assert.True(app.Tasks.Decide(first, false));
        await denied.Completion.WaitAsync(app.Token);
        Assert.Empty(app.Team.List(app.Id).Tasks);

        var allowed = app.Runtime.Start(app.Id, "parent");
        await app.Wait(() => allowed.Snapshot.Approval != null || allowed.Snapshot.IsTerminal);
        var second = allowed.Snapshot.Approval!;
        Assert.NotNull(second);
        Assert.False(app.Tasks.Decide(first, true));
        Assert.True(app.Tasks.Decide(second, true));
        Assert.Equal(RunState.Completed, (await allowed.Completion.WaitAsync(app.Token)).State);
        var child = Assert.Single(app.Team.List(app.Id).Tasks);
        Assert.Equal(TaskState.Completed, child.State);
        var outcome = Assert.Single(app.Store.Messages(app.Id, allowed.Snapshot.Info.Id), r => r.Message.Role == Role.Tool);
        Assert.Contains("reply to child", outcome.Message.Text);
        Assert.DoesNotContain("private", outcome.Message.Text);
    }

    [Fact]
    public async Task SubmitListWaitInspectAndCancelAreLinkedByTheOwnedTaskId()
    {
        using var profile = new TeamProfile();
        await using var app = profile.Open();
        var response = await app.Call("submit_to_agent",
            """{"to_agent":"other","text":"hold","task_timeout":"60","metadata":{"topic":"audit"},"client_request_id":"xyz"}""");
        Assert.False(response.IsError, response.Text);
        var task = Assert.Single(app.Team.List(app.Id).Tasks);
        Assert.Contains(task.TaskId, response.Text);
        Assert.Contains(task.TargetSessionId, response.Text);
        Assert.Contains("audit", (await app.Call("list_agent_tasks", """{"state":"running"}""")).Text);
        var args = JsonSerializer.Serialize(new { task_id = task.TaskId });
        await app.Wait(() => app.Team.Progress(app.Id, task.TaskId).Preview != null);
        var progress = await app.Call("check_agent_task", args);
        Assert.Contains("partial reply", progress.Text);
        Assert.DoesNotContain("pending", progress.Text);
        var wait = await app.Call("wait_agent_tasks", JsonSerializer.Serialize(new
        {
            task_ids = JsonSerializer.Serialize(new[] { task.TaskId }),
            timeout = "0",
            mode = "any"
        }));
        Assert.Contains("Tasks continue", wait.Text);
        var cancel = await app.Call("cancel_agent_task", args);
        Assert.Contains("cancelled", cancel.Text);
        Assert.True((await app.Call("check_agent_task", args)).IsError);
    }

    [Fact]
    public async Task ForegroundAndStringifiedBatchArgumentsWorkAndResultsStayOrdered()
    {
        using var profile = new TeamProfile();
        await using var app = profile.Open();
        var foreground = await app.Call("chat_with_agent", """{"to_agent":"other","text":"question","timeout":"30"}""");
        Assert.Contains("[SESSION:", foreground.Text);
        Assert.Contains("reply to [Agent main requesting] question", foreground.Text);
        var batch = JsonSerializer.Serialize(new object[]
        {
            new { task = "worker one", allowed_tools = "[]", skills = "[]", fork = "false" },
            new { task = "worker two", allowed_tools = new[] { "get_current_time" }, timeout = "35" }
        });
        var result = await app.Call("spawn_subagent", JsonSerializer.Serialize(new { task = "", batch }));
        Assert.False(result.IsError, result.Text);
        var tasks = app.Team.List(app.Id).Tasks.Where(t => t.TargetAgentId == "main").OrderBy(t => t.Title).ToArray();
        Assert.Equal(2, tasks.Length);
        Assert.True(result.Text.IndexOf(tasks[0].TaskId, StringComparison.Ordinal) <
                    result.Text.IndexOf(tasks[1].TaskId, StringComparison.Ordinal));
        var ids = tasks.Select(t => t.TaskId).ToArray();
        var wait = await app.Call("wait_agent_tasks", JsonSerializer.Serialize(new { task_ids = ids }));
        Assert.Contains("worker one", wait.Text);
        Assert.Contains("worker two", wait.Text);
        Assert.All(tasks, t => Assert.Equal(TaskState.Completed, app.Team.Get(app.Id, t.TaskId).State));
    }

    [Theory]
    [InlineData("submit_to_agent", """{"text":"x","to_agent":"other","from_agent":"forged"}""")]
    [InlineData("submit_to_agent", """{"text":"x","to_agent":"other","to_agent":"main"}""")]
    [InlineData("spawn_subagent", """{"task":"x","fork":"maybe"}""")]
    [InlineData("spawn_subagent", """{"task":"x","timeout":"NaN"}""")]
    [InlineData("spawn_subagent", """{"task":"","batch":[{"task":"abc"},{"task":"z","skills":123}]}""")]
    [InlineData("spawn_subagent", """{"task":"x","batch":[{"task":"abc"}]}""")]
    [InlineData("wait_agent_tasks", """{"task_ids":["task-x"],"mode":"bad"}""")]
    [InlineData("cancel_agent_task", """{"task_id":"task-x","cascade":"bad"}""")]
    public async Task MalformedOrForgedCallsNeverStartWork(string name, string json)
    {
        using var profile = new TeamProfile();
        await using var app = profile.Open();
        var result = await app.Call(name, json);
        Assert.True(result.IsError);
        Assert.Equal(name, result.ToolName);
        Assert.Equal("test-call", result.ToolCallId);
        Assert.Empty(app.Team.List(app.Id).Tasks);
        Assert.Single(app.Store.Chats("main"));
        Assert.Empty(app.Requests);
    }
}
