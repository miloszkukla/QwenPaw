using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private async Task<ChatMessage> RunFileAsync(ChatSpec chat, ToolCall call, bool approve = true,
        Action<ToolApproval>? review = null)
    {
        _loop.Call = call;
        var run = _host.Runtime.Start(chat.Id, "Read this file");
        bool decided = false;
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (decided || frame.Approval is not { } approval) continue;
            try { review?.Invoke(approval); }
            finally { decided = _host.Tasks.Decide(approval, approve); }
        }
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.True(decided, _loop.Result?.Text);
        return _loop.Result!;
    }

    private static ToolCall SendFile(string file = "report.md") =>
        new("delivery", "send_file_to_user", JsonSerializer.Serialize(new { file_path = file }));

    [Fact]
    public async Task DeliveredCopySurvivesRestartAndSourceRemovalAndCannotBeOpenedFromAnotherChat()
    {
        var chat = _host.CreateChat("default");
        const string text = "Private evidence · 547614";
        var workspace = _host.Workspace(chat.AgentId);
        await workspace.WriteTextAsync("report.md", text, Token);
        _host.EnableMediaTools(chat.AgentId, true);
        var result = await RunFileAsync(chat, SendFile());
        Assert.False(result.IsError, result.Text);
        Assert.Null(result.Attachments);
        Assert.DoesNotContain("547614", result.Text);
        using var receipt = JsonDocument.Parse(result.Text);
        Assert.True(receipt.RootElement.GetProperty("delivered").GetBoolean());
        var item = Assert.Single(_host.ReceivedFiles(chat.Id));
        Assert.Equal("report.md", item.Name);
        Assert.Equal(item.Sha256, receipt.RootElement.GetProperty("sha256").GetString());
        workspace.DeleteFile(item.Name);
        _host.EnableMediaTools(chat.AgentId, false);

        await using var reopened = new PawHost(_root.FullName, _loop);
        Assert.Equal(text, Encoding.UTF8.GetString(await reopened.ReadReceivedAsync(chat.Id, item.Id, Token)));
        var other = reopened.CreateChat(chat.AgentId);
        Assert.Empty(reopened.ReceivedFiles(other.Id));
        await Assert.ThrowsAsync<FileNotFoundException>(() => reopened.ReadReceivedAsync(other.Id, item.Id, Token));
        Assert.Throws<FileNotFoundException>(() => reopened.RemoveReceived(other.Id, item.Id));
        Assert.Throws<FileNotFoundException>(() => reopened.RemoveReceived(chat.Id, "../outside"));
        await reopened.ArchiveConversationAsync(chat.Id, true);
        Assert.Equal(item, Assert.Single(reopened.ReceivedFiles(chat.Id)));
        reopened.RemoveReceived(chat.Id, item.Id);
        Assert.Empty(_host.ReceivedFiles(chat.Id));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root.FullName, "received"), "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeniedOrRevokedMediaActionsNeverDeliverBytes(bool changed)
    {
        var chat = _host.CreateChat("default");
        await _host.Workspace(chat.AgentId).WriteTextAsync("report.md", "Example", Token);
        _host.EnableMediaTools(chat.AgentId, true);
        var result = await RunFileAsync(chat, SendFile(), changed, approval =>
        {
            Assert.Contains("local chat", approval.Warning);
            if (!changed) return;
            _host.EnableMediaTools(chat.AgentId, false);
            _host.EnableMediaTools(chat.AgentId, true);
        });
        Assert.True(result.IsError);
        Assert.Empty(_host.ReceivedFiles(chat.Id));
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, "received")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DamagedCopyFailsValidationAndOwnerDeletionClearsTheInventoryAndBytes(bool deleteAgent)
    {
        _host.SaveAgent(new("editor", "Editor", "", "codex"), create: true);
        var chat = _host.CreateChat("editor");
        await _host.Workspace(chat.AgentId).WriteTextAsync("report.md", "Example", Token);
        _host.EnableMediaTools(chat.AgentId, true);
        Assert.False((await RunFileAsync(chat, SendFile())).IsError);
        var item = Assert.Single(_host.ReceivedFiles(chat.Id));
        var stored = Assert.Single(Directory.GetFiles(Path.Combine(_root.FullName, "received"), "*", SearchOption.AllDirectories));
        Assert.Equal(item.Id + ".bin", Path.GetFileName(stored));
        await File.WriteAllTextAsync(stored, "Changed", Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => _host.ReadReceivedAsync(chat.Id, item.Id, Token));
        if (deleteAgent)
        {
            await _host.DeleteAgentAsync(chat.AgentId);
            Assert.Null(_host.Store.Setting("media-tools:editor"));
        }
        else await _host.DeleteConversationAsync(chat.Id);
        Assert.Null(_host.Store.Setting("delivery:" + chat.Id));
        Assert.False(File.Exists(stored));
    }

    [Fact]
    public async Task MediaToolsRequireActiveLocalChatWithFileAccessAndSeparateAgentGrant()
    {
        var chat = _host.CreateChat("default");
        async Task Offers(ChatSpec target, bool expected)
        {
            var run = await _host.Runtime.Start(target.Id, "Show tools").Completion.WaitAsync(Token);
            Assert.Equal(RunState.Completed, run.State);
            string[] names = ["send_file_to_user", "view_audio", "view_image", "view_video"];
            Assert.Equal(expected ? names : [], _loop.Tools.Where(t => names.Contains(t.Name) && t.RequiresApproval)
                .Select(t => t.Name).Order().ToArray());
        }
        Assert.False(_host.MediaToolsEnabled("default"));
        await Offers(chat, false);
        _host.EnableMediaTools("default", true);
        await Offers(chat, true);
        var remote = ChatSpec.Create("default", channel: "telegram", source: "channel");
        _host.Store.SaveChat(remote);
        await Offers(remote, false);
        Assert.Throws<InvalidOperationException>(() => _host.ReceivedFiles(remote.Id));
        _host.SaveAgent(new("editor", "Editor", "", "codex"), create: true);
        await Offers(_host.CreateChat("editor"), false);
        _host.SaveAgent(_host.Agent("default") with { DisabledTools = ["read_file"] });
        await Offers(chat, false);
        _host.SaveAgent(_host.Agent("default") with { DisabledTools = null });
        _host.SaveSecurity("default", new(DeniedTools: ["read_file"]));
        await Offers(chat, false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScrollRequiresAnotherApprovalForArchivedToolMediaWithoutLosingItsText(bool allow)
    {
        var chat = _host.CreateChat("default");
        var image = new Attachment("evidence.png", "image/png", "AQID");
        _host.Store.Append(chat.Id, new(Role.User, "Read the evidence"));
        _host.Store.Append(chat.Id, new(Role.Assistant, "", [new("view", "view_image", "{}")]));
        _host.Store.Append(chat.Id, new(Role.Tool, "Preserved metadata", ToolCallId: "view",
            ToolName: "view_image", Attachments: [image]));
        _host.Store.Append(chat.Id, new(Role.Assistant, "Reviewed."));
        var result = await RunFileAsync(chat, new("recover", "recall_history",
            """{"op":"recall_tool","tool_call_id":"view"}"""), allow,
            approval => Assert.Contains("evidence.png", approval.Warning));
        Assert.Contains("Preserved metadata", result.Text);
        if (allow) Assert.Equal(image, Assert.Single(result.Attachments!));
        else
        {
            Assert.Null(result.Attachments);
            Assert.Contains("withheld", result.Text);
        }
        Assert.Equal(image, Assert.Single(_host.Store.History(chat.Id)[2].Attachments!));
    }
}
