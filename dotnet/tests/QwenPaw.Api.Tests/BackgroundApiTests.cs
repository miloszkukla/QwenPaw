using System.Net;
using System.Net.Http.Json;
using QwenPaw.Inbox;

namespace QwenPaw.Api.Tests;

public sealed class BackgroundApiTests
{
    [Fact]
    public async Task StartingAnotherHostPreservesAnActiveTaskAndItsPendingApproval()
    {
        var token = TestContext.Current.CancellationToken;
        await using var first = await RunningApi.Open();
        var body = new { session_id = "same", prompt = "ask", client_request_id = "retry" };
        var task = (await first.Post("console/chat/task", body)).GetProperty("task_id").GetString()!;
        var pending = await first.WaitForApproval();
        var approval = pending.GetProperty("request_id").GetString()!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (first.Inbox.Pending("default").Count == 0)
            await Task.Delay(20, limit.Token);

        await using (var second = await RunningApi.Open(first.Profile))
        {
            var status = await second.Get($"console/chat/task/{task}?caller_session_id=same");
            Assert.Equal("running", status.GetProperty("state").GetString());
            var stillPending = Assert.Single(second.Inbox.Pending("default"));
            Assert.Equal(approval, stillPending.Decision!.Id);
            Assert.Equal(DecisionState.Pending, stillPending.Decision.State);
            var duplicate = await second.Post("console/chat/task", body);
            Assert.Equal(task, duplicate.GetProperty("task_id").GetString());
            var denied = await second.Http.PostAsJsonAsync("approval/approve",
                new { request_id = approval, session_id = "same" }, token);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            Assert.Single(first.Inbox.Pending("default"));
            Assert.Equal(0, first.Invocations);
        }

        Assert.True((await first.Post("approval/approve", new { request_id = approval, session_id = "same" }))
            .GetProperty("success").GetBoolean());
        var done = await first.Post("console/chat/tasks/wait", new { caller_session_id = "same", task_ids = new[] { task } });
        Assert.True(done.GetProperty("satisfied").GetBoolean());
        Assert.Equal("completed", done.GetProperty("tasks")[0].GetProperty("state").GetString());
        Assert.Equal(1, first.Invocations);
        Assert.Empty(first.Inbox.Pending("default"));
        var decision = Assert.Single(first.Inbox.Query("default", sourceTypes: ["approval"]).Events);
        Assert.Equal(DecisionState.Approved, decision.Decision!.State);
        Assert.Single(first.Store.Runs());
        var events = await first.Get("console/inbox/events?source_type=task");
        var message = Assert.Single(events.GetProperty("events").EnumerateArray());
        var run = message.GetProperty("payload").GetProperty("run_id").GetString();
        var trace = await first.Get($"console/inbox/traces/{run}");
        Assert.Equal(4, trace.GetProperty("events").GetArrayLength());
        Assert.DoesNotContain("private headline", trace.GetRawText());
        var notices = await first.Get("console/push-messages");
        Assert.Single(notices.GetProperty("notification_events").EnumerateArray());
        var read = await first.Post("console/inbox/read", new { all = true, source_types = new[] { "task" } });
        Assert.Equal(1, read.GetProperty("updated").GetInt32());
        var list = await first.Get("console/chat/tasks?caller_session_id=same&state=completed");
        Assert.Single(list.GetProperty("tasks").EnumerateArray());
        var all = await first.Get("console/chat/tasks?caller_session_id=same");
        Assert.Single(all.GetProperty("tasks").EnumerateArray());
    }

    [Fact]
    public async Task TimeoutCancelsTheProviderAndSseReportsTheTerminalState()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RunningApi.Open();
        var task = (await host.Post("console/chat/task", new { session_id = "s", prompt = "hold", timeout = "1" }))
            .GetProperty("task_id").GetString()!;
        var events = await host.Http.GetStringAsync($"console/chat/task/{task}/events?caller_session_id=s", token);
        Assert.Contains("event: state", events);
        Assert.Contains("event: end", events);
        Assert.Contains("\"state\":\"timed_out\"", events);
        var status = await host.Get($"console/chat/task/{task}");
        Assert.Equal("finished", status.GetProperty("status").GetString());
        Assert.Equal("timed_out", status.GetProperty("state").GetString());
        Assert.Single(host.Inbox.Notifications("default"));
    }

    [Fact]
    public async Task TaskControlAndArtifactDownloadRequireTheOwningAgentAndSession()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await RunningApi.Open();
        var data = await host.Post("console/chat/task", new { session_id = "s", prompt = "hold" });
        var id = data.GetProperty("task_id").GetString()!;
        var bad = await host.Http.PostAsJsonAsync($"console/chat/task/{id}/cancel?caller_session_id=other", new { }, token);
        Assert.Equal(HttpStatusCode.NotFound, bad.StatusCode);
        var foreign = await host.Http.GetAsync($"agents/other/console/chat/task/{id}?caller_session_id=s", token);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        var cancelled = await host.Post($"console/chat/task/{id}/cancel?caller_session_id=s&cascade=terminate", new { });
        Assert.True(cancelled.GetProperty("cancelled").GetBoolean());
        Assert.Equal("cancelled", cancelled.GetProperty("state").GetString());
        Assert.Empty(host.Runtime.Active);

        var chat = Assert.Single(host.Store.Chats("default"));
        var result = host.Inbox.BeginTask(chat, chat, "artifact");
        var json = System.Text.Json.JsonSerializer.SerializeToElement(new { result = new string('x', 50000) });
        host.Inbox.Finish("default", "s", result.TaskId, new TaskResult(TaskState.Completed, Result: json));
        var url = $"console/chat/task/{result.TaskId}/artifacts/result.json";
        Assert.Equal(HttpStatusCode.NotFound, (await host.Http.GetAsync(url + "?caller_session_id=wrong", token)).StatusCode);
        var raw = await host.Get(url + "?caller_session_id=s");
        Assert.Equal(50000, raw.GetProperty("result").GetString()!.Length);
    }

    [Fact]
    public async Task ConsolePushesAreConsumedByTheirSessionAndOtherAgentsRemainIsolated()
    {
        await using var host = await RunningApi.Open();
        await host.Post("messages/send", new { channel = "console", target_session = "target", target_user = "lee", text = "News" });
        var recent = await host.Get("console/push-messages");
        Assert.Equal("News", recent.GetProperty("messages")[0].GetProperty("text").GetString());
        var other = await host.Get("agents/other/console/push-messages?session_id=target");
        Assert.Empty(other.GetProperty("messages").EnumerateArray());
        var received = await host.Get("console/push-messages?session_id=target");
        Assert.Single(received.GetProperty("messages").EnumerateArray());
        var consumed = await host.Get("console/push-messages?session_id=target");
        Assert.Empty(consumed.GetProperty("messages").EnumerateArray());
    }
}
