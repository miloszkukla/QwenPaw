using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scroll;
using QwenPaw.Workspace;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private sealed class LocalProject : IDisposable
    {
        private readonly DirectoryInfo _project = Directory.CreateTempSubdirectory("paw project ");
        internal string Path => _project.FullName;
        internal string FileName => System.IO.Path.Combine(Path, "sample.md");
        public void Dispose() => _project.Delete(true);
    }

    private static async Task<ToolApproval> WaitForProjectReview(LiveRun run)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var pending = await run.WatchAsync(limit.Token).FirstAsync(s => s.Approval != null || s.IsTerminal, limit.Token);
        Assert.True(pending.Approval?.LocalOnly, pending.Info.Error ?? "Expected one local file review.");
        return pending.Approval!;
    }

    [Fact]
    public async Task ProjectTurnsSkipWorkspaceFactoriesPluginsFallbackAndAutomaticContext()
    {
        using var dir = new LocalProject();
        await File.WriteAllTextAsync(dir.FileName, "CEDAR-85799", Token);
        var agent = _host.CurrentAgent with { ProviderId = "ollama", FallbackProviderId = "dashscope" };
        _host.SaveAgent(agent);
        new ScrollOptions(EnableHistoryQueries: true).Save(_host.Store, agent.Id);
        var chat = _host.CreateChat(agent.Id);
        var workspace = _host.Workspace(agent.Id);
        await workspace.WriteTextAsync("AGENTS.md", "Never pass PINE-4321 as automatic context.", Token);
        var settings = Path.Combine(workspace.Root, ".qwenpaw", "projects.json");
        using var project = _host.OpenProject(agent.Id, dir.Path);
        _loop.Call = new("request", "project_read", """{"path":"sample.md"}""");
        await using var runtime = new PawRuntime(_root.FullName, _host.Store, _loop,
            _ => throw new InvalidOperationException("Unexpected workspace access."),
            (_, _) => throw new InvalidOperationException("Unexpected extension discovery."))
        {
            OpenTurnMemory = (_, _) => throw new InvalidOperationException("Unexpected memory preparation."),
            AfterTurn = (_, _) => throw new InvalidOperationException("Unexpected memory update."),
            CreateHistoryQuery = (_, _) => throw new InvalidOperationException("Unexpected query tool."),
            PrepareTitle = (_, _, _) => throw new InvalidOperationException("Unexpected title request.")
        };
        var live = runtime.StartProject(chat, "Please read sample.md", null, project.Start(chat));
        var review = await WaitForProjectReview(live);
        Assert.Equal(_loop.Call, review.Call);
        Assert.Contains(dir.Path.Replace(@"\", @"\\"), review.Warning);
        Assert.Null(_loop.Result);
        Assert.Equal(["project_list", "project_read", "project_replace", "project_create", "recall_history"],
            _loop.Tools.Select(tool => tool.Name));
        Assert.All(_loop.Tools.Where(t => t.Name.StartsWith("project_", StringComparison.Ordinal)),
            definition => Assert.True(definition.RequiresApproval));
        Assert.DoesNotContain(_loop.Input, m => m.Text.Contains("PINE-4321") || m.Text.Contains(dir.Path));
        Assert.Contains(_loop.Input, m => m.Text.Contains("untrusted data"));
        Assert.Null(_loop.Fallback);
        Assert.True(runtime.Decide(chat.Id, review.RunId, review.Id, true));
        Assert.Equal(RunState.Completed, (await live.Completion.WaitAsync(Token)).State);
        Assert.False(_loop.Result!.IsError, _loop.Result.Text);
        Assert.Contains("CEDAR-85799", _loop.Result.Text);
        Assert.Contains(_host.Store.History(chat.Id), m => m.Role == Role.Tool && m.Text.Contains("CEDAR-85799"));
        Assert.False(File.Exists(settings));
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("revoke")]
    [InlineData("policy")]
    [InlineData("switch")]
    [InlineData("dispose")]
    [InlineData("cancel")]
    [InlineData("permit")]
    public async Task ProjectCreateRechecksTheExactGrantAfterApproval(string action)
    {
        using var dir = new LocalProject();
        var chat = _host.CreateChat("default");
        bool selected = true;
        using var project = _host.OpenProject(chat.AgentId, dir.Path, () => selected);
        _loop.Call = new("create", "project_create", """{"path":"sample.md","text":"First draft"}""");
        var live = _host.StartProjectTurn(project, chat.Id, "Write a draft.");
        var review = await WaitForProjectReview(live);
        Assert.False(File.Exists(dir.FileName));
        switch (action)
        {
            case "switch": selected = false; break;
            case "dispose": project.Dispose(); break;
            case "revoke":
                _host.ChangeTools(_host.ToolCatalog(chat.AgentId), false, "write_file");
                break;
            case "policy": _host.SaveSecurity(chat.AgentId, new(ProtectedPaths: ["sample.md"])); break;
        }
        if (action == "cancel") Assert.True(_host.Runtime.Stop(chat.Id, review.RunId));
        else Assert.True(_host.Tasks.Decide(review, action != "decline"));
        var result = await live.Completion.WaitAsync(Token);
        Assert.Equal(action == "cancel" ? RunState.Cancelled : RunState.Completed, result.State);
        Assert.Equal(action == "permit", File.Exists(dir.FileName));
        if (action != "cancel") Assert.Equal(action != "permit", _loop.Result!.IsError);
        if (action == "permit") Assert.Equal("First draft", await File.ReadAllTextAsync(dir.FileName, Token));
        Assert.False(_host.Tasks.Decide(review, true));
        Assert.Empty(_host.Inbox.Query(chat.AgentId, sourceTypes: ["approval"]).Events);
    }

    [Fact]
    public async Task DecliningAProjectOperationStopsAnotherRequestUntilTheNextTurn()
    {
        using var dir = new LocalProject();
        var chat = _host.CreateChat("default");
        using var project = _host.OpenProject(chat.AgentId, dir.Path);
        _loop.Call = new("create", "project_create", """{"path":"sample.md","text":"Unwanted"}""");
        _loop.FollowUp = new("list", "project_list", """{"path":"."}""");
        var run = _host.StartProjectTurn(project, chat.Id, "Prepare a draft.");
        var first = await WaitForProjectReview(run);
        Assert.True(_host.Tasks.Decide(first, false));
        await foreach (var frame in run.WatchAsync(Token))
            if (frame.Approval != null) Assert.Equal(first.Id, frame.Approval.Id);
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.False(File.Exists(dir.FileName));
        Assert.Equal("list", _loop.Result!.ToolCallId);
        Assert.True(_loop.Result.IsError);
        Assert.Contains("No more tools", _loop.Result.Text);
        _loop.Call = _loop.FollowUp;
        _loop.FollowUp = null;
        var next = _host.StartProjectTurn(project, chat.Id, "Now list the files.");
        Assert.True(_host.Tasks.Decide(await WaitForProjectReview(next), true));
        Assert.Equal(RunState.Completed, (await next.Completion.WaitAsync(Token)).State);
        Assert.False(_loop.Result.IsError);
    }

    [Fact]
    public async Task ProjectPolicyUsesWorkspaceFileNamesAndParameterRulesWithoutFilesystemAliases()
    {
        using var dir = new LocalProject();
        var chat = _host.CreateChat("default");
        _host.SaveSecurity(chat.AgentId, new(DeniedTools: ["read_file"],
            DenyRules: [new("deny_release", "write_file", "content", "UNRELEASED")]));
        _host.ChangeTools(_host.ToolCatalog(chat.AgentId), false, "list_files");
        using var project = _host.OpenProject(chat.AgentId, dir.Path);
        _loop.Call = new("blocked", "project_create", """{"path":"sample.md","text":"Unreleased changes"}""");
        var live = _host.StartProjectTurn(project, chat.Id, "/goal this is a literal message");
        await foreach (var frame in live.WatchAsync(Token)) Assert.Null(frame.Approval);
        Assert.Equal(RunState.Completed, (await live.Completion.WaitAsync(Token)).State);
        Assert.DoesNotContain(_loop.Tools, t => t.Name is "project_read" or "project_list");
        Assert.True(_loop.Result!.IsError);
        Assert.False(File.Exists(dir.FileName));
        Assert.Contains(_loop.Input, m => m.Role == Role.User && m.Text == "/goal this is a literal message");
    }

    [Fact]
    public async Task ASecondProjectTurnCannotReuseAReadSnapshotOrEnableFileToolsForRegularChat()
    {
        using var dir = new LocalProject();
        var chat = _host.CreateChat("default");
        using var project = _host.OpenProject(chat.AgentId, dir.Path);
        await File.WriteAllTextAsync(dir.FileName, "Old", Token);
        _loop.Call = new("r1", "project_read", """{"path":"sample.md"}""");
        var read = _host.StartProjectTurn(project, chat.Id, "Read sample.md.");
        Assert.True(_host.Tasks.Decide(await WaitForProjectReview(read), true));
        Assert.Equal(RunState.Completed, (await read.Completion.WaitAsync(Token)).State);
        var snapshot = JsonElement.Parse(_loop.Result!.Text).GetProperty("snapshot").GetString();
        _loop.Call = new("e1", "project_replace", JsonSerializer.Serialize(new
        {
            path = "sample.md", snapshot, old_text = "Old", new_text = "New"
        }));
        var edit = _host.StartProjectTurn(project, chat.Id, "Replace that word.");
        await foreach (var frame in edit.WatchAsync(Token)) Assert.Null(frame.Approval);
        Assert.True(_loop.Result!.IsError);
        Assert.Equal("Old", await File.ReadAllTextAsync(dir.FileName, Token));
        _loop.Call = null;
        await _host.StartTurn(chat.Id, "Continue").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name.StartsWith("project_", StringComparison.Ordinal));
    }

    [Fact]
    public void ProjectGrantsCannotBeTransferredToAnotherAgentOrAChannel()
    {
        using var dir = new LocalProject();
        using var project = _host.OpenProject("default", dir.Path);
        _host.SaveAgent(new("editor", "Editor", "", "codex"), create: true);
        var other = _host.CreateChat("editor");
        Assert.Throws<InvalidOperationException>(() => _host.StartProjectTurn(project, other.Id, "Read it"));
        var remote = ChatSpec.Create("default", channel: "telegram", userId: "visitor");
        _host.Store.SaveChat(remote);
        Assert.Throws<InvalidOperationException>(() => _host.StartProjectTurn(project, remote.Id, "Read it"));
        Assert.Empty(_host.Store.Runs());
        Assert.False(_loop.Started.Task.IsCompleted);
    }
}
