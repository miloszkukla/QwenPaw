using System.Net;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Loops;

namespace QwenPaw.ManagementApi.Tests;

public sealed class WorkflowTests
{
    [Fact]
    public async Task MissionExecutionRequiresReviewedRevisionAndAnExplicitConfirmation()
    {
        await using var api = await DesktopServer.Open();
        var path = $"chats/{api.Chat.Id}/loops";
        var start = new
        {
            mode = "mission",
            objective = "Review the local report",
            verification_instructions = "Check the summary",
            max_iterations = 3,
            max_tokens = 5000,
            confirm = true
        };
        await api.Send(HttpMethod.Post, path, start with { confirm = false }, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Post, path, start with { max_iterations = 101 }, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Post, "agents/other/" + path, start, HttpStatusCode.NotFound);
        Assert.Empty(api.Model.Requests);
        var run = await api.Post(path, start);
        var info = await api.Finished(run.GetProperty("run_id").GetString()!);
        Assert.Equal(RunState.Completed, info.State);
        var state = (await api.Get(path + "?mode=mission"))[0];
        Assert.Equal("awaiting_confirmation", state.GetProperty("phase").GetString());
        var id = state.GetProperty("id").GetString();
        long revision = state.GetProperty("revision").GetInt64();
        string session = path + "/" + id;
        var detail = await api.Get(session);
        Assert.Equal("Review", detail.GetProperty("stories")[0].GetProperty("title").GetString());
        Assert.False(detail.TryGetProperty("last_output", out _));
        Assert.False(detail.TryGetProperty("events", out _));
        await api.Send(HttpMethod.Post, session + "/confirm", new { confirm = true }, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Post, session + "/confirm", new { confirm = true, revision = revision - 1 },
            HttpStatusCode.Conflict);
        await api.Send(HttpMethod.Post, session + "/run", new { confirm = true }, HttpStatusCode.Conflict);
        await api.Send(HttpMethod.Post, "agents/other/" + session + "/confirm", new { confirm = true, revision },
            HttpStatusCode.NotFound);
        Assert.Single(api.Model.Requests);
        var execution = await api.Post(session + "/confirm", new { confirm = true, revision });
        var completed = await api.Finished(execution.GetProperty("run_id").GetString()!);
        Assert.Equal(RunState.Completed, completed.State);
        Assert.Equal(3, api.Model.Requests.Count);
        Assert.Equal("completed", (await api.Get(session)).GetProperty("phase").GetString());
    }

    [Fact]
    public async Task GoalCanPauseCancelAndResumeOnlyWithinItsParentChat()
    {
        await using var api = await DesktopServer.Open();
        var ready = api.Host.Loops.CreateGoal(api.Chat.Id, "One local task");
        var path = $"chats/{api.Chat.Id}/loops/{ready.Id}";
        await api.Send(HttpMethod.Post, path + "/pause", expected: HttpStatusCode.BadRequest);
        var paused = await api.Post(path + "/pause", new { confirm = true });
        Assert.Equal("paused", paused.GetProperty("phase").GetString());
        await api.Send(HttpMethod.Post, path + "/resume", new { confirm = true, max_tokens = 0 }, HttpStatusCode.BadRequest);
        var run = await api.Post(path + "/resume", new { confirm = true, max_iterations = 3 });
        Assert.Equal(RunState.Completed, (await api.Finished(run.GetProperty("run_id").GetString()!)).State);
        Assert.Equal("completed", (await api.Get(path)).GetProperty("phase").GetString());

        var second = api.Host.Loops.CreateGoal(api.Chat.Id, "Next local task");
        var next = $"chats/{api.Chat.Id}/loops/{second.Id}/cancel";
        await api.Send(HttpMethod.Post, "agents/other/" + next, new { confirm = true }, HttpStatusCode.NotFound);
        await api.Send(HttpMethod.Post, next, expected: HttpStatusCode.BadRequest);
        var cancelled = await api.Post(next, new { confirm = true });
        Assert.Equal("cancelled", cancelled.GetProperty("phase").GetString());
        Assert.Equal(LoopPhase.Cancelled, api.Host.Loops.Status(api.Chat.Id, second.Id)!.Phase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParentAndWorkerExposeOnlyOneExactApproval(bool approve)
    {
        await using var api = await DesktopServer.Open();
        api.Model.AskForWrite = true;
        var run = await api.Post($"chats/{api.Chat.Id}/loops", new
        {
            mode = "goal",
            objective = "Create a local report",
            confirm = true
        });
        var parent = run.GetProperty("run_id").GetString();
        var request = await WaitForApproval(api);
        var selection = new
        {
            request_id = request.GetProperty("request_id").GetString(),
            session_id = request.GetProperty("session_id").GetString(),
            chat_id = request.GetProperty("chat_id").GetString(),
            run_id = request.GetProperty("run_id").GetString(),
            scope = "exact"
        };
        Assert.NotEqual(parent, selection.run_id);
        Assert.NotEqual(api.Chat.Id, selection.chat_id);
        await api.Send(HttpMethod.Post, "approval/approve", selection with { scope = "always" }, HttpStatusCode.BadRequest);
        await api.Send(HttpMethod.Post, "approval/approve", selection with { run_id = parent }, HttpStatusCode.NotFound);
        await api.Send(HttpMethod.Post, "agents/other/approval/approve", selection, HttpStatusCode.NotFound);
        var report = Path.Combine(api.Host.Workspace("default").Root, "report.md");
        Assert.False(File.Exists(report));
        await api.Post(approve ? "approval/approve" : "approval/deny", selection);
        Assert.Equal(RunState.Completed, (await api.Finished(parent!)).State);
        Assert.Equal(!approve, api.Model.Refused);
        Assert.Equal(approve, File.Exists(report));
        await api.Send(HttpMethod.Post, "approval/approve", selection, HttpStatusCode.NotFound);
    }

    private static async Task<JsonElement> WaitForApproval(DesktopServer api)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(DesktopServer.Stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            var pending = (await api.Get("approval/list")).GetProperty("pending_approvals");
            if (pending.GetArrayLength() > 0) return Assert.Single(pending.EnumerateArray());
            await Task.Delay(20, timeout.Token);
        }
    }
}
