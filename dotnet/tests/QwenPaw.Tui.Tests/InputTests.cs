using QwenPaw.Core;

namespace QwenPaw.Tui.Tests;

public sealed class InputTests
{
    private static ConsoleKeyInfo Key(ConsoleKey key, bool ctrl = false, char c = '\0') => new(c, key, false, false, ctrl);

    [Fact]
    public void GraphemeEditingPreservesSurrogatePairsCombiningMarksAndWideCells()
    {
        var editor = new DraftEditor();
        editor.Insert("你e\u0301🤝");
        Assert.Equal(5, TerminalText.Width(editor.Text));
        Assert.Equal(1, editor.Layout(4).Row);
        editor.Key(Key(ConsoleKey.Backspace), 4);
        Assert.Equal("你e\u0301", editor.Text);
        editor.Key(Key(ConsoleKey.LeftArrow), 4);
        Assert.Equal(1, editor.Cursor);
        editor.Key(Key(ConsoleKey.Delete), 4);
        Assert.Equal("你", editor.Text);
        editor.Key(Key(ConsoleKey.NoName, c: '\ud83d'), 4);
        editor.Key(Key(ConsoleKey.NoName, c: '\ude42'), 4);
        Assert.Equal("你🙂", editor.Text);
        Assert.Equal(1, editor.Layout(4).Row);
        Assert.Equal(0, editor.Layout(4).Column);
    }

    [Fact]
    public async Task MultilineCursorEditingDoesNotSubmitUntilPlainEnter()
    {
        await using var app = new TuiFixture();
        app.Session.Editor.Set("first line");
        await app.Key(ConsoleKey.Enter, c: '\r', shift: true);
        app.Session.Editor.Insert("second line");
        await app.Key(ConsoleKey.W, ctrl: true);
        Assert.Equal("first line\nsecond ", app.Session.Editor.Text);
        await app.Key(ConsoleKey.UpArrow);
        await app.Key(ConsoleKey.Home);
        app.Session.Editor.Insert("A ");
        await app.Key(ConsoleKey.End);
        await app.Key(ConsoleKey.DownArrow);
        await app.Key(ConsoleKey.J, ctrl: true);
        app.Session.Editor.Insert("third");
        Assert.Empty(app.Prompts);
        await app.Key(ConsoleKey.Enter, c: '\r');
        await app.Idle();
        Assert.Equal("A first line\nsecond \nthird", Assert.Single(app.Prompts));
    }

    [Fact]
    public async Task SplitBracketedPasteNeverInterpretsEmbeddedEnterOrCommandsAsKeystrokes()
    {
        await using var app = new TuiFixture();
        var input = new TerminalInput();
        foreach (var c in "\x1b[200~alpha\r\n/quit\nbeta\x1b[201~")
        {
            var key = c == '\x1b' ? ConsoleKey.Escape : c == '\r' ? ConsoleKey.Enter : ConsoleKey.NoName;
            await input.AcceptAsync(app.Session, Key(key, c: c));
        }

        Assert.False(app.Session.Quitting);
        Assert.Empty(app.Prompts);
        Assert.Equal("alpha\n/quit\nbeta", app.Session.Editor.Text);
        await app.Key(ConsoleKey.Enter, c: '\r');
        await app.Idle();
        Assert.Equal("alpha\n/quit\nbeta", Assert.Single(app.Prompts));
        app.Session.Editor.Set("discard");
        await input.AcceptAsync(app.Session, Key(ConsoleKey.Escape, c: '\x1b'));
        await input.FlushAsync(app.Session);
        Assert.Empty(app.Session.Editor.Text);
    }

    [Fact]
    public async Task TerminalEscapesAndBidirectionalControlCharactersAreAlwaysVisibleData()
    {
        await using var app = new TuiFixture();
        var chat = app.Host.CreateChat("default", "A\x1b[2J title");
        app.Host.Store.Append(chat.Id, new ChatMessage(Role.Assistant, "hello\x1b]52;c;Zm9v\a world\u202e\u009b"));
        await app.Send("/resume " + chat.Id);
        var frame = app.Draw();
        Assert.All(frame.Rows, row => Assert.DoesNotContain(row.Text, char.IsControl));
        var painted = TerminalWriter.Diff(null, frame, color: true);
        Assert.DoesNotContain("\x1b]52", painted, StringComparison.Ordinal);
        Assert.DoesNotContain('\u202e', painted);
        Assert.DoesNotContain('\u009b', painted);
        Assert.Contains("hello\\u001b]52", painted);
        Assert.Contains("world\\u202e\\u009b", painted);
        Assert.DoesNotContain("hello", TerminalWriter.Diff(frame, frame, color: true));
        Assert.DoesNotContain("38;2;", TerminalWriter.Diff(null, frame, color: false));
    }

    [Theory]
    [InlineData(80, 24)]
    [InlineData(38, 10)]
    [InlineData(14, 3)]
    public async Task LayoutFitsTinyTerminalsAndKeepsTheCursorInsideTheFrame(int width, int height)
    {
        await using var app = new TuiFixture();
        app.Session.Editor.Set(string.Concat(Enumerable.Repeat("你 🤝 hello\n", 12)) + "last");
        var frame = app.Draw(width, height);
        Assert.Equal(height, frame.Rows.Length);
        Assert.All(frame.Rows, row => Assert.True(TerminalText.Width(row.Text) < width));
        if (width < 38) Assert.Equal(-1, frame.CursorX);
        else
        {
            Assert.InRange(frame.CursorX, 0, width - 1);
            Assert.InRange(frame.CursorY, 0, height - 1);
            Assert.Contains("last", frame.Rows[frame.CursorY].Text);
        }
    }
}
