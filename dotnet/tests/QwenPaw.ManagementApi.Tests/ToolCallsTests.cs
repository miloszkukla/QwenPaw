using System.Net;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Runtime;

namespace QwenPaw.ManagementApi.Tests;

public sealed class ToolCallsTests
{
    private static readonly object Confirm = new { run_id = "run-1", confirm = true };

    private static Task<ChatMessage> Start(DesktopServer api, ChatSpec chat, string runId = "run-1")
    {
        RunInfo run = new(runId, chat.Id, DesktopServer.Secret, "fixture", RunState.Running, DateTimeOffset.UtcNow);
        ToolCall call = new(DesktopServer.Secret, "web_fetch", DesktopServer.Secret);
        ToolBinding binding = new(new(call.Name, DesktopServer.Secret, "{}", true), async (_, stop) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stop);
            return new(Role.Tool, DesktopServer.Secret);
        }) { OffloadTimeout = TimeSpan.FromMinutes(2) };
        return api.Host.Offloads.InvokeAsync(chat, run, binding, call, _ => { }, DesktopServer.Stop);
    }

    private static JsonElement Single(JsonElement response)
    {
        Assert.Equal(1, response.GetProperty("count").GetInt32());
        return Assert.Single(response.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task OwnerCanKeepAndCancelTheCorrectInvocationWithoutLeakingProviderFields()
    {
        await using var api = await DesktopServer.Open();
        api.Host.Offloads.SetAutomatic("default", true);
        var work = Start(api, api.Chat);
        var other = Start(api, api.Other);
        var listed = Single(await api.Get("agents/default/tool-calls"));
        var id = listed.GetProperty("tool_call_id").GetString();
        Assert.True(Guid.TryParseExact(id, "N", out _));
        Assert.Equal(api.Chat.Id, listed.GetProperty("chat_id").GetString());
        Assert.Equal("default", listed.GetProperty("agent_id").GetString());
        Assert.Equal("web_fetch", listed.GetProperty("tool_name").GetString());
        Assert.Equal("running", listed.GetProperty("status").GetString());
        Assert.Equal("run-1", listed.GetProperty("run_id").GetString());
        Assert.InRange(listed.GetProperty("elapsed").GetDouble(), 0, 60);
        Assert.InRange(listed.GetProperty("offload_remaining").GetDouble(), 0, 60);
        Assert.True(listed.GetProperty("can_keep").GetBoolean());
        Assert.True(listed.GetProperty("can_move").GetBoolean());
        Assert.True(listed.GetProperty("can_cancel").GetBoolean());
        var otherId = Single(await api.Get("agents/other/tool-calls")).GetProperty("tool_call_id").GetString();
        Assert.NotEqual(id, otherId);

        var path = $"tool-calls/{api.Chat.Id}/{id}";
        var answer = await api.Send(HttpMethod.Post, path + "/keep", Confirm, HttpStatusCode.Accepted);
        Assert.Equal("accepted", answer.GetProperty("status").GetString());
        var item = Single(await api.Get($"tool-calls?chat_id={api.Chat.Id}&limit=1"));
        Assert.Equal("kept", item.GetProperty("status").GetString());
        Assert.False(item.GetProperty("can_keep").GetBoolean());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("offload_remaining").ValueKind);
        await api.Send(HttpMethod.Post, path + "/keep", Confirm, HttpStatusCode.Conflict);
        await api.Send(HttpMethod.Post, path + "/cancel", Confirm, HttpStatusCode.Accepted);
        var result = await work.WaitAsync(TimeSpan.FromSeconds(5), DesktopServer.Stop);
        Assert.True(result.IsError);
        Assert.Equal(DesktopServer.Secret, result.ToolCallId);
        Assert.Empty((await api.Get("tool-calls")).GetProperty("items").EnumerateArray());
        await api.Send(HttpMethod.Post, path + "/cancel", Confirm, HttpStatusCode.Conflict);
        Assert.False(other.IsCompleted);
        await api.Send(HttpMethod.Post, $"agents/other/tool-calls/{api.Other.Id}/{otherId}/cancel", Confirm,
            HttpStatusCode.Accepted);
        Assert.True((await other.WaitAsync(TimeSpan.FromSeconds(5), DesktopServer.Stop)).IsError);
        Assert.Empty(api.Host.Inbox.Tasks(api.Chat.AgentId).Tasks);
        Assert.Empty(api.Model.Requests);
    }

    [Fact]
    public async Task LimitedResponsesCountOnlyMatchingAgentAndChatCalls()
    {
        await using var api = await DesktopServer.Open();
        var second = api.Host.CreateChat("default", "Sibling");
        var firstWork = Start(api, api.Chat);
        var secondWork = Start(api, second, "run-2");
        var foreignWork = Start(api, api.Other);
        var result = await api.Get("tool-calls?limit=1");
        Assert.Equal(2, result.GetProperty("total").GetInt32());
        Single(result);
        var scoped = await api.Get($"tool-calls/{second.Id}?limit=1");
        Assert.Equal(1, scoped.GetProperty("total").GetInt32());
        Assert.Equal("run-2", Single(scoped).GetProperty("run_id").GetString());
        foreach (var chat in new[] { api.Chat, second, api.Other })
        {
            var call = Assert.Single(api.Host.Offloads.ActiveCalls(chat.AgentId, chat.Id));
            Assert.True(api.Host.Offloads.Control(chat.AgentId, call.RunId, call.Id, ToolCallAction.Cancel, chat.Id));
        }
        await Task.WhenAll(firstWork, secondWork, foreignWork).WaitAsync(TimeSpan.FromSeconds(5), DesktopServer.Stop);
    }

    [Theory]
    [InlineData("move")]
    [InlineData("offload")]
    public async Task AHandedOffCallCanOnlyBeStoppedThroughTaskControls(string action)
    {
        await using var api = await DesktopServer.Open();
        var work = Start(api, api.Chat);
        var path = $"agents/default/tool-calls/{api.Chat.Id}";
        var item = Single(await api.Get(path));
        var target = path + "/" + item.GetProperty("tool_call_id").GetString();
        Assert.False(item.GetProperty("can_keep").GetBoolean());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("offload_remaining").ValueKind);
        await api.Send(HttpMethod.Post, target + "/keep", Confirm, HttpStatusCode.Conflict);
        await api.Send(HttpMethod.Post, target + "/" + action, Confirm, HttpStatusCode.Accepted);
        var receipt = await work.WaitAsync(TimeSpan.FromSeconds(5), DesktopServer.Stop);
        var job = Assert.Single(api.Host.Inbox.Tasks(api.Chat.AgentId).Tasks);
        Assert.Contains(job.TaskId, receipt.Text);
        Assert.Empty((await api.Get(path)).GetProperty("items").EnumerateArray());
        await api.Send(HttpMethod.Post, target + "/cancel", Confirm, HttpStatusCode.Conflict);
        Assert.Equal(TaskState.Running, api.Host.Inbox.GetTask(api.Chat.AgentId, job.TaskId)!.State);
        await api.Host.Tasks.CancelAsync(api.Chat.AgentId, api.Chat.SessionId, job.TaskId,
            CancelPolicy.Terminate, DesktopServer.Stop);
        Assert.Equal(TaskState.Cancelled, api.Host.Inbox.GetTask(api.Chat.AgentId, job.TaskId)!.State);
    }

    [Fact]
    public async Task ScopeConfirmationAndInvocationMustMatchBeforeMutation()
    {
        await using var api = await DesktopServer.Open();
        var work = Start(api, api.Chat);
        var second = api.Host.CreateChat("default", "Different");
        var id = Single(await api.Get("tool-calls")).GetProperty("tool_call_id").GetString();
        var path = $"tool-calls/{api.Chat.Id}/{id}/cancel";
        foreach (var body in new object[] { new { confirm = true }, new { run_id = "run-1" },
            new { run_id = "run-1", confirm = false }, new { run_id = "run-1", force = true, confirm = true },
            """{"run_id":"run-2","run_id":"run-1","confirm":true}""" })
            await api.Send(HttpMethod.Post, path, body, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Post, path + "?run_id=run-2", Confirm, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Post, path, new { run_id = "run-2", confirm = true }, HttpStatusCode.Conflict);
        await api.Send(HttpMethod.Post, $"tool-calls/{api.Chat.Id}/stale/cancel", Confirm, HttpStatusCode.Conflict);
        await api.Send(HttpMethod.Post, $"tool-calls/{second.Id}/{id}/cancel", Confirm, HttpStatusCode.Conflict);
        await api.Send(HttpMethod.Post, "agents/other/" + path, Confirm, HttpStatusCode.NotFound);
        await api.Send(HttpMethod.Post, $"tool-calls/{api.Chat.Id}/{id}/extend-deadline", Confirm, HttpStatusCode.NotFound);
        await api.Send(HttpMethod.Get, $"tool-calls/{api.Other.Id}", expected: HttpStatusCode.NotFound);
        await api.Send(HttpMethod.Get, $"tool-calls/{api.Chat.Id}?chat_id={second.Id}", expected: HttpStatusCode.BadRequest);
        foreach (string limit in new[] { "0", "101", "-1", "3.5", "1&limit=2" })
            await api.Send(HttpMethod.Get, $"tool-calls?limit={limit}", expected: HttpStatusCode.BadRequest);
        Assert.Empty((await api.Get($"tool-calls/{second.Id}")).GetProperty("items").EnumerateArray());
        api.Http.DefaultRequestHeaders.Authorization = null;
        await api.Send(HttpMethod.Get, "tool-calls", expected: HttpStatusCode.Unauthorized);
        await api.Send(HttpMethod.Post, path, Confirm, HttpStatusCode.Unauthorized);
        Assert.False(work.IsCompleted);
        Assert.True(api.Host.Offloads.Control(api.Chat.AgentId, "run-1", id!, ToolCallAction.Cancel));
        Assert.True((await work.WaitAsync(TimeSpan.FromSeconds(5), DesktopServer.Stop)).IsError);
    }

    [Fact]
    public async Task LimitedApiDoesNotExposeForegroundTools()
    {
        await using var api = await DesktopServer.Open(limited: true);
        await api.Send(HttpMethod.Get, "tool-calls", expected: HttpStatusCode.NotFound);
        await api.Send(HttpMethod.Post, $"agents/default/tool-calls/{api.Chat.Id}/id/cancel", Confirm,
            HttpStatusCode.NotFound);
    }
}
