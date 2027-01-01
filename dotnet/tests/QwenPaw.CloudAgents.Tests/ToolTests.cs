using System.Runtime.CompilerServices;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;
using Xunit;
using static QwenPaw.CloudAgents.Tests.CloudFixture;

namespace QwenPaw.CloudAgents.Tests;

public sealed class ToolTests
{
    private static ToolBinding Binding(CloudFixture f, string name = "a2a_call") =>
        Assert.Single(f.Client.BindTools(Chat), tool => tool.Definition.Name == name);

    [Fact]
    public async Task ListIsLocalAndReturnsCachedSummariesWithoutCredentials()
    {
        using var f = new CloudFixture();
        var tools = f.Client.BindTools(Chat);
        Assert.Equal(["a2a_list", "a2a_discover", "a2a_call"], tools.Select(t => t.Definition.Name));
        Assert.All(tools, t => Assert.True(t.Delegates));
        Assert.All(tools.Skip(1), t =>
        {
            Assert.True(t.Definition.RequiresApproval);
            Assert.NotNull(t.Review);
        });
        var list = tools[0];
        Assert.False(list.Definition.RequiresApproval);
        var first = await list.Execute(Call("a2a_list", new { }), default);
        Assert.False(first.IsError);
        Assert.Contains("not_connected", first.Text);
        Assert.Empty(f.Public.Requests);
        var discover = tools[1];
        var request = Call("a2a_discover", new { agent_alias = Alias });
        Assert.True((await discover.Execute(request, default)).IsError);
        var review = discover.Review!(request);
        Assert.False(review.Blocked);
        Assert.Contains(Url + "/.well-known/agent-card.json", review.Message);
        var card = await discover.Execute(request, default);
        Assert.False(card.IsError);
        Assert.Contains("Agent card", card.Text);
        Assert.True((await discover.Execute(request, default)).IsError);
        var cached = await list.Execute(Call("a2a_list", new { }), default);
        Assert.Contains("connected", cached.Text);
        Assert.Contains("Fixture", cached.Text);
        Assert.DoesNotContain(KeyName, cached.Text);
        Assert.DoesNotContain(Key, cached.Text);
        Assert.True((await list.Execute(Call("a2a_list", new { extra = "argument" }), default)).IsError);
        Assert.Single(f.Public.Requests);
        Assert.Empty(f.Private.Requests);
        Assert.Empty(f.Reads);
    }

