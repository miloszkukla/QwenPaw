using QwenPaw.Core;
using Xunit;
using static QwenPaw.Acp.Tests.RunnerFixture;

namespace QwenPaw.Acp.Tests;

public sealed class DelegationTests
{
    [Fact]
    public async Task BindingListsSortedNamesWithoutLaunchingOrExposingConfiguration()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create(runners: [new(Second, Launch), new(First, Launch, 12)]);
        var binding = pool.Bind(Chat);
        Assert.True(binding.Definition.RequiresApproval);
        Assert.Equal(Name, binding.Definition.Name);
        Assert.True(binding.Delegates);
        Assert.NotNull(binding.Review);
        Assert.Null(binding.OffloadTimeout);
        var list = await Run(binding, new { action = " LIST " });
        var runners = list.Field("runners").EnumerateArray().ToArray();
        Assert.Equal([First, Second], runners.Select(r => r.Text("runner")));
        Assert.All(runners, r => Assert.Equal("closed", r.Text("status")));
        Assert.Equal(12, runners[0].Field("max_runtime").GetInt32());
        Assert.DoesNotContain(Launch.Executable, list.ToString());
        Assert.DoesNotContain(Launch.WorkingDirectory, list.ToString());
        Assert.Empty(fixture.Launches);
    }

    [Fact]
    public async Task RebindingPreservesHistoryWithinOneChatAndRunnerOnly()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var binding = pool.Bind(Chat);
        var other = pool.Bind(ChatSpec.Create("main", sessionId: Chat.SessionId));
        var hello = await Run(binding, new { action = "start", runner = First });
        Assert.Equal("completed", hello.Text("status"));
        Assert.Equal("agent-1/turn-1 hi", hello.Text("output"));
        Assert.Equal("closed", (await Status(other)).Text("status"));
        await Reject(other, new { action = "message", runner = First, message = "reuse another session" });
        await Reject(binding, new { action = "start", runner = First });
        Assert.Equal("agent-2/turn-1 hello", (await Start(other)).Text("output"));
        Assert.Equal("agent-3/turn-1 hello", (await Start(binding, runner: Second)).Text("output"));

        var next = await Run(pool.Bind(Chat), new { action = "message", runner = First, message = "continue" });
        Assert.Equal("agent-1/turn-2 continue", next.Text("output"));
        Assert.DoesNotContain("private-thought", next.ToString());
        Assert.Equal(next.Text("output"), (await Status(binding)).Text("output"));
        Assert.DoesNotContain("continue", (await Status(other)).ToString());
        var all = await Run(binding, new { action = "status" });
        Assert.All(all.Field("runners").EnumerateArray(), r => Assert.Equal("completed", r.Text("status")));
        Assert.Equal(3, fixture.Launches.Count);
    }

    [Fact]
    public async Task ExplicitCloseAndChatRevocationOnlyStopSelectedProcesses()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var binding = pool.Bind(Chat);
        var other = pool.Bind(ChatSpec.Create("main"));
        await Start(binding);
        await Start(binding, runner: Second);
        await Start(other);
        for (int i = 0; i < 2; i++)
            Assert.Equal("closed", (await Run(binding, new { action = "close", runner = First })).Text("status"));
        Assert.Equal(1, fixture.Closed);
        Assert.Equal("completed", (await Status(binding, Second)).Text("status"));
        await pool.CloseChatAsync(Chat.Id);
        Assert.Equal(2, fixture.Closed);
        await Reject(binding, new { action = "start", runner = First });
        Assert.Equal("completed", (await Status(other)).Text("status"));
        var fresh = pool.Bind(Chat);
        Assert.Equal("closed", (await Status(fresh)).Text("status"));
        await Reject(binding, new { action = "status", runner = First });
        Assert.Equal("agent-4/turn-1 hello", (await Start(fresh)).Text("output"));
        await pool.DisposeAsync();
        Assert.Equal(4, fixture.Closed);
        await Reject(fresh, new { action = "start", runner = First });
        Assert.Throws<ObjectDisposedException>(() => pool.Bind(Chat));
    }

    [Fact]
    public async Task SessionLimitIncludesPendingLaunchesAndPermissions()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create(maxSessions: 1);
        var binding = pool.Bind(Chat);
        var other = pool.Bind(ChatSpec.Create("main"));
        var held = Start(binding, "ask");
        await Reject(other, new { action = "start", runner = First });
        Assert.Equal("permission_required", (await held).Text("status"));
        await Reject(binding, new { action = "start", runner = Second });
        await pool.CloseChatAsync(Chat.Id);
        Assert.Equal("completed", (await Start(other)).Text("status"));
        Assert.DoesNotContain("accept", fixture.Decisions);
    }

    [Fact]
    public async Task OutputIsBoundedAtAUnicodeBoundary()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var reply = await Start(pool.Bind(Chat), "large");
        Assert.True(reply.Flag("truncated"));
        Assert.Equal(new string('x', 11999), reply.Text("output"));
    }

    [Fact]
    public async Task ClosedOrNonOwnerContextsCannotSeeOrStartSessions()
    {
        await using var fixture = new RunnerFixture();
        await using var pool = fixture.Create();
        var list = Call(new { action = "list" });
        var other = new[]
        {
            Chat with { AgentId = "other" }, Chat with { UserId = "guest" }, Chat with { Source = "mobile" },
            Chat with { Channel = "acp" }, Chat with { Archived = true }, Chat with { Id = "" },
            Chat with { SessionId = "" }, Chat with { StorageId = "" }
        };
        foreach (var chat in other)
        {
            Assert.Throws<ArgumentException>(() => pool.Bind(chat));
            Assert.True(pool.Review(chat, list).Blocked);
        }
        var original = pool.Bind(Chat);
        Assert.Throws<InvalidOperationException>(() => pool.Bind(Chat with { SessionId = "new" }));
        Assert.Throws<InvalidOperationException>(() => pool.Bind(Chat with { StorageId = "new" }));
        Assert.False(original.Review!(list).Blocked);
        Assert.True(pool.Review(Chat with { SessionId = "new" }, list).Blocked);
        Assert.Empty(fixture.Launches);
    }
}