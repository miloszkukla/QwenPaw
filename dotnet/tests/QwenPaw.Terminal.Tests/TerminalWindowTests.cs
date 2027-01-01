using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using static QwenPaw.Terminal.Tests.FixturePty;

namespace QwenPaw.Terminal.Tests;

public sealed class TerminalWindowTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-window-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    public void Dispose() => _root.Delete(true);

    private static T Find<T>(Control parent, string name) where T : Control =>
        parent.FindControl<T>(name) ?? throw new InvalidOperationException(name);

    private static void Click(Control parent, string name)
    {
        var button = Find<Button>(parent, name);
        Assert.True(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void Press(Window window, PhysicalKey key, RawInputModifiers mods = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, mods);
        window.KeyReleaseQwerty(key, mods);
    }

    private static async Task Draw(TerminalWindow window, string name)
    {
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        using var bitmap = window.CaptureRenderedFrame();
        Assert.NotNull(bitmap);
        if (Environment.GetEnvironmentVariable("QWENPAW_TEST_TERMINAL_FRAMES") == "1")
            bitmap.Save(Path.Combine(AppContext.BaseDirectory, $"fixture-{name}.png"),
                new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    private static async Task<TextBox> Start(TerminalWindow window)
    {
        Click(window, "StartButton");
        await Until(() => Find<Button>(window, "PasteButton").IsEffectivelyEnabled);
        var output = Find<TextBox>(window, "Output");
        Assert.True(output.IsFocused);
        return output;
    }

    [AvaloniaFact]
    public void InvalidPathsAndTheDesignerCannotStartProcesses()
    {
        Assert.Throws<ArgumentException>(() => new TerminalWindow("relative-project"));
        Assert.Throws<ArgumentException>(() => new TerminalWindow(Path.Combine(_root.FullName, "a\nb")));
        Assert.Throws<DirectoryNotFoundException>(() => new TerminalWindow(Path.Combine(_root.FullName, "absent")));
        var designer = new TerminalWindow();
        designer.Show();
        try
        {
            var start = Find<Button>(designer, "StartButton");
            Assert.False(start.IsEnabled);
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(Find<StackPanel>(designer, "Actions").IsVisible);
        }
        finally { designer.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(660, 460, true)]
    [InlineData(980, 664, false)]
    public async Task DisplayIsInertWhileInputResizeAndCopyAreExplicit(int width, int height, bool dark)
    {
        var directory = _root.CreateSubdirectory("project with spaces");
        var pty = new FixturePty();
        int launches = 0;
        var window = new TerminalWindow(directory.FullName, (path, rows, columns) =>
        {
            Interlocked.Increment(ref launches);
            Assert.Equal(directory.FullName, path);
            Assert.InRange(rows, 5, 120);
            Assert.InRange(columns, 20, 320);
            return pty;
        }) { Width = width, Height = height, RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
        window.Show();
        try
        {
            await Draw(window, "welcome-" + width);
            Press(window, PhysicalKey.Escape);
            Assert.True(window.IsVisible);
            Assert.Equal(0, Volatile.Read(ref launches));
            var output = await Start(window);
            Assert.True(output.IsReadOnly);
            Assert.False(output.IsUndoEnabled);
            Assert.Equal("Terminal input and output", AutomationProperties.GetName(output));
            var clipboard = window.Clipboard!;
            await clipboard.SetTextAsync("untouched");
            pty.Emit("\u001b]0;changed title\u0007\u001b]52;c;Zml4dHVyZQ==\u0007" +
                "\u001b]8;;https://offline.invalid\u001b\\$ pwd\u001b]8;;\u001b\\\r\n/work/project\r\n$ ");
            await Until(() => output.Text?.Contains("/work/project") == true);
            Assert.Equal("Project terminal", window.Title);
            Assert.Equal("untouched", await clipboard.TryGetTextAsync());
            Assert.DoesNotContain("offline.invalid", output.Text!);
            Assert.Empty(pty.Input);
            await Draw(window, "console-" + width);
            window.KeyTextInput("echo 你好");
            Press(window, PhysicalKey.Enter);
            Press(window, PhysicalKey.Escape);
            Press(window, PhysicalKey.C, RawInputModifiers.Control);
            Press(window, PhysicalKey.ArrowUp);
            await Until(() => pty.Input.Count >= 5);
            Assert.Equal(["echo 你好", "\r", "\u001b", "\u0003", "\u001b[A"], pty.Input);
            Assert.True(window.IsVisible);
            Press(window, PhysicalKey.F6);
            Assert.True(Find<Button>(window, "CopyButton").IsFocused);
            Press(window, PhysicalKey.F6);
            Assert.True(output.IsFocused);
            const RawInputModifiers selection = RawInputModifiers.Control | RawInputModifiers.Shift;
            Press(window, PhysicalKey.Home, selection);
            Assert.Equal(output.Text, output.SelectedText);
            output.CaretIndex = 0;
            output.ClearSelection();
            for (int i = 0; i < 5; i++) Press(window, PhysicalKey.ArrowRight, selection);
            Assert.Equal("$ pwd", output.SelectedText);
            Click(window, "CopyButton");
            Assert.Equal("$ pwd", await clipboard.TryGetTextAsync());
            window.Width = width + 140;
            window.Height = height + 80;
            await Until(() => !pty.Sizes.IsEmpty);
            Assert.True(pty.Sizes.Last().Columns > 30);
            Click(window, "ClearButton");
            Assert.True(string.IsNullOrEmpty(output.Text));
            Assert.Equal(1, launches);
        }
        finally { window.Close(); }
        await pty.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(4), Token);
        Assert.Equal(1, pty.Stops);
    }

    [AvaloniaFact]
    public async Task FixedSizeHostShowsItsDimensionsAndStillReceivesInput()
    {
        var pty = new FixturePty { OnResize = () => false };
        var initial = new TaskCompletionSource<TerminalSize>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new TerminalWindow(_root.FullName, (_, rows, columns) =>
        {
            initial.SetResult(new(rows, columns));
            return pty;
        }) { Width = 660, Height = 460 };
        window.Show();
        try
        {
            var output = await Start(window);
            var size = await initial.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            window.Width += 160;
            await Until(() => Find<TextBlock>(window, "Dimensions").Text == $"{size.Columns} × {size.Rows} · fixed");
            window.Height += 80;
            window.KeyTextInput("echo hello");
            await Until(() => pty.Input.Contains("echo hello"));
            pty.Emit("hello");
            await Until(() => output.Text?.Contains("hello") == true);
            Assert.Single(pty.Sizes);
        }
        finally { window.Close(); }
        await pty.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(4), Token);
    }

    [AvaloniaFact]
    public async Task OnlyTheReviewedClipboardSnapshotCanReachTheShell()
    {
        var pty = new FixturePty();
        var window = new TerminalWindow(_root.FullName, (_, _, _) => pty) { Width = 660, Height = 460 };
        window.Show();
        try
        {
            var output = await Start(window);
            var clipboard = window.Clipboard!;
            pty.Emit("\u001b[?2004h$ ready");
            await Until(() => output.Text?.Contains("ready") == true);
            await clipboard.SetTextAsync("first\r\nsecond\r");
            Press(window, PhysicalKey.V, RawInputModifiers.Control | RawInputModifiers.Shift);
            var review = Find<Border>(window, "Review");
            await Until(() => review.IsVisible);
            Assert.True(Find<Button>(window, "RejectButton").IsFocused);
            Assert.Contains("ends with Return", Find<TextBlock>(window, "Warning").Text);
            Assert.Equal("first\nsecond\n", Find<TextBox>(window, "Preview").Text);
            Assert.Empty(pty.Input);
            await Draw(window, "review");
            Press(window, PhysicalKey.Escape);
            Assert.False(review.IsVisible);
            Assert.Empty(pty.Input);
            Click(window, "PasteButton");
            await Until(() => review.IsVisible);
            await clipboard.SetTextAsync("unreviewed");
            Click(window, "ApproveButton");
            await Until(() => !pty.Input.IsEmpty);
            Assert.Equal("\u001b[200~first\rsecond\r\u001b[201~", Assert.Single(pty.Input));
            Assert.True(string.IsNullOrEmpty(Find<TextBox>(window, "Preview").Text));
            await clipboard.SetTextAsync("\u001b[201~blocked");
            Click(window, "PasteButton");
            await Until(() => Find<TextBlock>(window, "Notice").Classes.Contains("error"));
            Assert.Single(pty.Input);
            await clipboard.SetTextAsync("ordinary text");
            Click(window, "PasteButton");
            await Until(() => pty.Input.Count == 2);
            Assert.Equal("\u001b[200~ordinary text\u001b[201~", pty.Input.Last());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SessionExitDiscardsPasteAndLateApprovalDoesNothing()
    {
        var old = new FixturePty();
        var next = new FixturePty();
        int count = 0;
        var window = new TerminalWindow(_root.FullName, (_, _, _) => ++count == 1 ? old : next);
        window.Show();
        try
        {
            await Start(window);
            await window.Clipboard!.SetTextAsync("review me\n");
            Click(window, "PasteButton");
            await Until(() => Find<Border>(window, "Review").IsVisible);
            old.Exit(5);
            await Until(() => Find<Button>(window, "RestartButton").IsVisible);
            Assert.Contains("5", Find<TextBlock>(window, "State").Text);
            Assert.False(Find<Border>(window, "Review").IsVisible);
            Assert.Empty(Find<TextBox>(window, "Preview").Text!);
            Click(window, "RestartButton");
            await Until(() => Find<Button>(window, "PasteButton").IsEnabled);
            Find<Button>(window, "ApproveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click(window, "StopButton");
            await next.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(4), Token);
            Assert.Empty(next.Input);
            Assert.Empty(old.Input);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RealWindowsWindowReadsOutputAndReportsExitAfterAResize()
    {
        Assert.SkipUnless(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763),
            "Native ConPTY requires Windows 10 version 1809 or newer.");
        var window = new TerminalWindow(_root.FullName) { Width = 780, Height = 530 };
        window.Show();
        try
        {
            var output = await Start(window);
            window.KeyTextInput("set PAW_WINDOW=BEFORE");
            Press(window, PhysicalKey.Enter);
            window.KeyTextInput("echo %PAW_WINDOW%_RESIZE");
            Press(window, PhysicalKey.Enter);
            await Until(() => output.Text?.Contains("BEFORE_RESIZE") == true);
            var dimensions = Find<TextBlock>(window, "Dimensions");
            string? before = dimensions.Text;
            window.Width += 160;
            window.Height += 80;
            await Until(() => dimensions.Text != before || dimensions.Text?.Contains("fixed") == true);
            window.KeyTextInput("set PAW_WINDOW=AFTER");
            Press(window, PhysicalKey.Enter);
            window.KeyTextInput("echo %PAW_WINDOW%_RESIZE");
            Press(window, PhysicalKey.Enter);
            await Until(() => output.Text?.Contains("AFTER_RESIZE") == true);
            await Draw(window, "windows");
            window.KeyTextInput("exit 13");
            Press(window, PhysicalKey.Enter);
            await Until(() => Find<Button>(window, "RestartButton").IsVisible);
            Assert.Equal("Exited (13)", Find<TextBlock>(window, "State").Text);
            Assert.Contains("AFTER_RESIZE", output.Text!);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RealLinuxWindowRunsOnlyTheTypedFixtureAndShowsExitCode()
    {
        Assert.SkipUnless(UnixPtyTests.Supported, "Requires Linux with supported glibc.");
        var window = new TerminalWindow(_root.FullName);
        window.Show();
        try
        {
            var output = await Start(window);
            window.KeyTextInput("printf '%s%s\\n' 'WINDOW_' 'VERIFIED'");
            Press(window, PhysicalKey.Enter);
            await Until(() => output.Text?.Contains("WINDOW_VERIFIED") == true);
            await Draw(window, "linux");
            window.KeyTextInput("printf '%s%s\\n' 'INTERRUPT_' 'READY'; /usr/bin/sleep 15");
            Press(window, PhysicalKey.Enter);
            await Until(() => output.Text?.Contains("INTERRUPT_READY") == true);
            Press(window, PhysicalKey.C, RawInputModifiers.Control);
            await Until(() => output.Text?.Contains("^C") == true);
            window.KeyTextInput("exit 13");
            Press(window, PhysicalKey.Enter);
            await Until(() => Find<Button>(window, "RestartButton").IsVisible);
            Assert.Equal("Exited (13)", Find<TextBlock>(window, "State").Text);
            Assert.Contains("WINDOW_VERIFIED", output.Text!);
        }
        finally { window.Close(); }
    }
}
