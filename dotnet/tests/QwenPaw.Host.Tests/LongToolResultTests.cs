using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private static string LongReport() =>
        "Field study\n" + string.Concat(Enumerable.Repeat("Counted 12 water birds on the lake 🦆.\n", 2300)) +
        "Outcome ULTRAMARINE-371940";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LongToolResultsRetainTheExactFileAndBoundBothWaysTheModelSeesIt(bool select)
    {
        var chat = _host.CreateChat("default", providerId: "codex");
        var settings = new ScrollOptions(ToolPreviewBytes: 701, KeepLongToolResults: true, RecallPageBytes: 16_000);
        settings.Save(_host.Store, chat.AgentId);
        var workspace = _host.Workspace(chat.AgentId);
        await workspace.WriteTextAsync("report.md", LongReport(), Token);
        _loop.Call = new("report-read", "read_file", """{"file_path":"report.md"}""");
        var turn = _host.StartTurn(chat.Id, "Read", options: select ? RunOptions.SelectTools(["read_file", "recall_history"]) : null);
        var final = await turn.Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, final.State);
        var preview = _loop.Result!;
        Assert.False(preview.IsError, preview.Text);
        Assert.Contains("Field study", preview.Text);
        Assert.Contains("recall_history", preview.Text);
        Assert.DoesNotContain("ULTRAMARINE", preview.Text);
        Assert.InRange(Encoding.UTF8.GetByteCount(preview.Text), 512, 701);
        Assert.DoesNotContain('�', preview.Text);
        await workspace.WriteTextAsync("report.md", "replaced", Token);

        using var opened = new PawStore(_root.FullName);
        var tool = Assert.Single(opened.Rows(chat.Id), item => item.Message.Role == Role.Tool);
        Assert.Equal(LongReport(), tool.Message.Text);
        Assert.Equal(ScrollContextManager.LongToolResult, tool.Message.ContextTag);
        Assert.Equal(tool.Message.Id, preview.Id);
        var manager = new ScrollContextManager(opened, chat);
        var window = await manager.PrepareAsync(_host.Provider("codex"), "test", [], cancellationToken: Token);
        var projected = Assert.Single(window.Messages, item => item.Role == Role.Tool);
        Assert.Contains($"seq={tool.Seq}", projected.Text);
        Assert.DoesNotContain("ULTRAMARINE", projected.Text);
        Assert.InRange(Encoding.UTF8.GetByteCount(projected.Text), 512, 701);
        Assert.Equal(4, manager.Estimate(_host.Provider("codex"), Token).Messages);
        var query = new RecallQuery("recall_tool", ToolCallId: _loop.Call.Id, Seq: tool.Seq);
        var saved = new StringBuilder();
        int pages = 0;
        do
        {
            var page = manager.Recall.ReadForInspection(query, false, Token);
            saved.Append(page.Text);
            query = query with { Cursor = page.NextCursor };
            Assert.InRange(++pages, 1, 15);
        } while (query.Cursor != null);
        Assert.True(pages > 1);
        Assert.Contains(LongReport(), saved.ToString());
        var found = manager.Recall.ReadForInspection(new("search", Query: "ULTRAMARINE-371940"), false, Token);
        Assert.Contains("Field study", found.Text);
        Assert.DoesNotContain("replaced", found.Text);

        (settings with { Enabled = false, PruneToolResults = false, KeepLongToolResults = false }).Save(opened, chat.AgentId);
        var ordinary = ConversationContext.Recent(opened.Scan(chat.Id, newestFirst: true), "", "", 400_000, Token);
        Assert.DoesNotContain("Field study", Assert.Single(ordinary, item => item.Role == Role.Tool).Text);
        var reenabled = new ScrollContextManager(opened, chat);
        var again = await reenabled.PrepareAsync(_host.Provider("codex"), "test", [], cancellationToken: Token);
        Assert.DoesNotContain("ULTRAMARINE", Assert.Single(again.Messages, item => item.Role == Role.Tool).Text);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("without-recall")]
    [InlineData("disabled")]
    [InlineData("background")]
    [InlineData("noninteractive")]
    public async Task LongToolResultsNeedBothOwnerOptInAndLocalInteractiveScroll(string mode)
    {
        var chat = ChatSpec.Create("default", source: mode == "background" ? "schedule" : "chat");
        _host.Store.SaveChat(chat);
        if (mode != "default")
            new ScrollOptions(Enabled: mode != "disabled", KeepLongToolResults: true).Save(_host.Store, chat.AgentId);
        await _host.Workspace(chat.AgentId).WriteTextAsync("report.md", LongReport(), Token);
        _loop.Call = new("read", "read_file", """{"file_path":"report.md"}""");
        var options = mode == "without-recall" ? RunOptions.SelectTools(["read_file"])
            : new RunOptions(Interactive: mode != "noninteractive");
        var result = await _host.Runtime.Start(chat.Id, "Read", options: options).Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, result.State);
        var saved = Assert.Single(_host.Store.History(chat.Id), item => item.Role == Role.Tool);
        Assert.Null(saved.ContextTag);
        Assert.False(saved.IsError, saved.Text);
        Assert.InRange(saved.Text.Length, 45_000, 50_000);
        Assert.DoesNotContain("ULTRAMARINE", saved.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LongToolResultsHonorShellApprovalAndRecheckThePreferenceAfterReview(bool revoke)
    {
        var agent = _host.CurrentAgent with { ShellEnabled = true };
        _host.SaveAgent(agent);
        var chat = _host.CreateChat(agent.Id);
        var settings = new ScrollOptions(KeepLongToolResults: true);
        settings.Save(_host.Store, agent.Id);
        await _host.Workspace(agent.Id).WriteTextAsync("study.md", LongReport(), Token);
        string command = OperatingSystem.IsWindows() ? "type study.md" : "cat study.md";
        _loop.Call = new("checked", "execute_shell_command", JsonSerializer.Serialize(new { command }));
        var turn = _host.StartTurn(chat.Id, "Report", options: RunOptions.SelectTools(["execute_shell_command", "recall_history"]));
        bool seen = false;
        await foreach (var frame in turn.WatchAsync(Token))
        {
            if (frame.Approval is not { } decision || seen) continue;
            Assert.Contains("1,000,000", decision.Warning);
            if (revoke) (settings with { KeepLongToolResults = false }).Save(_host.Store, agent.Id);
            seen = _host.Tasks.Decide(decision, true);
        }
        Assert.True(seen);
        var result = Assert.Single(_host.Store.History(chat.Id), item => item.Role == Role.Tool);
        Assert.False(result.IsError, result.Text);
        Assert.DoesNotContain("ULTRAMARINE", _loop.Result!.Text);
        Assert.Equal(!revoke, result.Text.Contains("ULTRAMARINE", StringComparison.Ordinal));
        Assert.Equal(revoke ? null : ScrollContextManager.LongToolResult, result.ContextTag);
    }
}
