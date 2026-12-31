using QwenPaw.Core;

namespace QwenPaw.Tui.Tests;

public sealed class ApprovalTests
{
    [Fact]
    public async Task OnlyTheDisplayedRequestCanAuthorizeOneWrite()
    {
        await using var app = new TuiFixture();
        await app.Send("twice");
        await app.Wait(() => app.Session.Approval != null);
        var first = app.Session.Approval!;
        Assert.Single(app.Host.Inbox.Pending("default"));
        await app.Key(ConsoleKey.Y, ctrl: true);
        Assert.Null(app.Session.Reviewed);
        var screen = app.Screen();
        Assert.Contains(first.Id, screen);
        Assert.Contains(first.Call.Arguments, screen);
        Assert.Contains(first.ChatId, screen);
        Assert.Contains(first.RunId, screen);
        Assert.Equal(first, app.Session.Reviewed);
        await app.Key(ConsoleKey.Y, ctrl: true);
        await app.Wait(() => app.Session.Approval is { } next && next.Id != first.Id);

        Assert.False(app.Host.Tasks.Decide(first, true));
        Assert.Null(app.Session.Reviewed);
        await app.Key(ConsoleKey.Y, ctrl: true);
        Assert.Contains("output-1.md", app.Screen());
        await app.Key(ConsoleKey.N, ctrl: true);
        await app.Idle();

        var files = app.Host.Workspace("default");
        Assert.Equal("approved", await files.ReadTextAsync("output-0.md", TestContext.Current.CancellationToken));
        Assert.DoesNotContain(files.ListFiles(), f => f.Name == "output-1.md");
        Assert.Empty(app.Host.Inbox.Pending("default"));
        var tools = app.Session.History.Where(r => r.Message.Role == Role.Tool).ToArray();
        Assert.Collection(tools, one => Assert.False(one.Message.IsError), two => Assert.True(two.Message.IsError));
        Assert.DoesNotContain("output-1.md", app.Screen());
        await app.Send("/inspect");
        Assert.Contains("output-1.md", app.Screen());
        Assert.Contains("Permission declined", app.Screen());
        await app.Key(ConsoleKey.T, ctrl: true);
        Assert.DoesNotContain("output-1.md", app.Screen());
    }

    [Fact]
    public async Task PlainTypingEnterAndPasteCannotGrantPermission()
    {
        await using var app = new TuiFixture();
        await app.Send("write");
        await app.Wait(() => app.Session.Approval != null);
        Assert.Contains("Ctrl+Y", app.Screen());
        await app.Key(ConsoleKey.Y, c: 'y');
        await app.Key(ConsoleKey.Enter, c: '\r');
        await app.Session.PasteAsync("yes\n\u0019");
        Assert.True(app.Session.Busy);
        Assert.Empty(app.Session.Editor.Text);
        await app.Key(ConsoleKey.Escape);
        await app.Idle();
        Assert.True(Assert.Single(app.Session.History, r => r.Message.Role == Role.Tool).Message.IsError);
        Assert.Empty(app.Host.Inbox.Pending("default"));
    }

    [Fact]
    public async Task LongArgumentsAreScrollableAndCannotBeApprovedWhileClipped()
    {
        await using var app = new TuiFixture();
        await app.Send("long");
        await app.Wait(() => app.Session.Approval != null);
        Assert.Contains("Resize", app.Screen(30, 8));
        Assert.Null(app.Session.Reviewed);
        Assert.Contains("PgDn review", app.Screen(60, 16));
        await app.Key(ConsoleKey.End);
        Assert.DoesNotContain("THE END", app.Screen(60, 16));
        await app.Key(ConsoleKey.Y, ctrl: true);
        Assert.Null(app.Session.Reviewed);
        for (var i = 0; i < 10 && app.Session.Reviewed == null; i++)
        {
            await app.Key(ConsoleKey.PageDown);
            app.Draw(60, 16);
        }
        Assert.NotNull(app.Session.Reviewed);
        Assert.Contains("THE END", app.Screen(60, 16));
        await app.Key(ConsoleKey.Y, ctrl: true);
        await app.Idle();
        var content = await app.Host.Workspace("default").ReadTextAsync("output-0.md", TestContext.Current.CancellationToken);
        Assert.Equal(new string('x', 2400) + "THE END", content);
    }

    [Fact]
    public async Task ASecondClientDecisionInvalidatesTheRenderedPrompt()
    {
        await using var app = new TuiFixture();
        await app.Send("write");
        await app.Wait(() => app.Session.Approval != null);
        app.Draw();
        var request = app.Session.Reviewed!;
        Assert.True(app.Host.Tasks.Decide(request, false));
        await app.Key(ConsoleKey.Y, ctrl: true);
        await app.Idle();
        Assert.Empty(app.Host.Inbox.Pending("default"));
        Assert.DoesNotContain(app.Host.Workspace("default").ListFiles(), f => f.Name == "output-0.md");
    }
}
