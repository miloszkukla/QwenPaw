using System.Net;
using System.Net.Http.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Api.Tests;

public sealed class ProjectApprovalTests
{
    [Fact]
    public async Task OnlyTheLocalReviewerCanSeeAndResolveProjectApprovals()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        await using var host = await RunningApi.Open();
        var chat = ChatSpec.Create("default");
        host.Store.SaveChat(chat);
        int reads = 0;
        var binding = new ToolBinding(new("project_read", "Read a file", "{}", true), (call, _) =>
        {
            reads++;
            return Task.FromResult(new ChatMessage(Role.Tool, "fixture", ToolCallId: call.Id, ToolName: call.Name));
        }) { Review = _ => new(false, "Owner-only temporary folder") };
        var live = host.Runtime.StartProject(chat, "project", null, [binding]);
        var approval = (await live.WatchAsync(token).FirstAsync(s => s.Approval != null, token)).Approval!;
        Assert.True(approval.LocalOnly);
        Assert.Throws<InvalidOperationException>(() => host.Inbox.RequestApproval(approval, chat.SessionId));
        Assert.Equal(0, (await host.Get("approval/list")).GetProperty("count").GetInt32());
        foreach (var action in new[] { "approve", "deny" })
        {
            using var response = await host.Http.PostAsJsonAsync("approval/" + action, new
            {
                request_id = approval.Id, session_id = chat.SessionId, chat_id = chat.Id, run_id = approval.RunId
            }, token);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.Equal(0, reads);
        Assert.Equal(approval, live.Snapshot.Approval);
        Assert.True(host.Tasks.Decide(approval, true));
        Assert.Equal(RunState.Completed, (await live.Completion.WaitAsync(token)).State);
        Assert.Equal(1, reads);
        Assert.Empty(host.Inbox.Query(chat.AgentId, sourceTypes: ["approval"]).Events);
        Assert.False(host.Tasks.Decide(approval, true));
    }
}
