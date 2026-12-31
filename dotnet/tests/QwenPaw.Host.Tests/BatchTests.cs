using QwenPaw.Batch;
using QwenPaw.Core;
using QwenPaw.Loops;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private ChatSpec BatchChat(string json, bool enable = true)
    {
        new LoopOptions(ToolBatches: enable).Save(_host.Store, "default");
        _loop.Call = new("batch_call", ToolBatch.Name, json);
        return _host.CreateChat("default");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolvedBatchWritesRequireApprovalAndKeepOneToolPair(bool approve)
    {
        var chat = BatchChat("""
            {"actions":[{"tool_name":"read_file","arguments":{"file_path":"source.md"}},
                {"tool_name":"write_file","arguments":{"file_path":"copy.md","content":"${steps.0.text}"}}]}
            """);
        var files = _host.Workspace("default");
        await files.WriteTextAsync("source.md", "The apricot tree", Token);
        var run = _host.Runtime.Start(chat.Id, "Read and copy");
        bool decided = false;
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (decided || frame.Approval is not { } approval) continue;
            Assert.Equal("write_file", approval.Call.Name);
            Assert.Contains("tool batch", approval.Warning);
            Assert.Contains("The apricot tree", approval.Call.Arguments);
            Assert.DoesNotContain("steps.0", approval.Call.Arguments);
            Assert.False(File.Exists(Path.Combine(files.Root, "copy.md")));
            var pending = Assert.Single(_host.Store.History(chat.Id), m => m.Role == Role.Tool);
            Assert.True(pending.IsPartial);
            Assert.Equal("batch_call", pending.ToolCallId);
            decided = _host.Tasks.Decide(approval, approve);
        }
        Assert.True(decided, _loop.Result?.Text);
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Equal(!approve, _loop.Result!.IsError);
        if (approve) Assert.Contains("The apricot tree", await files.ReadTextAsync("copy.md", Token));
        else Assert.False(File.Exists(Path.Combine(files.Root, "copy.md")));
        var messages = _host.Store.History(chat.Id);
        Assert.Equal([Role.User, Role.Assistant, Role.Tool, Role.Assistant], messages.Select(m => m.Role));
        Assert.False(messages[2].IsPartial);
        Assert.Equal(ToolBatch.Name, messages[2].ToolName);
        Assert.Equal(messages[1].ToolCalls!.Single().Id, messages[2].ToolCallId);
        Assert.Equal(_loop.Result, messages[2]);
    }

    [Fact]
    public async Task BatchInterruptedAtSecondApprovalRetainsFirstChangeAndAnIncompleteReceipt()
    {
        var chat = BatchChat("""
            {"actions":[{"tool_name":"write_file","arguments":{"file_path":"one.md","content":"first"}},
                {"tool_name":"write_file","arguments":{"file_path":"two.md","content":"second"}}]}
            """);
        var files = _host.Workspace("default");
        var run = _host.Runtime.Start(chat.Id, "Make two changes");
        HashSet<string> ids = [];
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (frame.Approval is not { } approval || !ids.Add(approval.Id)) continue;
            if (ids.Count == 1) Assert.True(_host.Tasks.Decide(approval, true));
            else Assert.True(_host.Runtime.Stop(chat.Id, approval.RunId));
        }
        Assert.Equal(2, ids.Count);
        Assert.Equal(RunState.Cancelled, (await run.Completion.WaitAsync(Token)).State);
        Assert.Equal("first", await files.ReadTextAsync("one.md", Token));
        Assert.False(File.Exists(Path.Combine(files.Root, "two.md")));
        var receipt = Assert.Single(_host.Store.History(chat.Id), m => m.Role == Role.Tool);
        Assert.True(receipt.IsPartial);
        Assert.Contains("1 action returned", receipt.Text);
        Assert.DoesNotContain("second", receipt.Text);
        _loop.Call = null;
        await _host.Runtime.Start(chat.Id, "What happened?").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Input, m => m.IsPartial || m.ToolCalls?.Length > 0);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("noninteractive")]
    [InlineData("disabled")]
    [InlineData("restricted")]
    [InlineData("no-context")]
    public async Task BatchOptInAppliesOnlyToFullLocalChat(string scope)
    {
        var chat = BatchChat("""{"actions":[{"tool_name":"get_token_usage","arguments":{}}]}""", scope != "off");
        if (scope == "disabled") _host.SaveAgent(_host.CurrentAgent with { DisabledTools = [ToolBatch.Name] });
        var options = scope switch
        {
            "noninteractive" => new RunOptions(Interactive: false),
            "restricted" => new RunOptions(AllowedTools: [ToolBatch.Name, "get_token_usage"]),
            "no-context" => new RunOptions(IncludeWorkspaceContext: false),
            _ => new RunOptions()
        };
        var run = _host.Runtime.Start(chat.Id, "Check access", options: options);
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.DoesNotContain(_loop.Tools, t => t.Name == ToolBatch.Name);
        Assert.True(_loop.Result!.IsError);
    }

    [Theory]
    [InlineData("budget")]
    [InlineData("disabled")]
    [InlineData("blocked")]
    public async Task EachBatchActionKeepsTheOriginalToolRestrictions(string condition)
    {
        var chat = BatchChat("""{"actions":[{"tool_name":"test_action","arguments":{}}]}""");
        int executions = 0;
        var binding = new ToolBinding(new("test_action", "Mock action", "{}"), (_, _) =>
        {
            executions++;
            return Task.FromResult(new ChatMessage(Role.Tool, "Done"));
        }) { Review = _ => new(condition == "blocked", "Reviewed by the connector") };
        if (condition == "disabled") _host.SaveAgent(_host.CurrentAgent with { DisabledTools = ["test_action"] });
        var run = _host.Runtime.Start(chat.Id, "Test restrictions", options: new(MaxToolCalls: condition == "budget" ? 1 : 5)
            { ScopedTools = [binding] });
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.True(_loop.Result!.IsError);
        Assert.Equal(0, executions);
        Assert.Contains(condition switch
        {
            "budget" => "budget", "blocked" => "Reviewed by the connector", _ => "disabled"
        }, _loop.Result.Text);
    }

    [Fact]
    public async Task BatchLoadedFromFilePreservesScopeAndDoesNotRecycleRecallOutput()
    {
        var chat = BatchChat("""{"file_path":"history.json"}""");
        await _host.Workspace("default").WriteTextAsync("history.json", """
            [{"tool_name":"recall_history","arguments":{"op":"search","query":"orchard"}}]
            """, Token);
        _host.Store.Append(chat.Id, new(Role.User, "orchard observation"));
        _host.Store.Append(chat.Id, new(Role.Assistant, "An orange tree"));
        var run = _host.Runtime.Start(chat.Id, "Find the note");
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.False(_loop.Result!.IsError, _loop.Result.Text);
        Assert.Equal("batch_recall", _loop.Result.ContextTag);
        Assert.Contains("orchard observation", _loop.Result.Text);
        _host.Store.Append(chat.Id, new(Role.User, "Next question"));
        var history = new RecallHistory(_host.Store, chat, new());
        Assert.DoesNotContain(history.AnalysisRows(token: Token), item => item.Row.Message.ContextTag == "batch_recall");
    }
}
