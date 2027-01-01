using QwenPaw.CloudAgents;
using QwenPaw.Core;
using QwenPaw.Modes;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private static readonly CloudAgent Inventory = new("inventory", "https://inventory.example.org/fixture");
    private static readonly CloudAgent OtherCloud = new("other", "https://other.example.org", CloudAuth.Bearer, "PAW_OTHER_TOKEN");

    private ChatSpec ConnectCloudFixture()
    {
        var chat = _host.CreateChat("default");
        _host.SaveCloudAgents("default", "", [Inventory, OtherCloud]);
        _host.ConnectCloud(chat.Id, _host.CloudRegistry("default").Revision, [Inventory.Alias]);
        return chat;
    }

    [Fact]
    public async Task CloudAgentRegistrationCannotAuthorizeARequestAfterRestart()
    {
        var chat = ConnectCloudFixture();
        Assert.Equal(Inventory.Alias, Assert.Single(_host.ConnectedCloud(chat.Id)).Alias);
        Assert.Empty(_host.ConnectedCloud(_host.CreateChat("default").Id));
        await using var reopened = new PawHost(_root.FullName, _loop);
        Assert.Empty(reopened.ConnectedCloud(chat.Id));
        var settings = reopened.CloudRegistry("default");
        Assert.Equal(2, settings.Agents.Count);
        Assert.Throws<InvalidOperationException>(() => reopened.SaveCloudAgents("default", "", []));
        Assert.Throws<InvalidOperationException>(() => reopened.ConnectCloud(chat.Id, "", [Inventory.Alias]));
        Assert.Throws<ArgumentException>(() => reopened.ConnectCloud(chat.Id, settings.Revision, ["missing"]));
        Assert.Throws<ArgumentException>(() => reopened.ConnectCloud(chat.Id, settings.Revision, ["other", "other"]));
        reopened.ConnectCloud(chat.Id, settings.Revision, ["other"]);
        Assert.Empty(_host.ConnectedCloud(chat.Id));
        Assert.Equal("other", Assert.Single(reopened.ConnectedCloud(chat.Id)).Alias);
        await _host.DisconnectCloudAsync(chat.Id);
        Assert.Single(reopened.ConnectedCloud(chat.Id));
    }

    [Theory]
    [InlineData("http://server.example.org")]
    [InlineData("https://server.example.org/?token=hidden")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://user:pass@server.example.org")]
    public void RejectedCloudAgentDoesNotCreateARegistration(string url)
    {
        Assert.Throws<ArgumentException>(() => _host.SaveCloudAgents("default", "", [Inventory with { Url = url }]));
        Assert.Null(_host.Store.Setting("cloud-agents:default"));
    }

    [Fact]
    public async Task CloudAgentOffersOnlyChosenNamesAndRequiresDelegation()
    {
        var chat = ConnectCloudFixture();
        _loop.Call = new("list", "a2a_list", "{}");
        await _host.Runtime.Start(chat.Id, "local list").Completion.WaitAsync(Token);
        var tools = _loop.Tools.Where(t => t.Name.StartsWith("a2a_", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, tools.Length);
        Assert.Equal(2, tools.Count(t => t.RequiresApproval));
        Assert.False(_loop.Result!.IsError);
        Assert.Contains("inventory", _loop.Result.Text);
        Assert.DoesNotContain("PAW_OTHER_TOKEN", _loop.Result.Text);
        Assert.DoesNotContain("other", _loop.Result.Text);
        _loop.Call = null;
        await _host.Runtime.Start(chat.Id, "restricted", options: new(AllowDelegation: false)).Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name.StartsWith("a2a_", StringComparison.Ordinal));
        await _host.Runtime.Start(_host.CreateChat("default").Id, "another").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name.StartsWith("a2a_", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("a2a_discover", false)]
    [InlineData("a2a_discover", true)]
    [InlineData("a2a_call", false)]
    [InlineData("a2a_call", true)]
    public async Task CloudAgentRechecksRegistrationWhenAnsweringAPendingRequest(string name, bool revoke)
    {
        var chat = ConnectCloudFixture();
        await using var owner = new PawHost(_root.FullName, _loop);
        var call = new ToolCall("remote", name, name == "a2a_discover" ? """{"agent_alias":"inventory"}""" :
            """{"agent_alias":"inventory","message":"Synthetic test"}""");
        var result = await RunFileAsync(chat, call, revoke, approval =>
        {
            Assert.Equal(call, approval.Call);
            Assert.Contains(Inventory.Url, approval.Warning);
            if (!revoke) return;
            var settings = owner.CloudRegistry("default");
            owner.SaveCloudAgents("default", settings.Revision, [Inventory with { Url = "https://new.example.org" }]);
        });
        Assert.True(result.IsError);
        Assert.Contains(revoke ? "access changed" : "declined", result.Text);
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("delete")]
    [InlineData("clear")]
    [InlineData("history-reset")]
    public async Task CloudAgentGrantEndsWithTheSelectedHistory(string action)
    {
        var chat = ConnectCloudFixture();
        switch (action)
        {
            case "archive":
                await _host.ArchiveConversationAsync(chat.Id, true);
                await _host.ArchiveConversationAsync(chat.Id, false);
                break;
            case "delete": await _host.DeleteConversationAsync(chat.Id); break;
            case "clear": await _host.ChatCommandAsync(chat, "/clear --confirm", Token); break;
            case "history-reset": _host.Store.ReplaceHistory(chat.Id, []); break;
        }
        Assert.Empty(_host.ConnectedCloud(chat.Id));
        Assert.Null(_host.Store.Setting("cloud-session:" + chat.Id));
    }

    [Fact]
    public async Task CloudAgentCleanupDoesNotBypassAWorkflowInProgress()
    {
        var chat = ConnectCloudFixture();
        var mode = _host.Workflows.Start(chat.Id, WorkflowMode.Ralph, "Review inventory");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ChatCommandAsync(chat, "/clear --confirm", Token));
        Assert.Single(_host.ConnectedCloud(chat.Id));
        _host.Workflows.Cancel(chat.Id, mode.Id);
        await _host.ChatCommandAsync(chat, "/clear --confirm", Token);
        Assert.Empty(_host.ConnectedCloud(chat.Id));
    }

    [Fact]
    public async Task CloudAgentSettingsAndChatGrantsCannotSurviveDeletingAnAgent()
    {
        _host.SaveAgent(new("editor", "Editor", "", "codex"), create: true);
        _host.SaveCloudAgents("editor", "", [Inventory]);
        var chat = _host.CreateChat("editor");
        _host.ConnectCloud(chat.Id, _host.CloudRegistry("editor").Revision, ["inventory"]);
        await _host.DeleteAgentAsync("editor");
        Assert.Empty(_host.ConnectedCloud(chat.Id));
        Assert.Null(_host.Store.Setting("cloud-agents:editor"));
        Assert.Null(_host.Store.Setting("cloud-session:" + chat.Id));
    }
}
