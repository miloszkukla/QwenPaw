using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Runtime.Tests;

public sealed partial class TokenUsageToolTests
{
    [Theory]
    [InlineData("noninteractive")]
    [InlineData("delegation-disabled")]
    [InlineData("tools-allowlist")]
    [InlineData("tool-budget")]
    [InlineData("no-context")]
    [InlineData("command-only")]
    [InlineData("automation")]
    [InlineData("subagent")]
    [InlineData("channel")]
    [InlineData("external-user")]
    public async Task RestrictedSessionsOnlyReceiveBasicChatTotalsEvenWhenTheModelForcesArguments(string restriction)
    {
        var options = restriction switch
        {
            "noninteractive" => new RunOptions(Interactive: false),
            "delegation-disabled" => new RunOptions(AllowDelegation: false),
            "tools-allowlist" => new RunOptions(AllowedTools: [ToolName]),
            "tool-budget" => new RunOptions(MaxToolCalls: 1),
            "no-context" => new RunOptions(IncludeWorkspaceContext: false),
            "command-only" => new RunOptions { OnlyShellCommand = "isolated" },
            _ => new RunOptions()
        };
        var chat = restriction switch
        {
            "automation" or "subagent" => ChatSpec.Create("main", source: restriction),
            "channel" => ChatSpec.Create("main", channel: "mail"),
            "external-user" => ChatSpec.Create("main", userId: "visitor"),
            _ => _chat
        };
        if (chat != _chat) _store.SaveChat(chat);
        _store.SaveRun(Run(chat, Midnight, new(7, 3)));
        _store.SaveRun(Run(_sibling, Midnight, new(700, 300)));
        var basic = await AskAsync("{}", chat, options);
        Assert.Equal("""{"input":7,"output":3}""", basic.Result.Text);
        var schema = JsonElement.Parse(Assert.IsType<ToolDefinition>(basic.Definition).Schema);
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Empty(schema.GetProperty("properties").EnumerateObject());
        foreach (var request in new[] { """{"scope":"agent"}""", """{"days":1}""", """{"model_name":"shared"}""" })
        {
            var denied = await AskAsync(request, chat, options);
            Assert.True(denied.Result.IsError);
            Assert.DoesNotContain("primary", denied.Result.Text);
            Assert.DoesNotContain("shared", denied.Result.Text);
        }
        Assert.Empty(_queries);
    }

    [Theory]
    [InlineData("agent")]
    [InlineData("disabled")]
    [InlineData("workspace")]
    [InlineData("tools")]
    [InlineData("allowed")]
    [InlineData("import")]
    public async Task DisabledToolsCannotBeRestoredByForcingAScope(string restriction)
    {
        var options = restriction switch
        {
            "workspace" => new RunOptions(IncludeWorkspace: false),
            "tools" => new RunOptions(EnableTools: false),
            "allowed" => new RunOptions(AllowedTools: []),
            _ => new RunOptions()
        };
        if (restriction is "agent" or "disabled")
        {
            var agent = _store.Agents().Single(a => a.Id == "main");
            _store.SaveAgent(restriction == "agent" ? agent with { ToolsEnabled = false } : agent with { DisabledTools = [ToolName] });
        }
        var chat = restriction == "import" ? ChatSpec.Create("main", source: "import-codex") : _chat;
        if (chat != _chat) _store.SaveChat(chat);
        var denied = await AskAsync("""{"scope":"agent"}""", chat, options);
        Assert.Null(denied.Definition);
        Assert.True(denied.Result.IsError);
        Assert.Empty(_queries);
    }

    [Fact]
    public async Task AStandaloneRuntimeCannotRequestAgentReports()
    {
        Seed();
        var denied = await AskAsync("""{"scope":"agent"}""", wired: false);
        var schema = JsonElement.Parse(Assert.IsType<ToolDefinition>(denied.Definition).Schema);
        var scopes = schema.GetProperty("properties").GetProperty("scope").GetProperty("enum").EnumerateArray();
        Assert.Equal("chat", Assert.Single(scopes).GetString());
        Assert.True(denied.Result.IsError);
        Assert.Empty(_queries);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("""{"scope":"agent","agent_id":"other"}""")]
    [InlineData("""{"chat_id":"PRIVATE_FIXTURE"}""")]
    [InlineData("""{"scope":"profile"}""")]
    [InlineData("""{"scope":"all"}""")]
    [InlineData("""{"scope":"AGENT"}""")]
    [InlineData("""{"scope":null}""")]
    [InlineData("""{"scope":"chat","scope":"agent"}""")]
    [InlineData("""{"days":1,"d\u0061ys":2}""")]
    [InlineData("""{"days":0}""")]
    [InlineData("""{"days":-50}""")]
    [InlineData("""{"days":366}""")]
    [InlineData("""{"days":2147483648}""")]
    [InlineData("""{"days":1.5}""")]
    [InlineData("""{"days":"5"}""")]
    [InlineData("""{"days":false}""")]
    [InlineData("""{"model_name":null}""")]
    [InlineData("""{"model_name":"\r\n"}""")]
    [InlineData("""{"model_name":"\uD800"}""")]
    [InlineData("""{"model_name":"  shared"}""")]
    [InlineData("""{"provider_id":""}""")]
    [InlineData("""{"provider_id":"\u0000"}""")]
    [InlineData("""{"provider_id":42}""")]
    [InlineData("""{"provider_id":{"$ne":""}}""")]
    [InlineData("""{"timezone":"UTC"}""")]
    [InlineData("""{"purpose":"scroll"}""")]
    [InlineData("""{"from":"2080-01-01"}""")]
    public async Task InvalidArgumentsNeverRunTheHostQueryOrWidenTheRequest(string arguments)
    {
        var denied = await AskAsync(arguments);
        Assert.True(denied.Result.IsError);
        Assert.Empty(_queries);
    }

    [Theory]
    [InlineData("provider_id", 129)]
    [InlineData("model_name", 257)]
    [InlineData("model_name", 5000)]
    public async Task OversizedNamesReturnSafeValidationErrors(string field, int length)
    {
        var denied = await AskAsync(JsonSerializer.Serialize(new Dictionary<string, string> { [field] = new('x', length) }));
        Assert.True(denied.Result.IsError);
        Assert.DoesNotContain("xxxxx", denied.Result.Text);
        Assert.Empty(_queries);
    }

    [Fact]
    public async Task StoppingTheRunCancelsAnInProgressHostQuery()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loop = new FixtureLoop("""{"days":1}""");
        await using var runtime = new PawRuntime(_root.FullName, _store, loop, _ => new Workspace())
        {
            QueryTokenUsage = async (_, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException(Secret);
            }
        };
        var live = runtime.Start(_chat.Id, Secret);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.True(runtime.Stop(_chat.Id, live.Snapshot.Info.Id));
        var result = await live.Completion.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(RunState.Cancelled, result.State);
        Assert.DoesNotContain(_store.History(_chat.Id), m => m.Role == Role.Tool && !m.IsError);
    }
}
