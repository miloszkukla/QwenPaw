using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    [Fact]
    public async Task SelectionUsesOnlyTheRequestedBuiltInsWithoutAmbientContextOrFallback()
    {
        var agent = _host.CurrentAgent with { ProviderId = "ollama" };
        var fallback = _host.Provider("dashscope");
        _host.SaveAgent(agent with { FallbackProviderId = fallback.Id });
        new ScrollOptions(EnableHistoryQueries: true).Save(_host.Store, agent.Id);
        var workspace = _host.Workspace(agent.Id);
        await workspace.WriteTextAsync("AGENTS.md", "Never pass SILVER-438 as automatic context.", Token);
        await workspace.WriteTextAsync("invoice.md", "SUNSTONE-614", Token);
        var chat = _host.CreateChat(agent.Id);
        _loop.Call = new("read", "read_file", """{"file_path":"invoice.md"}""");
        await using var runtime = new PawRuntime(_root.FullName, _host.Store, _loop, _ => workspace,
            (_, _) => throw new InvalidOperationException("Unexpected extension discovery."))
        {
            OpenTurnMemory = (_, _) => throw new InvalidOperationException("Unexpected memory preparation."),
            AfterTurn = (_, _) => throw new InvalidOperationException("Unexpected memory update."),
            CreateHistoryQuery = (_, _) => throw new InvalidOperationException("Unexpected query tool.")
        };
        var options = RunOptions.SelectTools(["read_file", "read_file", "recall_history"]);
        var run = await runtime.Start(chat.Id, "Read invoice.md", options: options).Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, run.State);
        Assert.Equal(["read_file", "recall_history"], _loop.Tools.Select(tool => tool.Name));
        Assert.DoesNotContain(_loop.Input, m => m.Text.Contains("SILVER-438", StringComparison.Ordinal));
        Assert.Null(_loop.Fallback);
        Assert.Contains("SUNSTONE-614", _loop.Result!.Text);
        Assert.False(_loop.Result.IsError);
        _loop.Call = null;
        await _host.StartTurn(chat.Id, "Continue").Completion.WaitAsync(Token);
        Assert.Contains(_loop.Tools, t => t.Name == "write_file");
        Assert.Equal(fallback.Id, _loop.Fallback?.Id);
    }

    [Fact]
    public async Task SelectionCannotDispatchAnUnlistedCallAndRecallAloneDoesNotOpenTheWorkspace()
    {
        var chat = _host.CreateChat("default");
        _loop.Call = new("outside", "read_file", """{"file_path":"AGENTS.md"}""");
        await using var runtime = new PawRuntime(_root.FullName, _host.Store, _loop,
            _ => throw new InvalidOperationException("Unexpected workspace access."));
        var run = await runtime.Start(chat.Id, "Reply from history", options: RunOptions.SelectTools(["recall_history"]))
            .Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, run.State);
        Assert.Equal("recall_history", Assert.Single(_loop.Tools).Name);
        Assert.True(_loop.Result!.IsError);
        Assert.Contains("disabled", _loop.Result.Text);
    }

    [Fact]
    public async Task SelectedWriteStillRequiresMatchingApproval()
    {
        var chat = _host.CreateChat("default");
        _loop.Call = new("write", "write_file", """{"file_path":"result.md","content":"safe"}""");
        var run = _host.StartTurn(chat.Id, "Write", options: RunOptions.SelectTools(["write_file"]));
        bool seen = false;
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (frame.Approval is not { } decision || seen) continue;
            Assert.Equal(_loop.Call, decision.Call);
            seen = _host.Tasks.Decide(decision, false);
        }
        Assert.True(seen);
        Assert.True(_loop.Result!.IsError);
        Assert.False(File.Exists(Path.Combine(_host.Workspace(chat.AgentId).Root, "result.md")));
    }

    [Fact]
    public void ChoicesReflectRevocationAndNoTurnIsRecordedWhenASelectionIsInvalid()
    {
        var chat = _host.CreateChat("default");
        var options = RunOptions.SelectTools(["read_file", "recall_history"]);
        var choices = _host.SelectableTools(chat.AgentId);
        ToolSelection.Check(choices, options.AllowedTools!);
        Assert.Contains(choices, t => t.Name == "write_file" && t.RequiresApproval);
        Assert.All(choices, t => Assert.True(ToolSelection.Estimate(t) > 8));
        Assert.DoesNotContain(_host.SelectableTools(chat.AgentId, false), t => t.RequiresApproval);
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(chat.Id, "Run",
            options: options with { IncludeWorkspaceContext = true }));
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(chat.Id, "Run",
            options: options with { InteractiveAnswers = true }));
        _host.SaveAgent(_host.CurrentAgent with { DisabledTools = ["read_file"] });
        Assert.DoesNotContain(_host.SelectableTools(chat.AgentId), t => t.Name == "read_file");
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(chat.Id, "Read", options: options));
        new ScrollOptions(Enabled: false).Save(_host.Store, chat.AgentId);
        Assert.DoesNotContain(_host.SelectableTools(chat.AgentId), t => t.Name == "recall_history");
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(chat.Id, "Find",
            options: RunOptions.SelectTools(["recall_history"])));
        Assert.Empty(_host.Store.History(chat.Id));
        Assert.False(_loop.Started.Task.IsCompleted);
    }

    [Theory]
    [InlineData("mcp__test__search")]
    [InlineData("manage_prd")]
    [InlineData("run_tool_batch")]
    [InlineData("recall_history_sql")]
    [InlineData("computer_use")]
    [InlineData("READ_FILE")]
    [InlineData("")]
    public void CustomScopesCannotNameExtensionOrWorkflowTools(string name) =>
        Assert.Throws<ArgumentException>(() => RunOptions.SelectTools([name]));

    [Theory]
    [InlineData("/advisor run")]
    [InlineData("/goal write file")]
    [InlineData("/ultrawork do this")]
    [InlineData("/[audit] invoice")]
    public void SelectedToolsNeverStartSeparateModes(string input)
    {
        var chat = _host.CreateChat("default");
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(chat.Id, input,
            options: RunOptions.SelectTools(["read_file"])));
        Assert.Empty(_host.Store.History(chat.Id));
    }
}
