using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Runtime;
using QwenPaw.Web;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAnApprovedCallMovesToInboxAndItRunsOnce(bool allow)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var answer = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = _host.CreateChat("default");
        int executions = 0;
        var binding = new ToolBinding(new("review_totals", "review", "{}", true), (_, token) =>
        {
            Interlocked.Increment(ref executions);
            return answer.Task.WaitAsync(token);
        }) { OffloadTimeout = TimeSpan.FromMinutes(1) };
        _loop.Call = new("id", binding.Definition.Name, "{}");
        var run = _host.Runtime.Start(chat.Id, "first", options: new() { ScopedTools = [binding] });
        bool approved = false, moved = false;
        await foreach (var frame in run.WatchAsync(limit.Token))
        {
            if (frame.Approval is { } approval && !approved)
            {
                Assert.Null(frame.Foreground);
                Assert.Equal(0, executions);
                Assert.False(_host.Offloads.Decide(approval.RunId, approval.Id, true));
                approved = _host.Tasks.Decide(approval, allow);
            }
            if (frame.Foreground is { } current && !moved)
            {
                Assert.True(allow && approved);
                Assert.Equal(run.Snapshot.Info.Id, current.RunId);
                moved = _host.Offloads.Decide(current.RunId, current.Id, true);
            }
        }
        Assert.Equal(RunState.Completed, (await run.Completion).State);
        Assert.True(approved);
        Assert.Equal(allow, moved);
        Assert.Equal(allow ? 1 : 0, executions);
        Assert.Null(run.Snapshot.Foreground);
        var tool = Assert.Single(_host.Store.History(chat.Id), m => m.Role == Role.Tool);
        Assert.Equal(!allow, tool.IsError);
        if (!allow)
        {
            Assert.Empty(_host.Inbox.Tasks(chat.AgentId).Tasks);
            return;
        }

        var job = Assert.Single(_host.Inbox.Tasks(chat.AgentId).Tasks);
        Assert.Contains(job.TaskId, tool.Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.DeleteConversationAsync(chat.Id));
        Assert.Throws<InvalidOperationException>(() => _host.SaveSecurity("default", new()));
        answer.SetResult(new(Role.Tool, "total 382"));
        await _host.Offloads.WaitAsync(chat.Id, limit.Token);
        Assert.Equal(TaskState.Completed, _host.Inbox.GetTask(chat.AgentId, job.TaskId)!.State);
        _loop.Call = new("check", "background_tool_result", JsonSerializer.Serialize(new { task_id = job.TaskId }));
        var second = _host.Runtime.Start(chat.Id, "read result");
        Assert.Equal(RunState.Completed, (await second.Completion.WaitAsync(limit.Token)).State);
        Assert.Contains("total 382", _loop.Result!.Text);
        Assert.False(_loop.Result.IsError);
        Assert.Equal(1, executions);
        await _host.DeleteConversationAsync(chat.Id);
    }

    [Fact]
    public async Task TerminateWaitsForTheBackgroundToolToReleaseTheWorkspace()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var chat = _host.CreateChat("default");
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var binding = new ToolBinding(new("review_totals", "review", "{}", true), async (_, token) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { stopped.TrySetResult(); }
            return new(Role.Tool, "late reply");
        }) { OffloadTimeout = TimeSpan.FromMinutes(1) };
        _loop.Call = new("id", binding.Definition.Name, "{}");
        var run = _host.Runtime.Start(chat.Id, "first", options: new() { ScopedTools = [binding] });
        await foreach (var frame in run.WatchAsync(limit.Token))
        {
            if (frame.Approval is { } approval) _host.Tasks.Decide(approval, true);
            if (frame.Foreground is { } current) _host.Offloads.Decide(current.RunId, current.Id, true);
        }
        var job = Assert.Single(_host.Inbox.Tasks(chat.AgentId).Tasks);
        var result = await _host.Tasks.CancelAsync(chat.AgentId, chat.SessionId, job.TaskId, CancelPolicy.Terminate, limit.Token);
        Assert.True(result.Cancelled);
        Assert.True(stopped.Task.IsCompleted);
        _host.SaveSecurity("default", new());
        Assert.Equal(TaskState.Cancelled, _host.Inbox.GetTask(chat.AgentId, job.TaskId)!.State);
    }

    [Fact]
    public async Task NoOffloadToolForEmptyRestrictedOrRemoteTurns()
    {
        var chat = _host.CreateChat("default");
        async Task Check(bool expected, ChatSpec selected, RunOptions? options = null)
        {
            var run = _host.Runtime.Start(selected.Id, "test", options: options);
            Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
            Assert.Equal(expected, _loop.Tools.Any(t => t.Name == "background_tool_result"));
        }
        await Check(false, chat);
        _host.SaveWebOptions(chat.AgentId, new WebOptions { FetchEnabled = true });
        await Check(true, chat);
        await Check(false, chat, RunOptions.ScrollOnly());
        await Check(false, chat, new(Interactive: false));
        await Check(false, chat, new(AllowDelegation: false));
        await Check(false, chat, new(AllowedTools: ["web_fetch", "background_tool_result"]));
        var remote = ChatSpec.Create(chat.AgentId, userId: "visitor", channel: "external");
        _host.Store.SaveChat(remote);
        await Check(false, remote);
        _host.SaveWebOptions(chat.AgentId, new());
        _host.SaveAgent(_host.CurrentAgent with { ShellEnabled = true });
        await Check(true, chat);
        _host.SaveAgent(_host.CurrentAgent with { DisabledTools = ["background_tool_result"] });
        await Check(false, chat);
    }

    [Fact]
    public async Task RecreatingAnAgentDoesNotReenableAutomaticOffload()
    {
        AgentProfile agent = new("ops", "Ops", "Check local jobs.", "codex");
        _host.SaveAgent(agent, create: true);
        _host.Offloads.SetAutomatic(agent.Id, true);
        await _host.DeleteAgentAsync(agent.Id);
        _host.SaveAgent(agent, create: true);
        Assert.False(_host.Offloads.Automatic(agent.Id));
    }
}
