using QwenPaw.Acp;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    // Tests exercise configuration, discovery and permission denial. This program is never started.
    private AcpRunner Runner(string name) => new(name, new(Environment.ProcessPath!, _root.FullName, ["--acp"], ["DEMO_KEY"]));

    private void SelectRunner()
    {
        _host.SaveRunners("default", "", [Runner("selected"), Runner("other")]);
        _host.ConnectRunners("default", _host.Runners("default").Revision, ["selected"]);
    }

    [Fact]
    public async Task RunnerSettingsRequireFreshOwnerReviewAndDoNotEnableAnyProcessesOnRestart()
    {
        var before = _host.Runners("default");
        SelectRunner();
        Assert.Equal(["selected"], _host.ConnectedRunners("default"));
        var saved = _host.Runners("default");
        Assert.Equal(2, saved.Runners.Count);
        Assert.Throws<InvalidOperationException>(() => _host.SaveRunners("default", saved.Revision, []));
        await using var reopened = new PawHost(_root.FullName, _loop);
        Assert.Empty(reopened.ConnectedRunners("default"));
        Assert.Equal(saved.Revision, reopened.Runners("default").Revision);
        Assert.Throws<InvalidOperationException>(() => reopened.SaveRunners("default", before.Revision, []));
        Assert.Throws<InvalidOperationException>(() => reopened.ConnectRunners("default", before.Revision, ["other"]));
        Assert.Throws<ArgumentException>(() => reopened.ConnectRunners("default", saved.Revision, ["unknown"]));
        await _host.DisconnectRunnersAsync("default");
        Assert.Empty(_host.ConnectedRunners("default"));
        _host.SaveRunners("default", saved.Revision, [Runner("other")]);
        Assert.Throws<InvalidOperationException>(() => reopened.ConnectRunners("default", saved.Revision, ["selected"]));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task DelegationHonorsOwnerApprovalAndRevalidatesTheExactSavedRunner(bool approve, bool replace)
    {
        SelectRunner();
        var chat = _host.CreateChat("default");
        _loop.Call = new("id", "delegate_external_agent", """{"action":"list"}""");
        var run = _host.Runtime.Start(chat.Id, "Review runners");
        bool decided = false;
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (decided || frame.Approval is not { } approval) continue;
            if (replace)
            {
                await using var other = new PawHost(_root.FullName, _loop);
                other.SaveRunners("default", other.Runners("default").Revision, [Runner("other")]);
            }
            decided = _host.Tasks.Decide(approval, approve);
        }
        Assert.True(decided, _loop.Result?.Text);
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Equal(!approve || replace, _loop.Result!.IsError);
        if (!approve || replace) return;
        Assert.Contains("selected", _loop.Result.Text);
        Assert.DoesNotContain("other", _loop.Result.Text);
        Assert.DoesNotContain("DEMO_KEY", _loop.Result.Text);
        Assert.DoesNotContain(Environment.ProcessPath!, _loop.Result.Text);
    }

    [Fact]
    public async Task RunnerBindingsAreRestrictedToTheSelectedAgentAndAnActiveLocalConversation()
    {
        var local = _host.CreateChat("default");
        _host.SaveAgent(new("editor", "Editor", "", "codex"), create: true);
        _host.SaveRunners("editor", "", [Runner("external")]);
        _host.ConnectRunners("editor", _host.Runners("editor").Revision, ["external"]);
        await _host.Runtime.Start(local.Id, "List").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "delegate_external_agent");
        var chat = _host.CreateChat("editor");
        await _host.Runtime.Start(chat.Id, "List").Completion.WaitAsync(Token);
        Assert.Contains(_loop.Tools, t => t.Name == "delegate_external_agent" && t.RequiresApproval);
        await _host.Runtime.Start(chat.Id, "Scoped", options: new(AllowDelegation: false)).Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "delegate_external_agent");
        var remote = ChatSpec.Create("editor", "Remote", channel: "telegram", source: "channel");
        _host.Store.SaveChat(remote);
        await _host.Runtime.Start(remote.Id, "List").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "delegate_external_agent");
        Assert.True((await _host.ArchiveConversationAsync(chat.Id, true)).Archived);
        Assert.False((await _host.ArchiveConversationAsync(chat.Id, false)).Archived);
        await _host.DeleteConversationAsync(chat.Id);
        await _host.DeleteAgentAsync("editor");
        Assert.Empty(_host.ConnectedRunners("editor"));
        Assert.Null(_host.Store.Setting("acp:editor"));
    }

    [Fact]
    public async Task ExternalRunnerStartStaysBehindReviewAndArbitraryProgramsAreBlocked()
    {
        SelectRunner();
        var chat = _host.CreateChat("default");
        _loop.Call = new("id", "delegate_external_agent", """{"action":"start","runner":"selected","message":"ping"}""");
        var run = _host.Runtime.Start(chat.Id, "Check approval");
        bool decided = false;
        await foreach (var frame in run.WatchAsync(Token))
        {
            if (decided || frame.Approval is not { } approval) continue;
            Assert.Contains("operating system permissions", approval.Warning);
            decided = _host.Tasks.Decide(approval, false);
        }
        Assert.True(decided);
        Assert.True(_loop.Result!.IsError);
        _loop.Call = new("extra", "delegate_external_agent", """{"action":"start","runner":"other"}""");
        var blocked = _host.Runtime.Start(chat.Id, "Not selected");
        await foreach (var frame in blocked.WatchAsync(Token)) Assert.Null(frame.Approval);
        Assert.True(_loop.Result!.IsError);
        Assert.Contains("configured runner", _loop.Result.Text);
    }
}
