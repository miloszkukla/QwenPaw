using QwenPaw.Batch;
using QwenPaw.Core;
using QwenPaw.Loops;
using QwenPaw.Runtime;
using QwenPaw.Storage;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    [Theory]
    [InlineData("write_file", false, false)]
    [InlineData("write_file", false, true)]
    [InlineData("write_file", true, false)]
    [InlineData("run_tool_batch", true, false)]
    [InlineData("batch-setting", true, false)]
    [InlineData("all-tools", false, false)]
    public async Task PendingApprovalCannotOverrideANewerToolRevocation(string removed, bool batch, bool selected)
    {
        const string args = """{"file_path":"pending.md","content":"withdrawn"}""";
        var chat = batch ? BatchChat("""
            {"actions":[{"tool_name":"write_file","arguments":{"file_path":"pending.md","content":"withdrawn"}}]}
            """) : _host.CreateChat("default");
        if (!batch) _loop.Call = new("write", "write_file", args);
        var run = _host.StartTurn(chat.Id, "Write notes", options: selected ? RunOptions.SelectTools(["write_file"]) : null);
        bool seen = false;
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (frame.Approval is not { } review || seen) continue;
            Assert.Equal("write_file", review.Call.Name);
            using var other = new PawStore(_root.FullName);
            var expected = other.GetAgent("default")!;
            if (removed == "all-tools") other.SaveAgent(expected with { ToolsEnabled = false });
            else if (removed == "batch-setting") new LoopOptions(ToolBatches: false).Save(other, "default");
            else other.UpdateDisabledTools(expected, [removed]);
            seen = _host.Tasks.Decide(review, true);
        }
        Assert.True(seen, _loop.Result?.Text);
        Assert.True(_loop.Result!.IsError);
        Assert.Contains("Tool permissions changed", _loop.Result.Text);
        Assert.False(File.Exists(Path.Combine(_host.Workspace("default").Root, "pending.md")));
        var receipt = Assert.Single(_host.Store.History(chat.Id), m => m.Role == Role.Tool);
        Assert.Equal(batch ? ToolBatch.Name : "write_file", receipt.ToolName);
        Assert.True(receipt.IsError);
    }

    [Fact]
    public async Task ARevocationForADifferentAgentOrToolDoesNotCancelTheReviewedAction()
    {
        _host.SaveAgent(new("isolated", "Isolated", "", "codex"), create: true);
        var chat = _host.CreateChat("default");
        _loop.Call = new("write", "write_file", """{"file_path":"approved.md","content":"allowed"}""");
        var run = _host.StartTurn(chat.Id, "Write notes");
        bool seen = false;
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (frame.Approval is not { } review || seen) continue;
            using var other = new PawStore(_root.FullName);
            other.UpdateDisabledTools(other.GetAgent("default")!, ["append_file"]);
            other.UpdateDisabledTools(other.GetAgent("isolated")!, ["write_file"]);
            seen = _host.Tasks.Decide(review, true);
        }
        Assert.True(seen);
        Assert.False(_loop.Result!.IsError, _loop.Result.Text);
        Assert.Equal("allowed", await _host.Workspace("default").ReadTextAsync("approved.md", Token));
    }
}