    [Fact]
    public async Task ReviewedAliasDestinationMessageAndContextAreSingleUseAndIdentityBound()
    {
        using var f = new CloudFixture(Gateway, new("second", Other));
        const string text = "计划\n\"quoted\" position #1 🧪";
        var tool = Binding(f);
        var input = Call("a2a_call", new { agent_alias = Alias, message = text });
        Assert.True((await tool.Execute(input, default)).IsError);
        var review = tool.Review!(input);
        Assert.False(review.Blocked);
        Assert.Equal(review, tool.Review(input));
        var details = JsonElement.Parse(review.Message!.Split('\n', 2)[1]);
        Assert.Equal(Url + "/rpc", details.GetProperty("destination").GetString());
        Assert.Equal("gateway", details.GetProperty("auth").GetString());
        Assert.Equal(Alias, details.GetProperty("alias").GetString());
        Assert.Equal(text, details.GetProperty("message").GetString());
        Assert.True(details.GetProperty("streaming").GetBoolean());
        Assert.Equal(JsonValueKind.Null, details.GetProperty("context_id").ValueKind);
        Assert.DoesNotContain(KeyName, review.Message);
        Assert.True((await tool.Execute(input with { }, default)).IsError);
        Assert.True((await tool.Execute(input with { Arguments = """{"agent_alias":"second","message":"new"}""" }, default)).IsError);
        Assert.True((await Binding(f).Execute(input, default)).IsError);
        Assert.Empty(f.Public.Requests);
        Assert.Empty(f.Private.Requests);
        f.Private.Reply = (_, _) => Ready(Message("ok", "confirmed"));
        var replies = await Task.WhenAll(Enumerable.Range(1, 16).Select(_ => Task.Run(() => tool.Execute(input, default))));
        var reply = Assert.Single(replies, x => !x.IsError);
        Assert.Equal(input.Id, reply.ToolCallId);
        Assert.Equal(input.Name, reply.ToolName);
        var result = JsonElement.Parse(reply.Text);
        Assert.Equal("ok", result.GetProperty("response_text").GetString());
        Assert.Equal("confirmed", result.GetProperty("context_id").GetString());
        Assert.Equal(1, result.GetProperty("event_count").GetInt32());
        var sent = Assert.Single(f.Private.Requests);
        Assert.Equal(Url + "/rpc", sent.Url);
        Assert.Equal(text, JsonElement.Parse(sent.Body!).GetProperty("params").GetProperty("message")
            .GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.True(tool.Review(input).Blocked);
        var continuation = Call("a2a_call", new { agent_alias = Alias, message = "more", context_id = "confirmed" });
        Assert.Contains("confirmed", tool.Review(continuation).Message);
        Assert.False((await tool.Execute(continuation, default)).IsError);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("bad json")]
    [InlineData("""{"agent_alias":"other","message":"m"}""")]
    [InlineData("""{"agent_alias":"blue","message":""}""")]
    [InlineData("""{"agent_alias":"blue","message":"hello","message":"second"}""")]
    [InlineData("""{"agent_alias":"blue","message":5}""")]
    [InlineData("""{"agent_alias":"blue","message":"m","context_id":"untrusted"}""")]
    [InlineData("""{"agent_alias":"blue","message":"m","url":"https://other.example.com"}""")]
    [InlineData("""{"agent_alias":"blue","message":"m","auth_type":"none"}""")]
    [InlineData("""{"agent_alias":"blue","message":"m","approved":"true"}""")]
    [InlineData("""{"agent_alias":"blue","message":"m","token":"fake"}""")]
    [InlineData("""{"agent_alias":"blue","message":{"text":"nested"}}""")]
    public async Task MalformedOrUnconfiguredRequestsCannotReachNetwork(string arguments)
    {
        using var f = new CloudFixture();
        var tool = Binding(f);
        var input = Call("a2a_call", arguments);
        Assert.True(tool.Review!(input).Blocked);
        Assert.True((await tool.Execute(input, default)).IsError);
        Assert.Empty(f.Public.Requests);
        Assert.Empty(f.Private.Requests);
        Assert.Empty(f.Reads);
    }

    [Fact]
    public async Task RevocationAfterApprovalStopsTheRequest()
    {
        using var f = new CloudFixture();
        var tool = Binding(f);
        var input = Call("a2a_call", new { agent_alias = Alias, message = "text" });
        Assert.False(tool.Review!(input).Blocked);
        f.Client.Dispose();
        Assert.True(tool.Review(input).Blocked);
        Assert.True((await tool.Execute(input, default)).IsError);
        Assert.Empty(f.Client.BindTools(Chat));
        Assert.Empty(f.Public.Requests);
        Assert.Empty(f.Private.Requests);
        Assert.Empty(f.Reads);
    }

    [Theory]
    [InlineData("TASK_STATE_FAILED")]
    [InlineData("REJECTED")]
    [InlineData("CANCELED")]
    public async Task UnsuccessfulTaskIsAnErrorEvenWhenHttpSucceeded(string state)
    {
        using var f = new CloudFixture();
        var tool = Binding(f);
        f.Private.Reply = (_, _) => Ready(new { task = new { id = "task", status = new { state } } });
        var input = Call("a2a_call", new { agent_alias = Alias, message = "text" });
        Assert.False(tool.Review!(input).Blocked);
        var result = await tool.Execute(input, default);
        Assert.True(result.IsError);
        Assert.Contains(state, result.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RuntimeRequiresFreshOwnerApprovalForEachInvocation(bool approveSecond)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var f = new CloudFixture();
        var root = Directory.CreateTempSubdirectory("paw-cloud-runtime-");
        try
        {
            using var store = new PawStore(root.FullName);
            store.SaveProvider(new("fixture", "Fixture", ProviderKind.OpenAI, "https://example.invalid", "fake"));
            store.SaveAgent(new("main", "Main", "", "fixture"));
            store.SaveChat(Chat);
            var loop = new Loop();
            await using var runtime = new PawRuntime(root.FullName, store, loop, _ => new Workspace(),
                (chat, _) => Task.FromResult(f.Client.BindTools(chat)));
            var run = runtime.Start(Chat.Id, "test");
            var decisions = new HashSet<string>();
            await foreach (var frame in run.WatchAsync(timeout.Token))
            {
                if (frame.Approval is not { } review || !decisions.Add(review.Id)) continue;
                Assert.Equal("a2a_call", review.Call.Name);
                Assert.Contains(Url + "/rpc", review.Warning);
                Assert.Contains("review " + decisions.Count, review.Warning);
                Assert.DoesNotContain(Key, review.Warning);
                Assert.Equal(decisions.Count - 1, f.Private.Requests.Count);
                Assert.Equal(decisions.Count - 1, f.Reads.Count);
                Assert.True(runtime.Decide(Chat.Id, review.RunId, review.Id, decisions.Count == 1 || approveSecond));
            }
            Assert.Equal(2, decisions.Count);
            Assert.Equal(RunState.Completed, (await run.Completion).State);
            Assert.Equal(2, loop.Results.Count);
            Assert.False(loop.Results[0].IsError);
            Assert.Equal(!approveSecond, loop.Results[1].IsError);
            Assert.Equal(approveSecond ? 2 : 1, f.Private.Requests.Count);
            Assert.All(store.History(Chat.Id), m => Assert.DoesNotContain(Key, m.Text));
        }
        finally
        {
            root.Delete(true);
        }
    }

    private sealed class Workspace : IWorkspace
    {
        public string Root => ".";
        public IReadOnlyList<ToolDefinition> Tools => [];
        public Task<string> BuildContextAsync(string query, CancellationToken cancellationToken) => Task.FromResult("");
        public Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
    }

    private sealed class Loop : IAgentLoop
    {
        internal readonly List<ChatMessage> Results = [];

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([provider.Model]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var count in new[] { 1, 2 })
            {
                var call = Call("a2a_call", new { agent_alias = Alias, message = "review " + count });
                yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [call]));
                Results.Add(await execute(call, cancellationToken));
                yield return new(TurnEventKind.Message, Message: Results.Last());
            }
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "done"));
        }
    }
}