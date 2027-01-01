using QwenPaw.Core;

namespace QwenPaw.Tui.Tests;

public sealed class CodingModeTests
{
    private static void AssertProjectTools(TurnRequest request)
    {
        var tools = request.Tools.Where(t => t.Name != "recall_history").OrderBy(t => t.Name).ToArray();
        Assert.Equal(["project_create", "project_list", "project_read", "project_replace"], tools.Select(t => t.Name));
        Assert.All(tools, t => Assert.True(t.RequiresApproval));
    }

    [Fact]
    public async Task DirectoryIsExplicitForOneLaunchAndNormalResumeGetsNoProjectAccess()
    {
        await using var app = new TuiFixture(coding: true);
        Assert.Contains("Coding Mode", app.Screen());
        Assert.Contains("files need approval", app.Screen(38, 10));
        Assert.EndsWith(Path.GetFileName(app.ProjectDirectory), app.Draw(38, 10).Rows[1].Text);
        Assert.Contains(app.ProjectDirectory, app.Screen(180));
        await app.Send("/project");
        Assert.Contains(app.ProjectDirectory, app.Session.Info);
        Assert.Empty(app.Host.Store.Chats("default"));
        await app.Send("plan a small change");
        await app.Idle();

        var chat = app.Session.Chat!;
        var request = Assert.Single(app.Requests);
        AssertProjectTools(request);
        Assert.DoesNotContain(request.History, m => m.Text.Contains(app.ProjectDirectory, StringComparison.Ordinal));
        var settings = Path.Combine(app.Host.Workspace("default").Root, ".qwenpaw", "projects.json");
        Assert.False(File.Exists(settings));
        await app.Send("/history");
        await app.Idle();
        Assert.Contains("plan a small change", app.Session.Info);
        await app.Send("/context");
        await app.Idle();
        Assert.Equal(await app.Host.ChatCommandAsync(chat, "/context", TestContext.Current.CancellationToken),
            app.Session.Info);
        await app.Send("/clear");
        Assert.Null(app.Session.Chat);
        await app.Send("/resume " + chat.Id);
        Assert.Equal(chat.Id, app.Session.Chat!.Id);
        Assert.Equal(app.ProjectDirectory, app.Session.ProjectDirectory);
        Assert.Single(app.Prompts);

        await using var ordinary = new TerminalSession(app.Host, chatId: chat.Id);
        Assert.Null(ordinary.ProjectDirectory);
        ordinary.Editor.Set("ordinary conversation");
        await ordinary.KeyAsync(new('\r', ConsoleKey.Enter, false, false, false));
        await app.Wait(() => { ordinary.Tick(); return !ordinary.Busy; });
        Assert.Equal("ordinary conversation", app.Prompts.Last());
        Assert.DoesNotContain(app.Requests.Last().Tools, t => t.Name.StartsWith("project_", StringComparison.Ordinal));
        Assert.False(File.Exists(settings));
    }

    [Fact]
    public async Task SavedAgentAndChatSelectionsCannotGrantAccessOrRedirectAnExplicitLaunch()
    {
        await using var app = new TuiFixture();
        var chat = app.Host.CreateChat("default");
        var workspace = app.Host.Workspace("default").Root;
        var selection = new QwenPaw.Coding.ProjectSelection(workspace);
        var other = Directory.CreateDirectory(Path.Combine(app.ProjectDirectory, "other")).FullName;
        selection.Select(other);
        selection.Select(other, chatId: chat.Id);
        selection.SetEnabled(true);
        var settings = Path.Combine(workspace, ".qwenpaw", "projects.json");
        var token = TestContext.Current.CancellationToken;
        var before = await File.ReadAllBytesAsync(settings, token);
        await app.Send("/resume " + chat.Id);
        Assert.Null(app.Session.ProjectDirectory);
        await using (var explicitLaunch = new TerminalSession(app.Host, chatId: chat.Id, projectDirectory: app.ProjectDirectory))
        {
            Assert.Equal(app.ProjectDirectory, explicitLaunch.ProjectDirectory);
        }
        await using var ordinary = new TerminalSession(app.Host, chatId: chat.Id);
        Assert.Null(ordinary.ProjectDirectory);
        Assert.Equal(before, await File.ReadAllBytesAsync(settings, token));
    }

    [Fact]
    public async Task CompletionAndDispatchExcludeWorkflowsSkillsAndChangesToProjectScope()
    {
        await using var app = new TuiFixture(coding: true);
        app.Session.Editor.Set("/");
        var suggestions = app.Session.Suggestions.Select(c => c.Id).ToArray();
        Assert.Contains("/project", suggestions);
        Assert.Contains("/compact", suggestions);
        Assert.DoesNotContain("/skills", suggestions);
        Assert.DoesNotContain("/goal", suggestions);
        Assert.DoesNotContain("/mission", suggestions);
        Assert.DoesNotContain("/advisor", suggestions);
        await app.Send("/help");
        Assert.Contains("/project", app.Session.Info);
        Assert.DoesNotContain("/[skill]", app.Session.Info);

        foreach (var command in new[]
        {
            "/goal solve", "/mission solve", "/Advisor on", "/skills", "/[file_reader] test", "/autopilot go",
            "/proactive on", "/new", "/checkpoint", "/load_history sample", "/clear confirm", "/project other"
        })
        {
            await app.Send(command);
            Assert.Contains("Coding Mode", app.Session.Alert);
        }
        Assert.Equal(app.ProjectDirectory, app.Session.ProjectDirectory);
        Assert.Empty(app.Host.Store.Chats("default"));
        Assert.Empty(app.Requests);
        Assert.Empty(app.Session.Queue);
    }

