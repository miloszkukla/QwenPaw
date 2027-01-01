using System.Net;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.ManagementApi.Tests;

public sealed class ToolCallsRuntimeTests
{
    private sealed class EmptyWorkspace(string root) : IWorkspace
    {
        public string Root => root;
        public IReadOnlyList<ToolDefinition> Tools => [];
        public Task<string> BuildContextAsync(string query, CancellationToken cancellationToken) =>
            Task.FromResult("");
        public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The fixture must only execute the scoped fake tool.");
    }

    [Fact]
    public async Task ApprovedCallCanBeCancelledFromLoopbackAndTheSameTurnContinuesWithAPairedToolError()
    {
        await using var api = await DesktopServer.Open();
        api.Model.AskForWrite = true;
        await using var runtime = new PawRuntime(api.Host.Root, api.Host.Store, api.Model,
            _ => new EmptyWorkspace(api.Host.Root)) { Offloads = api.Host.Offloads };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(DesktopServer.Stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ToolBinding binding = new(new("write_file", "Offline fixture", "{}", true), async (_, stop) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, stop);
            return new(Role.Tool, "unreachable");
        }) { OffloadTimeout = TimeSpan.FromMinutes(2) };
        var live = runtime.Start(api.Chat.Id, "Work only with the offline fixture.",
            options: new RunOptions { ScopedTools = [binding] });
        var path = "agents/default/tool-calls/" + api.Chat.Id;
        await foreach (var frame in live.WatchAsync(timeout.Token))
        {
            if (frame.Approval is not { } approval) continue;
            Assert.False(started.Task.IsCompleted);
            Assert.Empty((await api.Get(path)).GetProperty("items").EnumerateArray());
            Assert.True(runtime.Decide(api.Chat.Id, frame.Info.Id, approval.Id, true));
            break;
        }
        await started.Task.WaitAsync(timeout.Token);
        var item = Assert.Single((await api.Get(path)).GetProperty("items").EnumerateArray());
        var pending = Assert.IsType<ForegroundTool>(live.Snapshot.Foreground);
        Assert.Equal(pending.Id, item.GetProperty("tool_call_id").GetString());
        Assert.Equal(pending.RunId, item.GetProperty("run_id").GetString());
        Assert.NotEqual("write-id", pending.Id);
        await api.Send(HttpMethod.Post, $"{path}/{pending.Id}/cancel",
            new { run_id = pending.RunId, confirm = true }, HttpStatusCode.Accepted);
        var result = await live.Completion.WaitAsync(timeout.Token);
        Assert.Equal(RunState.Completed, result.State);
        Assert.True(api.Model.Refused);
        Assert.Null(live.Snapshot.Foreground);
        var messages = api.Host.Store.History(api.Chat.Id);
        var request = Assert.Single(messages, message => message.ToolCalls != null);
        var resultMessage = Assert.Single(messages, message => message.Role == Role.Tool);
        Assert.True(resultMessage.IsError);
        Assert.Equal(Assert.Single(request.ToolCalls!).Id, resultMessage.ToolCallId);
        Assert.Equal("write_file", resultMessage.ToolName);
        Assert.Contains("owner cancelled", resultMessage.Text);
        Assert.Equal("offline reply", messages.Last().Text);
        Assert.Empty(api.Host.Inbox.Tasks(api.Chat.AgentId).Tasks);
    }
}
