using System.Runtime.InteropServices;
using System.Text;
using static QwenPaw.Terminal.WindowsPtyNative;

namespace QwenPaw.Terminal.Tests;

public sealed class WindowsPtyTests
{
    [Fact]
    public void CoordinatesAndNativeLayoutsMatchWindowsAbi()
    {
        var size = WindowsPty.Coordinates(24, 132);
        Assert.Equal(132, size.X);
        Assert.Equal(24, size.Y);
        Assert.Equal(4, Marshal.SizeOf<Coord>());
        Assert.Equal(IntPtr.Size == 8 ? 112 : 72, Marshal.SizeOf<StartupInfoEx>());
        Assert.Equal(IntPtr.Size == 8 ? 104 : 68, Marshal.OffsetOf<StartupInfoEx>(nameof(StartupInfoEx.Attributes)).ToInt32());
        Assert.Equal(IntPtr.Size == 8 ? 24 : 16, Marshal.SizeOf<ProcessInfo>());
        Assert.Equal(16, Marshal.OffsetOf<BasicLimits>(nameof(BasicLimits.Flags)).ToInt32());
        if (IntPtr.Size == 8) Assert.Equal(144, Marshal.SizeOf<ExtendedLimits>());
    }

    [Theory]
    [InlineData(0, 80)]
    [InlineData(24, -1)]
    [InlineData(32768, 80)]
    [InlineData(24, 65536)]
    public void InvalidCoordinatesNeverReachTheNativeLauncher(int rows, int columns)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WindowsPty.Coordinates(rows, columns));
    }

    [Fact]
    public void EnvironmentIsAnExplicitSortedDoubleTerminatedBlock()
    {
        string environment = WindowsPty.EnvironmentBlock(@"C:\Windows\System32", @"C:\Windows");
        Assert.Equal(
            [
                @"ComSpec=C:\Windows\System32\cmd.exe", @"Path=C:\Windows\System32",
                @"SystemRoot=C:\Windows", @"windir=C:\Windows", "", ""
            ],
            environment.Split('\0'));
    }

    [Fact]
    public async Task IsolatedCmdReadsWritesAndReportsExitStatus()
    {
        RequireConPty();
        var directory = Directory.CreateTempSubdirectory("paw-conpty-");
        string marker = "PAW_TEST_" + Guid.NewGuid().ToString("N");
        try
        {
            using var timeout = Deadline();
            var token = timeout.Token;
            Environment.SetEnvironmentVariable(marker, "synthetic");
            await using var terminal = WindowsPty.Start(directory.FullName, 25, 100);
            Assert.True(terminal.ProcessId > 0);
            Assert.Throws<ArgumentOutOfRangeException>(() => terminal.Resize(-1, 80));
            var output = CollectAsync(terminal, token);
            string commands = $"if defined {marker} exit 9\rset PAW_FX=isolated\recho %PAW_FX%-reply\rexit 37\r";
            await terminal.WriteAsync(Encoding.UTF8.GetBytes(commands), token);
            Assert.Equal(37, await terminal.ExitCode.WaitAsync(token));
            Assert.Contains("isolated-reply", await output);
        }
        finally
        {
            Environment.SetEnvironmentVariable(marker, null);
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task ResizeSucceedsOnHostsWithResizePseudoConsole()
    {
        RequireConPty();
        var directory = Directory.CreateTempSubdirectory("paw-conpty-");
        try
        {
            await using var terminal = WindowsPty.Start(directory.FullName, 25, 100);
            Assert.SkipUnless(terminal.Resize(32, 110), "This host reports ResizePseudoConsole is not implemented.");
            Assert.False(terminal.ExitCode.IsCompleted);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task SessionStillAcceptsCommandsAfterAResizeRequest()
    {
        RequireConPty();
        var directory = Directory.CreateTempSubdirectory("paw-conpty-");
        var session = new TerminalSession(new(25, 100), () => WindowsPty.Start(directory.FullName, 25, 100));
        using var timeout = Deadline();
        try
        {
            await FixturePty.Until(() => session.Running || session.Completion.IsCompleted);
            Assert.True(session.TryResize(new(32, 110)));
            Assert.True(session.TryWrite("exit 23\r"));
            var result = await session.Completion.WaitAsync(timeout.Token);
            Assert.Null(result.Error);
            Assert.Equal(23, result.Code);
            if (session.FixedSize is { } size) Assert.Equal(new TerminalSize(25, 100), size);
        }
        finally
        {
            session.Stop();
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task CancellationPreservesTheJobAndRepeatedDisposalStopsItWithoutAConsumer()
    {
        RequireConPty();
        var directory = Directory.CreateTempSubdirectory("paw-conpty-");
        try
        {
            using var timeout = Deadline();
            var token = timeout.Token;
            await using var terminal = WindowsPty.Start(directory.FullName, 25, 100);
            var cancelled = new CancellationToken(canceled: true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await terminal.WriteAsync("exit 7\r"u8.ToArray(), cancelled));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await terminal.ReadAsync(new byte[8], cancelled));
            Assert.False(terminal.ExitCode.IsCompleted);
            await terminal.WriteAsync("for /L %i in (1,1,20000) do @echo local-output-%i\r"u8.ToArray(), token);
            Assert.True(await terminal.ReadAsync(new byte[1], token) > 0);
            await terminal.DisposeAsync().AsTask().WaitAsync(token);
            await terminal.DisposeAsync().AsTask().WaitAsync(token);
            Assert.True(terminal.ExitCode.IsCompletedSuccessfully);
            Assert.Throws<ObjectDisposedException>(() => terminal.Resize(25, 80));
        }
        finally { directory.Delete(true); }
    }

    private static void RequireConPty() => Assert.SkipUnless(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763),
        "Native ConPTY requires Windows 10 version 1809 or newer.");

    private static CancellationTokenSource Deadline()
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        source.CancelAfter(TimeSpan.FromSeconds(15));
        return source;
    }

    private static async Task<string> CollectAsync(WindowsPty terminal, CancellationToken token)
    {
        var buffer = new byte[128];
        using var output = new MemoryStream();
        int count;
        while ((count = await terminal.ReadAsync(buffer, token)) > 0)
        {
            output.Write(buffer, 0, count);
            Assert.True(output.Length < 64 * 1024);
        }
        return Encoding.UTF8.GetString(output.ToArray());
    }
}
