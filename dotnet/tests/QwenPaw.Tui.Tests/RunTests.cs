using QwenPaw.Core;

namespace QwenPaw.Tui.Tests;

public sealed class RunTests
{
    [Fact]
    public async Task SkillPreviewIsLocalAndExecutionPreservesTheInvocationAndToolRound()
    {
        await using var app = new TuiFixture();
        await app.Send("/[file_reader]");
        Assert.Contains("SKILL.md", app.Session.Info);
        Assert.Empty(app.Prompts);
        await app.Send("/[file_reader] Read this note");
        await app.Idle();
        Assert.Equal("/[file_reader] Read this note", Assert.Single(app.Prompts));
        Assert.Contains(app.Host.Store.History(app.Session.Chat!.Id), m => m.ToolName == "read_skill" && !m.IsError);
        await app.Send("//file_reader hello");
        await app.Idle();
        Assert.Equal("/file_reader hello", app.Prompts.Last());
        Assert.Single(app.Host.Store.History(app.Session.Chat.Id), m => m.ToolName == "read_skill");
    }

    [Fact]
    public async Task StreamingShowsOnePartialAndHidesScrollHeadlinesUntilTheFinalMessageReplacesIt()
    {
        await using var app = new TuiFixture();
        await app.Send("hold");
        await app.Wait(() => app.Session.Snapshot?.Partial != null);
        var screen = app.Screen();
        Assert.Contains("Streaming", screen);
        Assert.Equal(2, screen.Split("Partial").Length);
        Assert.DoesNotContain("pending", screen);
        app.Continue.SetResult();
        await app.Idle();

        screen = app.Screen();
        Assert.Contains("Reply to hold", screen);
        Assert.DoesNotContain("Partial", screen);
        Assert.DoesNotContain("Detailed reasoning", screen);
        Assert.DoesNotContain("private headline", screen);
        Assert.Contains("13 in  7 out", screen);
        await app.Key(ConsoleKey.I, ctrl: true);
        Assert.Contains("Detailed reasoning", app.Screen());
        Assert.Contains("private headline", app.Host.Store.History(app.Session.Chat!.Id).Last().Text);
    }

    [Fact]
    public async Task QueueIsFifoAndUpRecallsNewestDraftWithoutClobberingUnsavedWork()
    {
        await using var app = new TuiFixture();
        await app.Send("hold");
        await app.Wait(() => app.Session.Snapshot?.Partial != null);
        await app.Send("second");
        await app.Send("third");
        Assert.Contains("2 queued", app.Screen());
        app.Session.Editor.Set("working");
        await app.Key(ConsoleKey.UpArrow);
        Assert.Equal("working", app.Session.Editor.Text);
        Assert.Equal(2, app.Session.Queue.Count);
        app.Session.Editor.Set("");
        await app.Key(ConsoleKey.UpArrow);
        Assert.Equal("third", app.Session.Editor.Text);
        Assert.Single(app.Session.Queue);
        await app.Send("edited");
        app.Continue.SetResult();
        await app.Idle();
        Assert.Equal(["hold", "second", "edited"], app.Prompts.ToArray());
        var history = app.Host.Store.History(app.Session.Chat!.Id);
        Assert.Equal(["hold", "second", "edited"], history.Where(m => m.Role == Role.User).Select(m => m.Text));
    }

    [Fact]
    public async Task EscapeCancelsOnlyTheActiveRunAndKeepsItsPersistedPartial()
    {
        await using var app = new TuiFixture();
        await app.Send("hold");
        await app.Wait(() => app.Session.Snapshot?.Partial != null);
        var firstId = app.Session.Snapshot!.Info.Id;
        await app.Send("after cancel");
        await app.Key(ConsoleKey.Escape);
        await app.Idle();
        Assert.Equal(RunState.Cancelled, app.Host.Store.GetRun(firstId)!.State);
        Assert.Equal(RunState.Completed, app.Session.Last?.State);
        Assert.Contains(app.Session.History, r => r.RunId == firstId && r.Message.IsPartial);
        Assert.Contains("Reply to after cancel", app.Screen());
    }

    [Fact]
    public async Task FailedTurnShowsTheErrorAndTheNextTurnCanRun()
    {
        await using var app = new TuiFixture();
        await app.Send("fail");
        await app.Idle();
        Assert.Contains("Failed on purpose", app.Screen());
        await app.Send("recover");
        await app.Idle();
        Assert.Null(app.Session.Alert);
        Assert.Equal(RunState.Completed, app.Session.Last?.State);
    }

    [Fact]
    public async Task LongScrollbackKeepsTheSameRowsVisibleWhileTheResponseFinishes()
    {
        await using var app = new TuiFixture();
        var chat = app.Host.CreateChat("default");
        for (var index = 0; index < 70; index++)
            app.Host.Store.Append(chat.Id, new ChatMessage(Role.User, $"Past row {index:D2}"));
        await app.Send("/resume " + chat.Id);
        await app.Send("hold");
        await app.Wait(() => app.Session.Snapshot?.Partial != null);
        app.Draw();
        for (var i = 0; i < 12; i++)
        {
            await app.Key(ConsoleKey.PageUp);
            app.Draw();
        }
        Assert.Contains("Past row 00", app.Screen());
        app.Continue.SetResult();
        await app.Idle();
        Assert.Contains("Past row 00", app.Screen());
        await app.Key(ConsoleKey.End, ctrl: true);
        Assert.Contains("Reply to hold", app.Screen());
    }

    [Fact]
    public async Task ClosingAViewerLeavesAnotherHostsRunAlone()
    {
        await using var app = new TuiFixture();
        var chat = app.Host.CreateChat("default");
        var live = app.Host.Runtime.Start(chat.Id, "hold");
        await using (var viewer = new TerminalSession(app.Host, chatId: chat.Id))
        {
            Assert.True(viewer.Busy);
            await viewer.KeyAsync(new('\u0003', ConsoleKey.C, false, false, true));
            Assert.True(viewer.Quitting);
        }
        Assert.False(live.Completion.IsCompleted);
        app.Continue.SetResult();
        Assert.Equal(RunState.Completed, (await live.Completion.WaitAsync(TestContext.Current.CancellationToken)).State);
    }
}
