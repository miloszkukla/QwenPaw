using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Tui.Tests;

public sealed class ProjectApprovalTests
{
    private static async Task<ToolApproval> NextApproval(TuiFixture app, string? previous = null)
    {
        await app.Wait(() => !app.Session.Busy || app.Session.Approval is { } current && current.Id != previous);
        var request = Assert.IsType<ToolApproval>(app.Session.Approval);
        Assert.True(request.LocalOnly);
        Assert.Empty(app.Host.Inbox.Pending("default"));
        return request;
    }

    [Fact]
    public async Task EveryFileOperationRequiresANewCompleteReviewBoundToTheDirectory()
    {
        await using var app = new TuiFixture(coding: true);
        var token = TestContext.Current.CancellationToken;
        var file = Path.Combine(app.ProjectDirectory, "notes.md");
        var added = Path.Combine(app.ProjectDirectory, "next.md");
        await File.WriteAllTextAsync(file, "Before\n", token);

        app.Script.Enqueue(_ => new("list", "project_list", """{"path":""}"""));
        app.Script.Enqueue(_ => new("read", "project_read", """{"path":"notes.md"}"""));
        app.Script.Enqueue(read => new("edit", "project_replace", JsonSerializer.Serialize(new
        {
            path = "notes.md",
            snapshot = JsonElement.Parse(read!.Text).GetProperty("snapshot").GetString(),
            old_text = "Before",
            new_text = "After"
        })));
        app.Script.Enqueue(_ => new("add", "project_create", """{"path":"next.md","text":"Follow up"}"""));
        await app.Send("update notes");

        ToolApproval? prior = null;
        foreach (var name in new[] { "project_list", "project_read", "project_replace", "project_create" })
        {
            var current = await NextApproval(app, prior?.Id);
            Assert.Equal(name, current.Call.Name);
            Assert.Null(app.Session.Reviewed);
            if (prior != null) Assert.False(app.Host.Tasks.Decide(prior, true));
            await app.Key(ConsoleKey.Y, ctrl: true);
            Assert.Null(app.Session.Reviewed);
            var screen = app.Screen(260, 34);
            Assert.Contains("one operation only", screen);
            Assert.Contains(app.ProjectDirectory, screen);
            Assert.Contains(current.Id, screen);
            Assert.Contains(current.RunId, screen);
            Assert.Contains(current.ChatId, screen);
            Assert.Contains(current.Call.Arguments, screen);
            Assert.Contains("durable chat history", screen);
            Assert.Equal(current, app.Session.Reviewed);
            if (name == "project_replace") Assert.Equal("Before\n", await File.ReadAllTextAsync(file, token));
            Assert.False(File.Exists(added));
            await app.Key(ConsoleKey.Y, ctrl: true);
            prior = current;
        }

        await app.Idle();
        Assert.Equal("After\n", await File.ReadAllTextAsync(file, token));
        Assert.Equal("Follow up", await File.ReadAllTextAsync(added, token));
        var results = app.Session.History.Where(r => r.Message.Role == Role.Tool).ToArray();
        Assert.Equal(4, results.Length);
        Assert.All(results, row => Assert.False(row.Message.IsError));
        Assert.Empty(app.Host.Inbox.Pending("default"));
        Assert.DoesNotContain(app.Session.History, r => r.Message.Text.Contains(app.ProjectDirectory, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnotherTerminalCannotReviewOrApproveAnOwnersLocalRequest()
    {
        await using var app = new TuiFixture(coding: true);
        app.Script.Enqueue(_ => new("create", "project_create", """{"path":"next.md","text":"Follow up"}"""));
        await app.Send("add a note");
        var request = await NextApproval(app);
        await using var viewer = new TerminalSession(app.Host, chatId: request.ChatId);
        Assert.True(viewer.Busy);
        Assert.Null(viewer.Approval);
        Assert.Null(viewer.Snapshot!.Approval);
        var layout = new TerminalLayout();
        var rows = layout.Build(viewer, 120, 40).Rows;
        Assert.DoesNotContain(rows, r => r.Text.Contains("Ctrl+Y", StringComparison.Ordinal));
        Assert.DoesNotContain(rows, r => r.Text.Contains(app.ProjectDirectory, StringComparison.Ordinal));
        await viewer.KeyAsync(new('\u0019', ConsoleKey.Y, false, false, true));
        Assert.Throws<InvalidOperationException>(() =>
            new TerminalSession(app.Host, chatId: request.ChatId, projectDirectory: app.ProjectDirectory));
        Assert.Equal(request, app.Host.Runtime.Find(request.ChatId)!.Snapshot.Approval);
        Assert.Empty(app.Host.Inbox.Pending("default"));
        await app.Key(ConsoleKey.Escape);
        await app.Idle();
        Assert.True(Assert.Single(app.Session.History, row => row.Message.Role == Role.Tool).Message.IsError);
        Assert.False(File.Exists(Path.Combine(app.ProjectDirectory, "next.md")));
    }

    [Fact]
    public async Task ResizingOrBufferedInputCannotHideAProjectChangeFromReview()
    {
        await using var app = new TuiFixture(coding: true);
        var text = new string('x', 1800) + " THE END";
        app.Script.Enqueue(_ => new("id\u001b[2J\u202e\u200d\n", "project_create",
            JsonSerializer.Serialize(new { path = "next.md", text })));
        await app.Send("add a note");
        var request = await NextApproval(app);
        var first = app.Screen(110, 22);
        Assert.DoesNotContain('\u001b', first);
        Assert.DoesNotContain('\u202e', first);
        Assert.DoesNotContain('\u200d', first);
        Assert.Contains("id\\u001b[2J\\u202e\\u200d\\u000a", first);
        Assert.Null(app.Session.Reviewed);
        await app.Key(ConsoleKey.End);
        await app.Key(ConsoleKey.PageDown);
        await app.Key(ConsoleKey.Y, ctrl: true);
        await app.Session.PasteAsync("\u0019");
        Assert.Contains("PgDn review", app.Screen(110, 22));
        Assert.Null(app.Session.Reviewed);
        Assert.Contains("Resize", app.Screen(32, 8));

        for (var i = 0; i < 30 && app.Session.Reviewed == null; i++)
        {
            await app.Key(ConsoleKey.PageDown);
            app.Draw(68, 15);
        }
        Assert.Equal(request, app.Session.Reviewed);
        Assert.Contains("THE END", app.Screen(68, 15));
        app.Draw(65, 15);
        Assert.Null(app.Session.Reviewed);
        await app.Key(ConsoleKey.Y, ctrl: true);
        await app.Key(ConsoleKey.N, ctrl: true);
        await app.Idle();

        Assert.False(File.Exists(Path.Combine(app.ProjectDirectory, "next.md")));
        Assert.Empty(app.Host.Inbox.Pending("default"));
    }

    [Fact]
    public async Task ClosingTheOwnerCancelsThePendingCallAndInvalidatesTheReview()
    {
        await using var app = new TuiFixture();
        app.Script.Enqueue(_ => new("create", "project_create", """{"path":"next.md","text":"Follow up"}"""));
        ToolApproval pending;
        await using (var owner = new TerminalSession(app.Host, projectDirectory: app.ProjectDirectory))
        {
            owner.Editor.Set("add a note");
            await owner.KeyAsync(new('\r', ConsoleKey.Enter, false, false, false));
            await app.Wait(() => { owner.Tick(); return owner.Approval != null || !owner.Busy; });
            pending = Assert.IsType<ToolApproval>(owner.Approval);
            new TerminalLayout().Build(owner, 160, 40);
            Assert.Equal(pending, owner.Reviewed);
            await owner.KeyAsync(new('\u0003', ConsoleKey.C, false, false, true));
        }
        Assert.Equal(RunState.Cancelled, app.Host.Store.GetRun(pending.RunId)!.State);
        Assert.False(app.Host.Tasks.Decide(pending, true));
        Assert.False(File.Exists(Path.Combine(app.ProjectDirectory, "next.md")));
        Assert.Empty(app.Host.Inbox.Pending("default"));
        Assert.Single(app.Prompts);
    }
}