    [Fact]
    public async Task QueuedAndRecalledSlashEscapesStayLiteralWithOnlyProjectTools()
    {
        await using var app = new TuiFixture(coding: true);
        await app.Send("hold");
        await app.Wait(() => app.Session.Snapshot?.Partial != null);
        await app.Send("//[file_reader] inspect");
        await app.Send("//advisor on");
        await app.Key(ConsoleKey.UpArrow);
        Assert.Equal("//advisor on", app.Session.Editor.Text);
        await app.Key(ConsoleKey.Enter, c: '\r');
        await app.Send("/goal solve");
        await app.Send("/clear");
        Assert.Equal(2, app.Session.Queue.Count);
        app.Continue.SetResult();
        await app.Idle();

        Assert.Equal(["hold", "/[file_reader] inspect", "/advisor on"], app.Prompts.ToArray());
        Assert.All(app.Requests, AssertProjectTools);
        Assert.Null(app.Host.ActiveAdvisor(app.Session.Chat));
        Assert.DoesNotContain(app.Session.History, row => row.Message.Role == Role.Tool);
    }

    [Fact]
    public async Task QueuedStartFailureCannotFallBackToAnOrdinaryTurn()
    {
        await using var app = new TuiFixture(coding: true);
        await app.Send("hold");
        await app.Wait(() => app.Session.Snapshot?.Partial != null);
        await app.Send("second");
        app.Host.Store.SaveAgent(app.Host.CurrentAgent with { ToolsEnabled = false });
        app.Continue.SetResult();
        await app.Wait(() => !app.Session.Busy);
        Assert.Contains("Queue paused", app.Session.Alert);
        Assert.Equal("second", Assert.Single(app.Session.Queue).Prompt);
        Assert.Equal("hold", Assert.Single(app.Prompts));

        app.Host.Store.SaveAgent(app.Host.CurrentAgent with { ToolsEnabled = true });
        await app.Send("/retry");
        await app.Idle();
        Assert.Equal(["hold", "second"], app.Prompts);
        Assert.All(app.Requests, AssertProjectTools);
    }

    [Fact]
    public async Task ResumeIncludesOnlyIdleLocalOwnerSessionsWithoutAdvisor()
    {
        await using var app = new TuiFixture(coding: true);
        var local = app.Host.CreateChat("default");
        var advisor = app.Host.CreateChat("default");
        app.Host.SaveAdvice("default", app.Host.Advice("default") with { Enabled = true });
        app.Host.AdvisorCommand(advisor, "on");
        var external = new[]
        {
            ChatSpec.Create("default", channel: "external"),
            ChatSpec.Create("default", userId: "visitor"),
            ChatSpec.Create("default", source: "task")
        };
        foreach (var chat in external) app.Host.Store.SaveChat(chat);
        var busy = app.Host.CreateChat("default");
        var live = app.Host.Runtime.Start(busy.Id, "hold");
        await app.Wait(() => live.Snapshot.Partial != null);

        await app.Send("/resume list");
        Assert.Equal(local.Id, Assert.Single(app.Session.Menu!.Items).Id);
        await app.Key(ConsoleKey.Enter);
        foreach (var chat in external.Append(busy).Append(advisor))
        {
            await app.Send("/resume " + chat.Id);
            Assert.Contains("idle local chat", app.Session.Alert);
            Assert.Equal(local.Id, app.Session.Chat!.Id);
        }
        Assert.Throws<InvalidOperationException>(() =>
            new TerminalSession(app.Host, chatId: advisor.Id, projectDirectory: app.ProjectDirectory));
        Assert.False(live.Completion.IsCompleted);
        app.Continue.SetResult();
        await live.Completion.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AttachmentRequiresExplicitWorkspacePathAndCannotReadFromTheProject()
    {
        await using var app = new TuiFixture(coding: true);
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(app.ProjectDirectory, "review.md"), "project data", token);
        await app.Send("/attach review.md");
        Assert.NotNull(app.Session.Alert);
        Assert.Empty(app.Session.Files);
        await app.Host.Workspace("default").WriteTextAsync("review.md", "workspace document", token);
        await app.Send("/attach review.md");
        Assert.Single(app.Session.Files);
        Assert.Empty(app.Requests);
        await app.Send("review this attachment");
        await app.Idle();

        var user = Assert.Single(app.Session.History, row => row.Message.Role == Role.User);
        var file = Assert.Single(user.Message.Attachments!);
        Assert.Equal("workspace document", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(file.DataBase64)));
        AssertProjectTools(Assert.Single(app.Requests));
    }
}
