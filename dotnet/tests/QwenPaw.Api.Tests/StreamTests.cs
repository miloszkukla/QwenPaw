using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Api.Tests;

public sealed class StreamTests
{
    private static JsonElement[] Events(string stream) => stream.Split('\n')
        .Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
        .Select(line => JsonSerializer.Deserialize<JsonElement>(line.AsSpan(6))).ToArray();

    [Fact]
    public async Task ReconnectContinuesTheSameModelInvocationAfterTheFirstClientDetaches()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RunningApi.Open();
        var input = new[] { new { role = "user", content = new[] { new { type = "text", text = "hold" } } } };
        string chat, run;
        using (var request = new HttpRequestMessage(HttpMethod.Post, "console/chat")
        {
            Content = JsonContent.Create(new { session_id = "one", user_id = "lee", input })
        })
        using (var first = await host.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token))
        {
            first.EnsureSuccessStatusCode();
            Assert.Equal("text/event-stream", first.Content.Headers.ContentType!.MediaType);
            chat = Assert.Single(first.Headers.GetValues("X-QwenPaw-Chat-Id"));
            run = Assert.Single(first.Headers.GetValues("X-QwenPaw-Run-Id"));
            using var reader = new StreamReader(await first.Content.ReadAsStreamAsync(token));
            var delta = Assert.Single(Events((await reader.ReadLineAsync(token))!));
            Assert.True(delta.GetProperty("delta").GetBoolean());
            Assert.Equal("hello", delta.GetProperty("text").GetString());
        }

        Assert.Equal(run, (await host.Get($"chats/{chat}/status")).GetProperty("run_id").GetString());
        var wrong = await host.Http.PostAsJsonAsync("console/chat",
            new { expected_chat_id = chat, session_id = "wrong", reconnect = true }, token);
        Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        var stale = await host.Post($"console/chat/stop?chat_id={chat}&expected_run_id=wrong", new { });
        Assert.False(stale.GetProperty("stopped").GetBoolean());

        using var reconnect = new HttpRequestMessage(HttpMethod.Post, "console/chat")
        {
            Content = JsonContent.Create(new { expected_chat_id = chat, expected_run_id = run, reconnect = true })
        };
        using var second = await host.Http.SendAsync(reconnect, HttpCompletionOption.ResponseHeadersRead, token);
        Assert.Equal(run, Assert.Single(second.Headers.GetValues("X-QwenPaw-Run-Id")));
        host.Continue.SetResult();
        var events = Events(await second.Content.ReadAsStringAsync(token));
        Assert.Contains(events, e => e.TryGetProperty("type", out var type) && type.GetString() == "replay_end");
        Assert.Equal("completed", events[^1].GetProperty("status").GetString());
        var message = events[^1].GetProperty("output")[0];
        Assert.Equal("hello world", message.GetProperty("content")[0].GetProperty("text").GetString());
        var history = await host.Http.GetStringAsync($"chats/{chat}", token);
        Assert.DoesNotContain("private headline", history);
        Assert.DoesNotContain("internal reasoning", history);
        Assert.Contains("private headline", host.Store.History(chat).Last().Text);
        Assert.Single(host.Store.Runs(chat));
        Assert.Equal(2, host.Store.History(chat).Count);
        var replay = Events(await host.Http.GetStringAsync($"runs/{run}/events", token));
        Assert.Equal(message.GetProperty("id").GetString(), replay[0].GetProperty("id").GetString());
        Assert.Equal(run, replay[^1].GetProperty("id").GetString());
    }

    [Fact]
    public async Task CancelIsRunScopedAndAnErrorDoesNotExposeRawProviderDetails()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RunningApi.Open();
        var chat = (await host.Post("chats", new { name = "cancel" })).GetProperty("id").GetString();
        var run = (await host.Post($"chats/{chat}/runs", new { prompt = "hold" })).GetProperty("run_id").GetString();
        var second = await host.Http.PostAsJsonAsync($"chats/{chat}/runs", new { prompt = "busy" }, token);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.True((await host.Post($"runs/{run}/cancel", new { })).GetProperty("stopped").GetBoolean());
        var replay = Events(await host.Http.GetStringAsync($"runs/{run}/events", token));
        Assert.Equal("cancelled", replay[^1].GetProperty("status").GetString());
        var failed = await host.Post($"chats/{chat}/runs", new { prompt = "fail" });
        var id = failed.GetProperty("run_id").GetString();
        var output = await host.Http.GetStringAsync($"runs/{id}/events", token);
        Assert.DoesNotContain("private-provider-details", output);
        Assert.Equal("failed", Events(output)[^1].GetProperty("status").GetString());
        Assert.False((await host.Post($"runs/{run}/cancel", new { })).GetProperty("stopped").GetBoolean());
        Assert.Equal(RunState.Failed, host.Store.GetRun(id!)!.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApprovalIsBoundToOneAgentSessionRunAndRequest(bool approve)
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RunningApi.Open();
        var chat = (await host.Post("chats", new { session_id = "s", user_id = "lee" })).GetProperty("id").GetString();
        var run = (await host.Post($"chats/{chat}/runs", new { prompt = "ask" })).GetProperty("run_id").GetString();
        var item = await host.WaitForApproval();
        var request = item.GetProperty("request_id").GetString();
        Assert.Equal("add_entry", item.GetProperty("tool_name").GetString());
        Assert.Equal(run, item.GetProperty("run_id").GetString());
        Assert.Equal(0, (await host.Get("agents/other/approval/list")).GetProperty("count").GetInt32());
        var wrong = await host.Http.PostAsJsonAsync("approval/approve",
            new { request_id = request, session_id = "wrong" }, token);
        Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        var unsupported = await host.Http.PostAsJsonAsync("approval/approve",
            new { request_id = request, session_id = "s", scope = "similar" }, token);
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal(0, host.Invocations);
        var action = approve ? "approval/approve" : "approval/deny";
        var body = new { request_id = request, session_id = "s", user_id = "lee", run_id = run, chat_id = chat };
        Assert.True((await host.Post(action, body)).GetProperty("success").GetBoolean());
        var events = Events(await host.Http.GetStringAsync($"runs/{run}/events", token));
        Assert.Equal("completed", events[^1].GetProperty("status").GetString());
        Assert.Single(events, e => e.TryGetProperty("type", out var type) && type.GetString() == "plugin_call_output");
        Assert.Equal(approve ? 1 : 0, host.Invocations);
        Assert.Equal(!approve, Assert.Single(host.Store.History(chat!), m => m.Role == Role.Tool).IsError);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Http.PostAsJsonAsync(action, body, token)).StatusCode);
    }
}
