using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Avalonia.Input;

namespace QwenPaw.Terminal.Tests;

internal sealed class FixturePty : ITerminalPty
{
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
    internal readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly ConcurrentQueue<string> Input = [];
    internal readonly ConcurrentQueue<TerminalSize> Sizes = [];
    internal Func<bool> OnResize = () => true;
    internal bool BlockInput;
    internal int Stops;
    public int ProcessId => 1;
    public Task<int> ExitCode => _exit.Task;

    internal void Emit(string data) => Send(Encoding.UTF8.GetBytes(data));
    internal void Send(byte[] bytes) => Assert.True(_output.Writer.TryWrite(bytes));
    internal void Exit(int code)
    {
        _exit.TrySetResult(code);
        _output.Writer.TryComplete();
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        if (!await _output.Reader.WaitToReadAsync(token)) return 0;
        var bytes = await _output.Reader.ReadAsync(token);
        bytes.CopyTo(buffer);
        return bytes.Length;
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        Input.Enqueue(Encoding.UTF8.GetString(data.Span));
        if (BlockInput) await Disposed.Task;
    }

    public bool Resize(int rows, int columns)
    {
        Sizes.Enqueue(new(rows, columns));
        return OnResize();
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref Stops);
        Exit(0);
        Disposed.TrySetResult();
        return ValueTask.CompletedTask;
    }

    internal static async Task Until(Func<bool> ready)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (!ready()) await Task.Delay(20, limit.Token);
    }
}

