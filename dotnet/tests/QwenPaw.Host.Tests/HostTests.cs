using System.Runtime.CompilerServices;
using QwenPaw.Channels;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scheduling;
using QwenPaw.Scroll;
using QwenPaw.Workspace;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-host-");
    private readonly ReplyLoop _loop = new();
    private readonly PawHost _host;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public HostTests() => _host = new(_root.FullName, _loop);

    [Fact]
    public async Task RemovingAnAgentCannotLeaveAnActiveScheduleOrBrowserGrantForItsReplacement()
    {
        var editor = new AgentProfile("editor", "Editor", "", "codex");
        _host.SaveAgent(editor, create: true);
        var chat = _host.CreateChat(editor.Id);
        _host.SelectAgent(editor.Id);
        _host.Proactive.Configure(editor.Id, chat.Id, true);
        _host.Browser.Enable(editor.Id, new(AllowedOrigins: ["https://example.org"]));
        var task = _host.SaveJob(new(editor.Id, "Task", "Look up a book"),
            JobSchedule.Once(DateTimeOffset.UtcNow.AddDays(1)));
        await _host.Workspace(editor.Id).WriteTextAsync("keep.md", "workspace file", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.DeleteAgentAsync("default"));
        using (_host.Runtime.ReserveIdle(chat.Id))
            await Assert.ThrowsAsync<ChatBusyException>(() => _host.DeleteAgentAsync(editor.Id));
        Assert.True(_host.Browser.IsEnabled(editor.Id));
        Assert.True(Assert.Single(_host.Jobs(editor.Id)).Job.Enabled);
        await _host.DeleteAgentAsync(editor.Id);
        Assert.Equal("default", _host.CurrentAgent.Id);
        Assert.Null(_host.Store.GetChat(chat.Id));
        Assert.Equal(0, _host.Proactive.Clear(editor.Id));
        _host.SaveAgent(editor, create: true);
        Assert.False(_host.Browser.IsEnabled(editor.Id));
        var retained = Assert.Single(_host.Jobs(editor.Id)).Job;
        Assert.Equal(task.Id, retained.Id);
        Assert.False(retained.Enabled);
        Assert.Equal("workspace file", await _host.Workspace(editor.Id).ReadTextAsync("keep.md", Token));
    }

    [Fact]
    public async Task DefaultProfileIsLocalAndNeverDownloadsOrStartsAModelImplicitly()
    {
        Assert.Equal("default", _host.CurrentAgent.Id);
        Assert.Equal(ModelRouter.Local.Id, _host.CurrentAgent.ProviderId);
        Assert.False(_host.Models.IsRunning);
        Assert.Equal("max", _host.Provider("codex").ReasoningEffort);
        Assert.Equal("fast", _host.Provider("codex").ServiceTier);
        Assert.Contains(_host.Store.Providers(), p => p.Id == "dashscope");
        Assert.Contains(_host.Store.Providers(), p => p.Kind == ProviderKind.Ollama);
        var chat = _host.CreateChat("default");
        var run = _host.Runtime.Start(chat.Id, "One question");
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Contains(_loop.Tools, t => t.Name == "recall_history");
        Assert.Contains(_loop.Tools, t => t.Name == "memory_search");
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "execute_shell_command");
        Assert.Contains(_loop.Input, m => m.Role == Role.System);
        Assert.True(new ScrollContextManager(_host.Store, chat).State.InputTokens < 6000);
        Assert.False(_host.Models.IsRunning);
        Assert.Equal("One question", _host.Chat(chat.Id).Name);
        await _host.DisposeAsync();
        await using var reopened = new PawHost(_root.FullName, _loop);
        Assert.Equal("answer", EvictionIndex.VisibleText(reopened.Store.History(chat.Id).Last()));
        Assert.Equal(2, reopened.Store.History(chat.Id).Count);
        Assert.Single(reopened.Store.Agents());
    }

    [Fact]
    public async Task ProactiveIdleChecksSendOneToolFreeSuggestionToTheOwningInbox()
    {
        var clock = new SuggestionClock();
        await using var host = new PawHost(_root.FullName, _loop, suggestionClock: clock);
        var chat = host.CreateChat("default", providerId: "codex");
        await host.Workspace("default").WriteTextAsync("private.md", "SAPPHIRE", Token);
        host.Store.Append(chat.Id, new(Role.User, "I need to make an inventory of library books."));
        host.Store.Append(chat.Id, new(Role.Assistant, "We can group them by section."));
        Assert.False(host.Proactive.Status(chat.AgentId, chat.Id).Enabled);
        Assert.Contains("1 minute", await host.ChatCommandAsync(chat, "/proactive 1", Token));
        Assert.Equal(0, await host.Proactive.TickAsync(cancellationToken: Token));
        clock.Advance();
        Assert.Equal(1, await host.Proactive.TickAsync(cancellationToken: Token));
        Assert.Equal(0, await host.Proactive.TickAsync(cancellationToken: Token));
        Assert.Equal(2, host.Store.History(chat.Id).Count);
        Assert.Empty(_loop.Tools);
        Assert.Contains(_loop.Input, m => m.Text.Contains("inventory"));
        Assert.DoesNotContain(_loop.Input, m => m.Text.Contains("SAPPHIRE"));
        var item = Assert.Single(host.Inbox.Query(chat.AgentId).Events);
        Assert.Equal("proactive", item.SourceType);
        Assert.Equal(chat.SessionId, item.SessionId);
        Assert.Contains("off", await host.ChatCommandAsync(chat, "/proactive off", Token));
        Assert.False(host.Proactive.Status(chat.AgentId, chat.Id).Enabled);
    }

    private sealed class SuggestionClock : TimeProvider
    {
        private TimeSpan _offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;
        public void Advance() => _offset += TimeSpan.FromMinutes(2);
    }

    [Fact]
    public async Task HistoryExportIsBoundToOneChatAndOnlyVerifiedBytesCanReplaceItsMessages()
    {
        var chat = _host.CreateChat("default", providerId: "codex");
        Task<string?> Command(string value) => _host.ChatCommandAsync(chat, value, Token);
        await _host.StartTurn(chat.Id, "Sample question").Completion.WaitAsync(Token);
        var before = _host.Store.History(chat.Id);
        var dump = await Command("/dump_history");
        string path = dump!.Split('\n')[^1];
        Assert.True(File.Exists(path));
        Assert.False(path.StartsWith(_host.Workspace(chat.AgentId).Root, StringComparison.Ordinal));
        var other = _host.CreateChat("default");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ChatCommandAsync(other, "/load_history", Token));
        Assert.Contains("confirm", await Command("/clear"));
        Assert.Equal(2, _host.Store.History(chat.Id).Count);
        _host.Store.SetSetting("visual-receipt:" + chat.Id, "receipt");
        _host.Store.SetSetting("data-chat:" + chat.Id, "example");
        _host.Store.SetSetting("creator-chat:default:" + chat.Id, "project");
        Assert.Contains("cleared", await Command("/clear --confirm"));
        Assert.Empty(_host.Store.History(chat.Id));
        Assert.Single(_host.Store.Runs(chat.Id));
        foreach (var prefix in new[] { "scroll:", "visual-receipt:", "data-chat:", "creator-chat:default:" })
            Assert.Null(_host.Store.Setting(prefix + chat.Id));
        string confirm = (await Command("/load_history"))!.Split('\n')[^1];
        Assert.Empty(_host.Store.History(chat.Id));
        Assert.Contains("Restored 2", await Command(confirm));
        Assert.Equal(before.Select(m => (m.Id, m.Text)), _host.Store.History(chat.Id).Select(m => (m.Id, m.Text)));
        await File.AppendAllTextAsync(path, " ", Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => Command(confirm));
        Assert.Equal(2, _host.Store.History(chat.Id).Count);
        Assert.Single(_host.Store.Runs(chat.Id));
    }

    [Fact]
    public async Task NewConversationCapturesEligibleNotesAndRetainsProviderWithoutCopyingRawTurns()
    {
        var chat = _host.CreateChat("default", providerId: "codex");
        _host.Store.Append(chat.Id, new(Role.User, "Remember the violet folder at the library."));
        _host.Store.Append(chat.Id, new(Role.Assistant, "The library folder is violet."));
        var fresh = await _host.NewConversationAsync(chat, Token);
        Assert.Equal("codex", fresh.ProviderId);
        Assert.NotEqual(chat.Id, fresh.Id);
        Assert.Empty(_host.Store.History(fresh.Id));
        Assert.Equal(2, _host.Store.History(chat.Id).Count);
        Assert.NotEmpty(await _host.Memory("default").SearchAsync("violet", cancellationToken: Token));
    }

    [Fact]
    public async Task HostCommandsSelectOnlyConfiguredModelsAndKeepMachineSettingsInTheProfile()
    {
        var chat = _host.CreateChat("default");
        Task<string?> Command(string value) => _host.ChatCommandAsync(chat, value, Token);
        Assert.Contains("codex:", await Command("/model list"));
        var selected = _host.Provider("codex");
        Assert.Contains("codex", await Command("/model codex:" + selected.Model));
        Assert.Equal("codex", _host.Chat(chat.Id).ProviderId);
        await Assert.ThrowsAsync<ArgumentException>(() => Command("/model codex:unknown"));
        Assert.Contains("context", await Command("/model info codex"));
        await Command("/model reset");
        Assert.Null(_host.Chat(chat.Id).ProviderId);
        Assert.Contains("Local engine", await Command("/status"));
        Assert.Contains("off", await Command("/auto_memory_status"));
        Assert.Empty(_host.Store.History(chat.Id));
        _host.SetLocalThreads(2);
        await using var reloaded = new PawHost(_root.FullName, _loop);
        Assert.Equal(2, reloaded.LocalThreads);
        Assert.Throws<ArgumentOutOfRangeException>(() => _host.SetLocalThreads(257));
        _host.SetLocalThreads(0);
        Assert.Equal(0, reloaded.LocalThreads);
        Assert.False(reloaded.Models.IsRunning);
    }

    [Fact]
    public async Task AutomaticSnapshotsTrackChatProgressAndReopenAfterRestartWithoutRevertingTheWorkspace()
    {
        var chat = _host.CreateChat("default", providerId: "codex");
        var service = _host.Checkpoints(chat.AgentId);
        Assert.False(service.HasSettings);
        await _host.StartTurn(chat.Id, "One").Completion.WaitAsync(Token);
        await _host.FlushCheckpointsAsync();
        Assert.Empty(await service.ListAsync(Token));
        await service.SetOptionsAsync(new(true, DebounceSeconds: 0), Token);
        await _host.StartTurn(chat.Id, "Two").Completion.WaitAsync(Token);
        await _host.FlushCheckpointsAsync();
        Assert.Null(_host.CheckpointError(chat.AgentId));
        var saved = Assert.Single(await service.TimelineAsync(cancellationToken: Token));
        Assert.Equal(chat.Id, saved.Conversation!.ChatId);
        Assert.Equal(_host.Store.History(chat.Id).Last().Id, saved.Conversation.MessageId);
        await _host.StartTurn(chat.Id, "Three").Completion.WaitAsync(Token);
        await _host.FlushCheckpointsAsync();
        var latest = await service.TimelineAsync(cancellationToken: Token);
        Assert.Equal(2, latest.Count);
        Assert.Equal(saved.Id, latest[0].ParentId);
        Assert.NotEqual(saved.Conversation, latest[0].Conversation);
        await _host.Workspace(chat.AgentId).WriteTextAsync("later.md", "Still here", Token);
        await using var reloaded = new PawHost(_root.FullName, _loop);
        var branch = await reloaded.ReopenCheckpointAsync(chat.AgentId, saved.Id[..12], token: Token);
        Assert.Equal(chat.Id, branch.ParentChatId);
        Assert.Equal("codex", branch.ProviderId);
        Assert.Equal(4, reloaded.Store.History(branch.Id).Count);
        Assert.Equal(6, reloaded.Store.History(chat.Id).Count);
        Assert.Equal("Still here", await reloaded.Workspace(chat.AgentId).ReadTextAsync("later.md", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reloaded.ReopenCheckpointAsync(chat.AgentId, saved.Id, "foreign", Token));
        reloaded.Store.DeleteChat(chat.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reloaded.ReopenCheckpointAsync(chat.AgentId, saved.Id, token: Token));
    }

    [Fact]
    public async Task CheckpointCommandsRequireFreshConsentAndDoNotWriteAnAdditionalModelTurn()
    {
        var chat = _host.CreateChat("default", providerId: "codex");
        await _host.StartTurn(chat.Id, "Hi").Completion.WaitAsync(Token);
        Task<string?> Command(string value) => _host.ChatCommandAsync(chat, "/checkpoint " + value, Token);
        Assert.Contains("on", await Command("auto on"));
        Assert.Contains("Saved", await Command("snapshot First version"));
        Assert.Contains("First version", await Command("timeline --limit=1"));
        var preview = await Command("restore #1");
        Assert.Contains("new chat", preview);
        Assert.Single(_host.Store.Chats("default"));
        Assert.Contains("Reopened", await Command("restore First version --confirm"));
        Assert.Equal(2, _host.Store.Chats("default").Count);
        var cleanup = await Command("reset");
        Assert.Contains("Remove 1", cleanup);
        var confirm = cleanup!.Split(' ')[^1];
        await Command("snapshot Second version");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Command("reset --confirm " + confirm));
        var service = _host.Checkpoints("default");
        Assert.Equal(2, (await service.ListAsync(Token)).Count);
        var fresh = await Command("reset");
        Assert.Contains("Removed 2", await Command("reset --confirm " + fresh!.Split(' ')[^1]));
        Assert.False((await service.GetOptionsAsync(Token)).Automatic);
        Assert.Empty(await service.ListAsync(Token));
        Assert.Equal(2, _host.Store.History(chat.Id).Count);
    }

    [Fact]
    public async Task BrowserToolsAndSemanticMemoryAreOptInAndRemainApprovalGated()
    {
        var chat = _host.CreateChat("default");
        var plain = _host.Memory("default");
        Assert.False(plain.EmbeddingsEnabled);
        _host.SaveEmbeddings("default", new(Media.EmbeddingBackend.Ollama, "http://localhost:11434", "test", 768));
        Assert.True(_host.Memory("default").EmbeddingsEnabled);
        Assert.Same(_host.Memory("default"), _host.Memory("default"));
        Assert.Throws<ArgumentException>(() => _host.SaveEmbeddings("default",
            new(Media.EmbeddingBackend.Ollama, "http://localhost:11434", "test", 9000)));
        _host.Browser.Enable("default", new(AllowedOrigins: ["https://example.org"]));
        var run = _host.Runtime.Start(chat.Id, "first");
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Contains(_loop.Tools, t => t.Name == "browser" && t.RequiresApproval);
        Assert.Contains(_loop.Tools, t => t.Name == "memory_search" && t.RequiresApproval);
        await _host.Browser.DisableAsync("default");
        _host.SaveEmbeddings("default", null);
        await _host.Runtime.Start(chat.Id, "second").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "browser");
        Assert.Contains(_loop.Tools, t => t.Name == "memory_search" && !t.RequiresApproval);
    }

    [Fact]
    public async Task PerRunAllowlistCanOnlyReduceWorkspaceAndExtensionAccess()
    {
        var chat = _host.CreateChat("default");
        _host.Browser.Enable("default", new(AllowedOrigins: ["https://example.org"]));
        string[] allowed = ["memory_search", "execute_shell_command"];
        var run = _host.Runtime.Start(chat.Id, "limited", options: new(AllowedTools: allowed));
        allowed[0] = "browser";
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Equal("memory_search", Assert.Single(_loop.Tools).Name);
        await _host.Runtime.Start(chat.Id, "none", options: new(AllowedTools: [])).Completion.WaitAsync(Token);
        Assert.Empty(_loop.Tools);
        await _host.Runtime.Start(chat.Id, "only recall", options: new(AllowedTools: ["recall_history"])).Completion.WaitAsync(Token);
        Assert.Equal("recall_history", Assert.Single(_loop.Tools).Name);
    }

    [Fact]
    public void VoiceRequiresAnExplicitSingleBackendAndNeverStoresAnApiKey()
    {
        Assert.Null(_host.Voice("default"));
        Assert.Throws<ArgumentException>(() => _host.SaveVoice("default", new()));
        VoiceProfile profile = new(Remote: new("https://example.org/v1", "whisper", "SPEECH_KEY", "pl"));
        _host.SaveVoice("default", profile);
        Assert.Equal(profile, _host.Voice("default"));
        _host.SaveVoice("default", null);
        Assert.Null(_host.Voice("default"));
    }

    [Fact]
    public async Task MailToolsRequireInteractiveOptInAndDoNotLeakToOtherAgents()
    {
        var caller = _host.CreateChat("default");
        Assert.Null(_host.Mail("default"));
        Assert.Throws<ArgumentException>(() => _host.SaveMail("default", new("bad@example.com", "MAIL_KEY")));
        MailAccount account = new("test@gmail.com", "PAW_TEST_MAIL_KEY");
        _host.SaveMail("default", account);
        Assert.Equal(account, _host.Mail("default"));
        var session = _host.OpenMailbox("default");
        session.Access.SetRule("*@example.org", true);
        Assert.Single(_host.OpenMailbox("default").Access.Rules);
        await _host.Runtime.Start(caller.Id, "first").Completion.WaitAsync(Token);
        var original = _loop.Tools.Select(tool => tool.Name).ToHashSet();
        _host.SaveMail("default", account with { EnableTools = true });
        await _host.Runtime.Start(caller.Id, "second").Completion.WaitAsync(Token);
        var added = _loop.Tools.Where(tool => !original.Contains(tool.Name)).ToArray();
        Assert.Equal(20, added.Length);
        Assert.All(added, tool => Assert.True(tool.RequiresApproval));
        Assert.Contains(added, tool => tool.Name == "send_message");
        Assert.Contains(added, tool => tool.Name == "get_message");
        await _host.Runtime.Start(caller.Id, "cron", options: new(Interactive: false)).Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, tool => tool.Name == "get_message");
        _host.SaveAgent(new("editor", "Editor", "", "codex"), true);
        _host.SaveMail("editor", account);
        Assert.Empty(_host.OpenMailbox("editor").Access.Rules);
        _host.SaveMail("default", null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.PollAsync(Token));
        Assert.Throws<InvalidOperationException>(() => _host.OpenMailbox("default"));
    }

    [Fact]
    public void ReplayingADeliveryAfterRestartKeepsOneEventPerAgentAndAccount()
    {
        var inbox = _host.Inbox;
        var item = new QwenPaw.Inbox.InboxMessage("default", "mail", "a@gmail.com:42:1", "mail_received",
            "success", "Subject", "Preview");
        var first = inbox.PublishOnce(item);
        using var other = new QwenPaw.Inbox.InboxStore(_root.FullName);
        Assert.Equal(first.Id, other.PublishOnce(item).Id);
        Assert.NotEqual(first.Id, other.PublishOnce(item with { AgentId = "editor" }).Id);
        Assert.NotEqual(first.Id, other.PublishOnce(item with { SourceId = "b@gmail.com:42:1" }).Id);
        Assert.Equal(2, inbox.Query("default").Total);
        Assert.Single(inbox.Query("editor").Events);
    }

    [Fact]
    public async Task WorkspacePolicySurvivesReopeningAndInvalidatesCachedMemoryAndTools()
    {
        var old = _host.Memory("default");
        var files = _host.Workspace("default");
        await files.WriteTextAsync("private.md", "kept", Token);
        await using var other = new PawHost(_root.FullName, _loop);
        other.SaveSecurity("default", new(WorkspaceIsolation.Required, ["private.md"], ["write_file"],
            [new("keep", "memory_search", "query", "^restricted")]));
        var policy = _host.Security("default");
        Assert.Equal(WorkspaceIsolation.Required, policy.Isolation);
        Assert.Equal("private.md", Assert.Single(policy.ProtectedPaths!));
        Assert.NotSame(files, _host.Workspace("default"));
        Assert.DoesNotContain(_host.Workspace("default").ListFiles(), f => f.Path == "private.md");
        var memory = _host.Memory("default");
        Assert.NotSame(old, memory);
        Assert.DoesNotContain(memory.Tools, tool => tool.Name == "write_file");
        var rejected = await memory.ExecuteAsync(new("probe", "memory_search", """{"query":"restricted note"}"""), Token);
        Assert.True(rejected.IsError);
        Assert.Contains("keep", rejected.Text);
        Assert.DoesNotContain("restricted note", rejected.Text);
        Assert.Throws<ArgumentException>(() => _host.SaveSecurity("default", new(ProtectedPaths: ["../elsewhere"])));
        Assert.Equal(WorkspaceIsolation.Required, _host.Security("default").Isolation);
        _host.SaveSecurity("default", new());
        Assert.Equal("kept", await _host.Workspace("default").ReadTextAsync("private.md", Token));
    }

    [Fact]
    public async Task WorkspaceReviewRejectsBlockedWritesBeforeAskingAndPreventsLivePolicyChanges()
    {
        _host.SaveSecurity("default", new(DenyRules: [new("protected", "write_file", "file_path", "^exports/")]));
        var chat = _host.CreateChat("default");
        _loop.Call = new("write", "write_file", """{"file_path":"exports/item.md","content":"example"}""");
        var run = _host.Runtime.Start(chat.Id, "first");
        await foreach (var frame in run.WatchAsync(Token)) Assert.Null(frame.Approval);
        Assert.True(_loop.Result!.IsError);
        Assert.Contains("protected", _loop.Result.Text);
        _loop.Call = new("write-two", "write_file", """{"file_path":"other.md","content":"example"}""");
        var second = _host.Runtime.Start(chat.Id, "second");
        bool approved = false;
        await foreach (var frame in second.WatchAsync(Token))
        {
            if (frame.Approval is not { } prompt || approved) continue;
            Assert.Throws<InvalidOperationException>(() => _host.SaveSecurity("default", new()));
            approved = _host.Tasks.Decide(prompt, true);
        }
        Assert.True(approved);
        Assert.Equal("example", await _host.Workspace("default").ReadTextAsync("other.md", Token));
    }

    [Fact]
    public async Task TeamBindingsAreOptInAndDoNotEscapeALimitedWorker()
    {
        var caller = _host.CreateChat("default");
        var team = _host.Teams;
        await _host.Runtime.Start(caller.Id, "first").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "spawn_subagent");
        _host.SetTeamTools("default", true);
        await _host.Runtime.Start(caller.Id, "second").Completion.WaitAsync(Token);
        Assert.Contains(_loop.Tools, t => t.Name == "spawn_subagent" && t.RequiresApproval);
        Assert.Contains(_loop.Tools, t => t.Name == "chat_with_agent" && t.RequiresApproval);
        await _host.Runtime.Start(caller.Id, "limited", options: new(AllowDelegation: false)).Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "spawn_subagent");
        var worker = await team.RunSubagentAsync(caller.Id, new("Count tokens", AllowedTools: ["get_token_usage"]), Token);
        Assert.Equal("answer", worker.Text);
        Assert.Equal("get_token_usage", Assert.Single(_loop.Tools).Name);
        Assert.Single(team.List(caller.Id).Tasks);
        var other = _host.CreateChat("default");
        Assert.Empty(team.List(other.Id).Tasks);
    }

    [Fact]
    public async Task CreatorToolsAreScopedToOneProjectAndOneChat()
    {
        var first = _host.CreateChat("default");
        var other = _host.CreateChat("default");
        var creator = _host.Creator("default");
        var project = await creator.CreateAsync("Demo", "Test the review workflow", cancellationToken: Token);
        await _host.LinkCreatorAsync(first.Id, project.Id, Token);
        Assert.Equal(project.Id, _host.CreatorProject(first));
        Assert.Null(_host.CreatorProject(other));
        await _host.Runtime.Start(first.Id, "review the project").Completion.WaitAsync(Token);
        var tools = _loop.Tools.Where(t => t.Name.StartsWith("creator_", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, tools.Length);
        Assert.All(tools, tool =>
        {
            Assert.True(tool.RequiresApproval);
            Assert.Contains(project.Id, tool.Schema);
        });
        await _host.Runtime.Start(other.Id, "separate chat").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name.StartsWith("creator_", StringComparison.Ordinal));
        await _host.LinkCreatorAsync(first.Id, null, Token);
        await _host.Runtime.Start(first.Id, "unlinked").Completion.WaitAsync(Token);
        Assert.DoesNotContain(_loop.Tools, t => t.Name.StartsWith("creator_", StringComparison.Ordinal));
        _host.SaveAgent(new("editor", "Editor", "", "codex"), true);
        Assert.Empty(await _host.Creator("editor").ListAsync(Token));
    }

    [Fact]
    public async Task SelectDifferentAgentsAndProtectTheirWorkspaces()
    {
        _host.SaveAgent(new("research", "Research", "Be brief", "codex"), true);
        _host.SelectAgent("research");
        Assert.Equal("research", _host.CurrentAgent.Id);
        Assert.Throws<ArgumentException>(() => _host.SaveAgent(new("../private", "Bad", "", "codex"), true));
        Assert.Throws<InvalidOperationException>(() => _host.SaveAgent(new("Research", "Duplicate", "", "codex"), true));
        var one = _host.Workspace("default");
        var two = _host.Workspace("research");
        Assert.NotEqual(one.Root, two.Root);
        await one.WriteTextAsync("private.md", "one", Token);
        Assert.DoesNotContain(two.ListFiles(), f => f.Name == "private.md");
        Assert.Contains(two.ListFiles(), f => f.Name == "AGENTS.md");
        Assert.NotEmpty(two.ListSkills());
    }

    [Fact]
    public async Task HeartbeatReadsTheEditedFileAtRunTimeAndItsOwnHistoryAfterRestart()
    {
        var files = _host.Workspace("default");
        var job = _host.SaveHeartbeat("default", new("90s", HeartbeatTarget.Inbox), true);
        Assert.Empty(_host.Jobs("default"));
        Assert.Equal(90, job.Schedule.RepeatEverySeconds);
        await _host.Scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(JobStatus.Skipped, Assert.Single(_host.Scheduler.GetHistory(job.Id)).Status);
        Assert.False(_loop.Started.Task.IsCompleted);
        await files.WriteTextAsync("HEARTBEAT.md", "Report on my pending checklist", Token);
        await _host.Scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(JobStatus.Success, _host.Scheduler.GetHistory(job.Id)[0].Status);
        var item = Assert.Single(_host.Inbox.Query("default").Events);
        Assert.Equal(("heartbeat", "heartbeat_result", "answer"), (item.SourceType, item.EventType, item.Body));
        Assert.NotNull(_host.Inbox.GetTrace("default", item.RunId!));
        Assert.Equal("Report on my pending checklist", _loop.Input[^1].Text);
        var next = _host.Heartbeat("default")!.NextRunAt;
        await _host.DisposeAsync();
        await using var reopened = new PawHost(_root.FullName, _loop);
        Assert.Equal(next, reopened.Heartbeat("default")!.NextRunAt);
        var update = reopened.SaveHeartbeat("default", new("90s"), true);
        Assert.Equal(next, reopened.Heartbeat("default")!.NextRunAt);
        await reopened.Workspace("default").WriteTextAsync("HEARTBEAT.md", "Run the second check", Token);
        await reopened.Scheduler.RunNowAsync(update.Id, Token);
        Assert.Equal("Run the second check", _loop.Input[^1].Text);
        Assert.Single(reopened.Inbox.Query("default").Events);
        Assert.Equal("heartbeat", Assert.Single(reopened.Store.Chats("default")).Source);
    }

    [Fact]
    public async Task LastHeartbeatUsesASuccessfulChannelAndWithholdsTheLocalChecklistHistory()
    {
        var files = _host.Workspace("default");
        await files.WriteTextAsync("HEARTBEAT.md", "private local reminder", Token);
        var job = _host.SaveHeartbeat("default", new(), false);
        await _host.Scheduler.RunNowAsync(job.Id, Token);
        using var channel = new FakeChannel();
        var bridge = new ChannelBridge(_host, "default", channel);
        await bridge.HandleAsync(new("telegram", "evt1", "sender", "session", new("room", "thread"), "hello", true), Token);
        Assert.Single(channel.Sent);
        await files.WriteTextAsync("HEARTBEAT.md", "Check public status", Token);
        _host.SaveHeartbeat("default", new(Target: HeartbeatTarget.Last), true);
        await _host.Scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(2, channel.Sent.Count);
        Assert.Equal(channel.Sent[0], channel.Sent[1]);
        Assert.DoesNotContain(_loop.Input, m => m.Text.Contains("private local reminder", StringComparison.Ordinal));
        Assert.Empty(_loop.Tools);
        Assert.Equal("Check public status", Assert.Single(_loop.Input, m => m.IsRequest).Text);
    }

    [Fact]
    public async Task ScheduledJobsAreDurableIsolatedAndRunWithoutInteractiveExtensions()
    {
        var job = _host.SaveJob(new("default", "Briefing", "Write the briefing"),
            JobSchedule.Once(DateTimeOffset.UtcNow.AddDays(1)));
        _host.Store.SetSetting("scheduling-tools:default", "1");
        await _host.Scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(JobStatus.Success, Assert.Single(_host.Scheduler.GetHistory(job.Id)).Status);
        var chat = Assert.Single(_host.Store.Chats("default"));
        Assert.Equal("cron", chat.Source);
        var item = Assert.Single(_host.Inbox.Query("default").Events);
        Assert.Equal("answer", item.Body);
        Assert.NotNull(_host.Inbox.GetTrace("default", item.RunId!));
        Assert.DoesNotContain(_loop.Tools, t => t.Name == "schedule_task");
        _host.Scheduler.Pause(job.Id);
        await _host.DisposeAsync();
        await using var reopened = new PawHost(_root.FullName, _loop);
        Assert.False(Assert.Single(reopened.Jobs("default")).Job.Enabled);
        await reopened.Scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(2, reopened.Store.UserMessageCount(chat.Id));
        Assert.Single(reopened.Store.Chats("default"));
    }

    [Fact]
    public void EveryChannelAdvertisesItsCredentialsAndValidatesConfigurationWithoutAConnection()
    {
        Assert.Equal(18, ChannelConfig.Platforms.Select(p => p.Id).Distinct().Count());
        foreach (var (id, _, credentials) in ChannelConfig.Platforms)
        {
            Assert.NotEmpty(credentials);
            var config = new ChannelConfig(id, ["sender"], ["conversation"],
                Server: id is "matrix" or "mattermost" or "voice" ? "https://example.org" : id == "mqtt" ? "mqtts://example.org" : null,
                BotId: id switch { "matrix" => "@bot:example.org", "onebot" => "1234", _ => null },
                UseLark: id == "feishu", SubscribeTopic: id == "mqtt" ? "devices/+/in" : null,
                PublishTopic: id == "mqtt" ? "devices/{client_id}/out" : null,
                MessageDatabase: id == "imessage" ? Path.Combine(_root.FullName, "chat.db") : null,
                MessageSender: id == "imessage" ? Path.Combine(_root.FullName, "imsg") : null);
            _host.SaveChannel("default", config);
            var copy = _host.Channel("default", id);
            Assert.Equal(config.UseLark, copy.UseLark);
            Assert.Equal(config.Senders, copy.Senders);
            Assert.Equal(config.Conversations, copy.Conversations);
            Assert.Throws<ArgumentException>(() => (copy with { Senders = [] }).Open());
            if (id != "feishu") Assert.Throws<ArgumentException>(() => (copy with { UseLark = true }).Validate());
        }
    }

    [Fact]
    public void MqttOptionsRequireAPrivateCredentialFreeUriAndUnambiguousReplyRouting()
    {
        var config = new ChannelConfig("mqtt", ["unit-01"], ["unit-01"], Server: "mqtts://broker.example.org",
            SubscribeTopic: "devices/+/in", PublishTopic: "devices/{client_id}/out", AccountLabel: "studio");
        _host.SaveChannel("default", config);
        var restored = _host.Channel("default", "mqtt");
        Assert.Equal("studio", restored.AccountLabel);
        Assert.Equal(config.SubscribeTopic, restored.SubscribeTopic);
        Assert.Equal(config.PublishTopic, restored.PublishTopic);
        using var unconnected = restored.Open();
        Assert.Equal("mqtt", unconnected.Name);
        Assert.Throws<ArgumentException>(() => (config with { Server = "mqtt://broker.example.org" }).Validate());
        Assert.Throws<ArgumentException>(() => (config with { Server = "mqtts://owner:password@broker.example.org" }).Validate());
        Assert.Throws<ArgumentException>(() => (config with { PublishTopic = "devices/+/out" }).Validate());
        Assert.Throws<ArgumentException>(() => (config with { Name = "wechat" }).Validate());
    }

    [Fact]
    public async Task ReusedIdsFromDifferentChannelServersDoNotMixHistoryOrDeliveries()
    {
        using var channel = new FakeChannel();
        var incoming = new IncomingMessage("telegram", "event", "user", "room", new("room"), "question", false);
        foreach (var scope in new[] { "account-a", "account-b" })
        {
            var bridge = new ChannelBridge(_host, "default", channel, scope);
            await bridge.HandleAsync(incoming, Token);
            await bridge.HandleAsync(incoming, Token);
        }
        Assert.Equal(2, channel.Sent.Count);
        Assert.Equal(2, _host.Store.Chats("default").Count);
        Assert.Single(_loop.Input, m => m.IsRequest);
    }

    [Theory]
    [InlineData("matrix", "https://matrix.example.org", "@bot:example.org")]
    [InlineData("mattermost", "https://example.org/chat/", null)]
    [InlineData("discord", null, null)]
    [InlineData("onebot", null, "98765")]
    public void CanSaveChannelConfigurationWithoutStartingAListener(string name, string? server, string? bot)
    {
        ChannelConfig config = new(name, ["sender"], ["room"], Server: server, BotId: bot);
        _host.SaveChannel("default", config);
        var value = _host.Channel("default", name);
        Assert.Equal(server, value.Server);
        Assert.Equal(bot, value.BotId);
        Assert.Equal(config.Senders, value.Senders);
        Assert.Null(_host.ListeningAgent(name));
        Assert.Throws<ArgumentException>(() => _host.SaveChannel("default", config with { Server = "https://secret@invalid/" }));
        Assert.Throws<ArgumentException>(() => (config with { Senders = [] }).Open());
    }

    [Fact]
    public async Task ChannelRepliesAreScopedDeduplicatedAndHaveNoWorkspaceOrTools()
    {
        using var channel = new FakeChannel();
        var bridge = new ChannelBridge(_host, "default", channel);
        var incoming = new IncomingMessage("telegram", "evt1", "sender", "session", new("room", "thread"), "hello", true);
        await bridge.HandleAsync(incoming, Token);
        await bridge.HandleAsync(incoming, Token);
        Assert.Empty(_loop.Tools);
        Assert.DoesNotContain(_loop.Input, m => m.Text.Contains("AGENTS.md", StringComparison.Ordinal));
        Assert.Equal((incoming.Target, "answer"), Assert.Single(channel.Sent));
        await bridge.HandleAsync(incoming with { EventId = "evt2", SenderId = "other" }, Token);
        Assert.Equal(2, _host.Store.Chats("default").Count);
        Assert.Single(_loop.Input, m => m.Role == Role.User);
    }

    [Fact]
    public void VoiceAndConnectorEndpointsValidateBeforeCreatingAListener()
    {
        var twilio = new ChannelConfig("voice", ["+12025550120"], ["+12025550121"], Server: "https://example.org/calls");
        twilio.Validate();
        foreach (var endpoint in new[] { null, "http://example.org", "https://127.0.0.1", "https://secret@example.org",
            "https://example.org?token=no", "https://example.org/#fragment" })
            Assert.Throws<ArgumentException>(() => (twilio with { Server = endpoint }).Validate());
        var azure = new ChannelConfig("azure_bot", ["user"], ["msteams:example"], TenantId: "example.org");
        azure.Validate();
        Assert.Throws<ArgumentException>(() => (azure with { TenantId = "bad/url" }).Validate());
        Assert.Throws<ArgumentException>(() => (twilio with { TenantId = "example.org" }).Validate());
        Assert.Throws<ArgumentException>(() => (azure with { Port = 0 }).Validate());
        Assert.Throws<ArgumentException>(() => (azure with { Port = 65536 }).Validate());
        Assert.Equal(3978, _host.Channel("default", "azure_bot").Port);
        Assert.Equal(8080, _host.Channel("default", "voice").Port);
        Assert.Equal(5061, _host.Channel("default", "sip").Port);
        Assert.Throws<ArgumentException>(() => new ChannelConfig("imessage", [], [],
            MessageDatabase: "chat.db", MessageSender: "imsg").Validate());
        string command = Path.Combine(_root.FullName, "imsg");
        Assert.Throws<ArgumentException>(() => (twilio with { MessageSender = command }).Validate());
        var speech = new ChannelSpeech(command, Speech.SpeechBackend.EspeakNg);
        Assert.Throws<ArgumentException>(() => (twilio with { Speech = speech }).Validate());
        var sip = new ChannelConfig("sip", ["sip:alice@example.org"], ["sip:paw@example.org"], Speech: speech);
        Assert.Throws<InvalidOperationException>(() => _host.SaveChannel("default", sip));
        Assert.Null(_host.Channel("default", "sip").Speech);
        Assert.Throws<InvalidOperationException>(() => sip.Open());
    }

    [Theory]
    [InlineData("sip")]
    [InlineData("voice")]
    public async Task VoiceCallsHaveIndependentOrderedStreamsAndKeepReplyHandlesPrivate(string platform)
    {
        using var channel = new VoiceChannel(platform);
        var bridge = new ChannelBridge(_host, "default", channel);
        var first = new IncomingMessage(platform, "id", "from", "first", new("line", "a"), "hello", false);
        var run = bridge.HandleAsync(first, Token);
        await channel.Started.Task.WaitAsync(Token);
        try
        {
            using var queued = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var pending = bridge.HandleAsync(first with { EventId = "later" }, queued.Token);
            Assert.False(pending.IsCompleted);
            await bridge.HandleAsync(first with { SessionId = "second", Target = new("line", "b") }, Token)
                .WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.Equal(2, _host.Store.Chats("default").Count);
            Assert.False(pending.IsCompleted);
            await queued.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Empty(_loop.Tools);
        }
        finally { channel.Finish.TrySetResult(); }
        await run;
        await bridge.HandleAsync(first, Token);
        Assert.Equal(2, channel.Sent);
        Assert.All(_host.Store.Chats("default"), c => Assert.Equal(1, _host.Store.UserMessageCount(c.Id)));
    }

    [Fact]
    public async Task CheckpointCannotRaceAnActiveAgent()
    {
        var files = _host.Workspace("default");
        await files.WriteTextAsync("report.md", "original", Token);
        var service = _host.Checkpoints("default");
        var checkpoint = await service.SnapshotAsync("Before edit", Token);
        await files.WriteTextAsync("report.md", "revised", Token);
        var changes = await service.DiffAsync(checkpoint.Id, cancellationToken: Token);
        Assert.Equal("report.md", Assert.Single(changes).Path);
        _loop.Pause = true;
        var chat = _host.CreateChat("default");
        var run = _host.Runtime.Start(chat.Id, "hold");
        await _loop.Started.Task.WaitAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreAsync(checkpoint.Id, changes, Token));
        Assert.True(_host.Runtime.Stop(chat.Id, run.Snapshot.Info.Id));
        await run.Completion.WaitAsync(Token);
        var recovery = await service.RestoreAsync(checkpoint.Id, changes, Token);
        Assert.True(recovery.IsPreRestore);
        Assert.Equal("original", await files.ReadTextAsync("report.md", Token));
    }

    [Fact]
    public async Task AStoredConnectorCannotStartAutomatically()
    {
        var connector = new Connector("echo", Path.Combine(_root.FullName, "does-not-exist"));
        _host.SaveConnector("default", connector);
        Assert.Single(_host.Connectors("default"));
        var run = _host.Runtime.Start(_host.CreateChat("default").Id, "hello");
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.False(_host.IsConnected("default", "echo"));
        Assert.DoesNotContain(_loop.Tools, t => t.Name.StartsWith("mcp__", StringComparison.Ordinal));
        await _host.RemoveConnectorAsync("default", "echo");
        Assert.Empty(_host.Connectors("default"));
    }

    [Fact]
    public async Task AutomaticMemoryIsOptInAndRunsAfterFiveUserTurns()
    {
        var chat = _host.CreateChat("default");
        for (int i = 0; i < 5; i++)
            await _host.Runtime.Start(chat.Id, "My preference is number " + i).Completion.WaitAsync(Token);
        Assert.Empty(_host.Workspace("default").ListFiles("memory"));
        _host.Store.SetSetting("memory-auto:default", "1");
        var run = _host.Runtime.Start(chat.Id, "I prefer short reports every Tuesday.");
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Null(_host.Store.Setting("memory-error:default"));
        Assert.NotEmpty(_host.Workspace("default").ListFiles("memory"));
    }

    [Theory]
    [InlineData("https://user:password@example.org", null)]
    [InlineData("https://example.org?token=redacted", null)]
    [InlineData("http://insecure.example", "MY_KEY")]
    [InlineData("https://example.org", "not-an-env-name")]
    public void RejectsCredentialBearingConfiguration(string url, string? key)
    {
        Assert.Throws<ArgumentException>(() => _host.SaveProvider(new("demo", "Demo", ProviderKind.OpenAI, url, "model", key)));
        Assert.DoesNotContain(_host.Store.Providers(), p => p.Id == "demo");
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _root.Delete(true);
    }

    private sealed class ReplyLoop : IAgentLoop
    {
        public IReadOnlyList<ToolDefinition> Tools { get; private set; } = [];
        public IReadOnlyList<ChatMessage> Input { get; private set; } = [];
        public ProviderProfile? Primary { get; private set; }
        public ProviderProfile? Fallback { get; private set; }
        public bool Pause { get; set; }
        public ToolCall? Call { get; set; }
        public ToolCall? FollowUp { get; set; }
        public ChatMessage? Result { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Tools = request.Tools;
            Primary = request.Provider;
            Fallback = request.Fallback;
            Input = request.RefreshContext != null
                ? await request.RefreshContext(false, cancellationToken) : request.History;
            Started.TrySetResult();
            if (Pause) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (Call != null)
            {
                yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [Call]));
                Result = await execute(Call, cancellationToken);
                yield return new(TurnEventKind.Message, Message: Result);
                if (FollowUp != null)
                {
                    yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [FollowUp]));
                    Result = await execute(FollowUp, cancellationToken);
                    yield return new(TurnEventKind.Message, Message: Result);
                }
            }
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "answer\n⟦ a headline ⟧"));
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>([provider.Model]);
    }

    private sealed class VoiceChannel(string name) : ITextChannel
    {
        public string Name => name;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Sent;
        public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) => Task.CompletedTask;
        public async Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Sent);
            Assert.Equal("answer", text);
            if (target.ThreadId == "a")
            {
                Started.TrySetResult();
                await Finish.Task.WaitAsync(cancellationToken);
            }
            return ["ok"];
        }
        public void Dispose() => Finish.TrySetCanceled();
    }

    private sealed class FakeChannel : ITextChannel
    {
        public string Name => "telegram";
        public List<(ChannelTarget, string)> Sent { get; } = [];
        public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text, CancellationToken cancellationToken)
        {
            Sent.Add((target, text));
            return Task.FromResult<IReadOnlyList<string>>(["123"]);
        }
        public void Dispose() { }
    }
}
