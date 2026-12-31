using System.Runtime.CompilerServices;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;
using Xunit;
using static QwenPaw.Acp.Tests.RunnerFixture;

namespace QwenPaw.Acp.Tests;

public sealed class DelegationPermissionTests
{
    private static object Response(JsonElement reply, string selection = "accept", string runner = First) =>
        new { action = "respond", runner, message = selection, permission_id = reply.Field("permission").Text("permission_id") };

    [Theory]
    [InlineData("accept", "allow_once", "Allow")]
    [InlineData("deny", "reject_once", "Reject")]
    public async Task OwnerReviewsTheExactActionBeforeASingleResponse(string selected, string kind, string verb)
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var binding = pool.Bind(Chat);
        var suspended = await Start(binding, "ask");
        Assert.Equal("permission_required", suspended.Text("status"));
        Assert.Equal("pending ", suspended.Text("output"));
        Assert.DoesNotContain("owner-only-detail", suspended.ToString());
        var permission = suspended.Field("permission");
        Assert.Equal("Write file", permission.Text("title"));
        Assert.Equal("edit", permission.Text("kind"));
        Assert.Equal(["accept", "deny"], permission.Field("options").EnumerateArray().Select(o => o.Text("option_id")));
        Assert.Equal(suspended.ToString(), (await Status(binding)).ToString());
        var response = Response(suspended, selected);
        var call = Call(response);
        var review = binding.Review!(call);
        Assert.Equal(review, pool.Review(Chat, call));
        Assert.False(review.Blocked);
        Assert.StartsWith(verb, review.Message);
        Assert.Contains("owner-only-detail-1 计划.md", review.Message);
        Assert.Contains(permission.Text("permission_id")!, review.Message);
        Assert.Contains(selected, review.Message);
        Assert.Contains(kind, review.Message);
        Assert.Empty(fixture.Decisions);

        var result = await Run(pool.Bind(Chat), response);
        Assert.Equal("completed", result.Text("status"));
        Assert.Equal("pending " + selected, result.Text("output"));
        Assert.Equal(JsonValueKind.Null, result.Field("permission").ValueKind);
        await Reject(binding, response);
        Assert.Equal(selected, Assert.Single(fixture.Decisions));
    }

    [Fact]
    public async Task PendingChoiceCannotBeForgedAppliedAcrossChatsOrRetargeted()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var binding = pool.Bind(Chat);
        var other = pool.Bind(ChatSpec.Create("main"));
        var held = await Start(binding, "ask");
        await Start(binding, "ask", Second);
        await Start(other, "ask");
        await Reject(other, Response(held));
        await Reject(binding, Response(held, runner: Second));
        await Reject(binding, new { action = "respond", runner = First, message = "accept" });
        await Reject(binding, new { action = "respond", runner = First, message = "accept", permission_id = Guid.NewGuid().ToString("N") });
        await Reject(binding, new { action = "message", runner = First, message = "accept" });
        foreach (var wrong in new[] { "Accept", "accept ", "trust", "allow_once", "yes", "1", "auto", "" })
            await Reject(binding, Response(held, wrong));
        Assert.Empty(fixture.Decisions);
        Assert.Equal("permission_required", (await Status(binding)).Text("status"));
        await Run(binding, Response(held, "deny"));
        Assert.Equal("deny", Assert.Single(fixture.Decisions));
        Assert.Equal("permission_required", (await Status(other)).Text("status"));
    }

    [Fact]
    public async Task SimultaneousRepliesCannotSelectTwiceOrReplayAgainstReusedToolId()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var tool = pool.Bind(Chat);
        var first = await Start(tool, "twice");
        var selected = Call(Response(first));
        var attempts = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => tool.Execute(selected, fixture.Token))));
        var second = JsonElement.Parse(Assert.Single(attempts, r => !r.IsError).Text);
        Assert.Equal("permission_required", second.Text("status"));
        Assert.NotEqual(first.Field("permission").Text("permission_id"), second.Field("permission").Text("permission_id"));
        await Reject(tool, Response(first));
        Assert.Equal("accept", Assert.Single(fixture.Decisions));
        var answer = Response(second, "deny");
        Assert.Contains("owner-only-detail-2", tool.Review!(Call(answer)).Message);
        await Run(tool, answer);
        Assert.Equal(["accept", "deny"], fixture.Decisions.ToArray());
    }

    [Theory]
    [InlineData("persistent")]
    [InlineData("duplicates")]
    [InlineData("unknown")]
    [InlineData("oversize")]
    public async Task UnsupportedOrAmbiguousRequestsFailClosed(string prompt)
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var result = await Start(pool.Bind(Chat), prompt);
        Assert.Equal("pending cancelled", result.Text("output"));
        Assert.Equal("cancelled", Assert.Single(fixture.Decisions));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeShowsOwnerOnlyActionAndRequiresANewDecisionForRespond(bool approve)
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var root = Directory.CreateTempSubdirectory("paw-acp-approval-");
        try
        {
            using var store = new PawStore(root.FullName);
            store.SaveProvider(new("fixture", "Fixture", ProviderKind.OpenAI, "https://example.invalid", "fake"));
            store.SaveAgent(new("main", "Main", "", "fixture"));
            store.SaveChat(Chat);
            var loop = new DelegatingLoop();
            await using var runtime = new PawRuntime(root.FullName, store, loop, _ => new AgentFixture.TestWorkspace(),
                (chat, _) => Task.FromResult<IReadOnlyList<ToolBinding>>([pool.Bind(chat)]));
            var run = runtime.Start(Chat.Id, "test");
            var approvals = new HashSet<string>();
            await foreach (var frame in run.WatchAsync(fixture.Token))
            {
                if (frame.Approval is not { } owner || !approvals.Add(owner.Id)) continue;
                Assert.Equal(Name, owner.Call.Name);
                if (approvals.Count == 1)
                {
                    Assert.Empty(fixture.Launches);
                    Assert.True(runtime.Decide(Chat.Id, owner.RunId, owner.Id, true));
                }
                else
                {
                    Assert.Empty(fixture.Decisions);
                    Assert.Contains("owner-only-detail-1", owner.Warning);
                    Assert.Contains("allow_once", owner.Warning);
                    Assert.Contains("Write file", owner.Warning);
                    Assert.True(runtime.Decide(Chat.Id, owner.RunId, owner.Id, approve));
                }
            }
            Assert.Equal(2, approvals.Count);
            Assert.Equal(RunState.Completed, (await run.Completion).State);
            Assert.Equal(!approve, loop.Last!.IsError);
            if (approve) Assert.Equal("accept", Assert.Single(fixture.Decisions));
            else Assert.Empty(fixture.Decisions);
            Assert.All(store.History(Chat.Id), m => Assert.DoesNotContain("owner-only-detail", m.Text));
        }
        finally
        {
            root.Delete(true);
        }
    }

    private sealed class DelegatingLoop : IAgentLoop
    {
        internal ChatMessage? Last;

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>([provider.Model]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var start = Call(new { action = "start", runner = First, message = "ask" });
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [start]));
            var held = await execute(start, cancellationToken);
            yield return new(TurnEventKind.Message, Message: held);
            var respond = Call(Response(JsonElement.Parse(held.Text)));
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [respond]));
            Last = await execute(respond, cancellationToken);
            yield return new(TurnEventKind.Message, Message: Last);
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "done"));
        }
    }
}