public sealed class SessionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UnsupportedResizeKeepsTheLastSizeAndDrainsQueuedInput()
    {
        var pty = new FixturePty();
        pty.OnResize = () => pty.Sizes.Count == 1;
        var session = new TerminalSession(new(24, 80), () => pty);
        try
        {
            await FixturePty.Until(() => session.Running);
            Assert.True(session.TryResize(new(25, 100)));
            Assert.True(session.TryResize(new(26, 110)));
            Assert.True(session.TryWrite("queued\r"));
            await FixturePty.Until(() => !pty.Input.IsEmpty);
            Assert.Equal(new TerminalSize(25, 100), session.FixedSize);
            Assert.False(session.TryResize(new(30, 120)));
            Assert.True(session.TryWrite("later\r"));
            await FixturePty.Until(() => pty.Input.Count == 2);
            Assert.Equal(["queued\r", "later\r"], pty.Input);
            Assert.Equal(2, pty.Sizes.Count);
            pty.Emit(new string('x', 100) + "live");
            await FixturePty.Until(() => session.TakeFrame()?.Text.Contains("\nlive") == true);
            pty.Exit(17);
            Assert.Equal(17, (await session.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token)).Code);
        }
        finally { session.Stop(); }
    }

    [Fact]
    public async Task ResizeConnectionErrorsStillTerminateTheSession()
    {
        var pty = new FixturePty { OnResize = () => throw new IOException("disconnected") };
        var session = new TerminalSession(new(24, 80), () => pty);
        try
        {
            await FixturePty.Until(() => session.Running);
            Assert.True(session.TryResize(new(25, 100)));
            var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.NotNull(result.Error);
            Assert.Null(session.FixedSize);
            Assert.Equal(1, pty.Stops);
        }
        finally { session.Stop(); }
    }

    [Fact]
    public async Task StopWhileSpawningReapsLateProcessAndDiscardsInput()
    {
        var pty = new FixturePty();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var barrier = new ManualResetEventSlim();
        var session = new TerminalSession(new(24, 80), () =>
        {
            entered.SetResult();
            barrier.Wait(TimeSpan.FromSeconds(5), Token);
            return pty;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        session.Stop();
        barrier.Set();
        Assert.False(session.TryWrite("ignored"));
        Assert.True((await session.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token)).Stopped);
        Assert.Equal(1, pty.Stops);
        Assert.Empty(pty.Input);
    }

    [Fact]
    public async Task FloodedInputIsBoundedAndClosingInterruptsAnUncooperativeWrite()
    {
        var pty = new FixturePty { BlockInput = true };
        var session = new TerminalSession(new(24, 80), () => pty);
        try
        {
            await FixturePty.Until(() => session.Running);
            string block = new('a', 16384);
            Assert.True(session.TryWrite(block));
            await FixturePty.Until(() => !pty.Input.IsEmpty);
            Assert.True(session.TryWrite(block));
            Assert.False(session.TryWrite("x"));
            Assert.False(session.TryWrite(new string('b', 32769)));
            pty.Emit("reader remains live");
            await FixturePty.Until(() => session.TakeFrame()?.Text.Contains("reader remains live") == true);
        }
        finally
        {
            session.Stop();
            session.Stop();
        }
        Assert.True((await session.Completion.WaitAsync(TimeSpan.FromSeconds(3), Token)).Stopped);
        Assert.Single(pty.Input);
        Assert.Equal(1, pty.Stops);
    }

    [Fact]
    public async Task IncompleteUtf8IsReplacedAndTheLastFrameDrainsBeforeExit()
    {
        var pty = new FixturePty();
        var session = new TerminalSession(new(24, 80), () => pty);
        pty.Send([0xe4, 0xbd]);
        pty.Send([0xa0, 0xff, 0xe2]);
        pty.Exit(7);
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(3), Token);
        Assert.Equal(7, result.Code);
        Assert.False(result.Stopped);
        Assert.Null(result.Error);
        Assert.Contains("你��", session.TakeFrame()!.Text);
        Assert.Null(session.TakeFrame());
        Assert.False(session.TryResize(new(25, 100)));
    }

    [Fact]
    public async Task SpawnErrorsNeverExposeProcessDetails()
    {
        var session = new TerminalSession(new(24, 80), () => throw new IOException("synthetic private detail"));
        var result = await session.Completion.WaitAsync(TimeSpan.FromSeconds(3), Token);
        Assert.NotNull(result.Error);
        Assert.DoesNotContain("private detail", result.Error);
        Assert.False(session.Running);
    }

    [Theory]
    [InlineData("\u001b[201~")]
    [InlineData("hidden\u009d")]
    [InlineData("hidden\u0003")]
    [InlineData("\u202eexample")]
    [InlineData("cmd\u2028next")]
    [InlineData("cmd\u2029next")]
    [InlineData("x\t")]
    [InlineData("\0")]
    [InlineData("")]
    public void PasteRejectsInvisibleControlInput(string text)
    {
        Assert.Null(TerminalInput.Paste(text, true));
        Assert.False(TerminalInput.Printable(text));
    }

    [Fact]
    public void PasteBoundsAndNormalizesEveryReturnIncludingAFinalCarriageReturn()
    {
        var paste = TerminalInput.Paste("a\r\n🍎\rb\nc\r", true)!;
        Assert.Equal("a\n🍎\nb\nc\n", paste.Preview);
        Assert.Equal(4, paste.Returns);
        Assert.Equal("\u001b[200~a\r🍎\rb\rc\r\u001b[201~", paste.Wire);
        Assert.Null(TerminalInput.Paste(new string('x', 16385), false));
        Assert.Null(TerminalInput.Paste("\ud800", false));
        Assert.NotNull(TerminalInput.Paste(new string('x', 16384), false));
    }

    [Theory]
    [InlineData(Key.C, KeyModifiers.Control, false, "\u0003")]
    [InlineData(Key.Up, KeyModifiers.None, true, "\u001bOA")]
    [InlineData(Key.Down, KeyModifiers.None, false, "\u001b[B")]
    [InlineData(Key.Right, KeyModifiers.Control, false, "\u001b[1;5C")]
    [InlineData(Key.Tab, KeyModifiers.None, false, "\t")]
    [InlineData(Key.Home, KeyModifiers.None, false, "\u001b[H")]
    [InlineData(Key.F12, KeyModifiers.None, false, "\u001b[24~")]
    [InlineData(Key.A, KeyModifiers.None, false, null)]
    [InlineData(Key.A, KeyModifiers.Control | KeyModifiers.Alt, false, null)]
    public void KeysDoNotDuplicateTextInput(Key key, KeyModifiers mods, bool application, string? expected) =>
        Assert.Equal(expected, TerminalInput.Encode(key, mods, application));
}
