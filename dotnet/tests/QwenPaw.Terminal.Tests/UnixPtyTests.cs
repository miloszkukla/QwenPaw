using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace QwenPaw.Terminal.Tests;

public sealed class UnixPtyTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-pty-test-");
    private readonly CancellationTokenSource _deadline =
        CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

    public UnixPtyTests() => _deadline.CancelAfter(TimeSpan.FromSeconds(15));

    public static bool Supported => UnixPty.Supported;

    private CancellationToken Ct => _deadline.Token;

    [DllImport("libc.so.6")]
    private static extern int fcntl(SafeFileHandle fd, int command, int minimum);

    [DllImport("libc.so.6")]
    private static extern int pidfd_open(int pid, uint flags);

    [DllImport("libc.so.6")]
    private static extern int poll(ref PollFd fds, nuint count, int timeout);

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        internal int Fd;
        internal short Events, Returned;
    }

    private static bool Exited(SafeFileHandle process)
    {
        var item = new PollFd { Fd = (int)process.DangerousGetHandle(), Events = 1 };
        int ready = poll(ref item, 1, 0);
        Assert.InRange(ready, 0, 1);
        return (item.Returned & 1) != 0;
    }

    private async Task Send(UnixPty pty, string command) =>
        await pty.WriteAsync(Encoding.UTF8.GetBytes(command + "\n"), Ct);

    private async Task<string> Until(UnixPty pty, Predicate<string> complete)
    {
        byte[] buffer = new byte[4096];
        var text = new StringBuilder();
        while (text.Length < 64 * 1024)
        {
            int read = await pty.ReadAsync(buffer, Ct);
            if (read == 0) break;
            text.Append(Encoding.UTF8.GetString(buffer, 0, read));
            if (complete(text.ToString())) return text.ToString();
        }
        throw new IOException("The fixture ended without the expected terminal output.");
    }

    [Fact(Skip = "Requires Linux 5.4 and glibc 2.36 or later.", SkipUnless = nameof(Supported))]
    public async Task ControlsTheTtyAndStartsWithPrivateDescriptorsAndEnvironment()
    {
        var directory = _root.CreateSubdirectory("literal ; directory");
        using var marker = File.OpenHandle(Path.Combine(_root.FullName, "marker"), FileMode.CreateNew, FileAccess.ReadWrite);
        // F_DUPFD deliberately produces an inheritable descriptor in the test parent.
        using var inherited = new SafeFileHandle(fcntl(marker, 0, 100), ownsHandle: true);
        Assert.False(inherited.IsInvalid);
        await using var pty = UnixPty.Start(directory.FullName, 31, 96);
        await Send(pty, "printf '<tty:%s>\\n' \"$$\" >/dev/tty");
        await Send(pty, "printf '<cwd:%s>\\n' \"$PWD\"");
        await Send(pty, "printf '<env:%s:%s:%s:%s:%s>\\n' \"$TERM\" \"$HOME\" \"$INPUTRC\" \"$HISTFILE\" \"$HISTSIZE\"");
        await Send(pty, $"[[ -t 0 && -t 1 && -t 2 && ! -v DOTNET_ROOT && ! -e /proc/self/fd/{inherited.DangerousGetHandle()} ]] " +
            "&& printf '<clean:%s>\\n' yes");
        await Send(pty, "printf '<size:%s>\\n' \"$(/usr/bin/stty size)\"");
        var result = await Until(pty, text => text.Contains("<size:31 96>", StringComparison.Ordinal));
        Assert.Contains($"<tty:{pty.ProcessId}>", result);
        Assert.Contains($"<cwd:{directory.FullName}>", result);
        Assert.Contains("<env:xterm-256color:/dev/null:/dev/null:/dev/null:0>", result);
        Assert.Contains("<clean:yes>", result);
        Assert.DoesNotContain("no job control", result);
        Assert.DoesNotContain("cannot set terminal process group", result);

        pty.Resize(43, 123);
        await Send(pty, "printf '<resized:%s>\\n' \"$(/usr/bin/stty size)\"; exit 23");
        await Until(pty, text => text.Contains("<resized:43 123>", StringComparison.Ordinal));
        Assert.Equal(23, await pty.ExitCode.WaitAsync(Ct));
        var buffer = new byte[1024];
        while (await pty.ReadAsync(buffer, Ct) != 0) { }
        Assert.Empty(directory.EnumerateFileSystemInfos());
    }

    [Fact(Skip = "Requires Linux 5.4 and glibc 2.36 or later.", SkipUnless = nameof(Supported))]
    public async Task CancellationInterruptsIdleReadAndBackpressuredWrite()
    {
        await using var pty = UnixPty.Start(_root.FullName, 24, 80);
        await Send(pty, "/usr/bin/stty raw -echo; printf '<ready:%s>' \"$$\"; /bin/sleep 20");
        await Until(pty, text => text.Contains($"<ready:{pty.ProcessId}>", StringComparison.Ordinal));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var reading = pty.ReadAsync(new byte[8], cancel.Token).AsTask();
        var writing = pty.WriteAsync(new byte[256 * 1024], cancel.Token).AsTask();
        cancel.CancelAfter(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing);
        Assert.False(pty.ExitCode.IsCompleted);
    }

    [Fact(Skip = "Requires Linux 5.4 and glibc 2.36 or later.", SkipUnless = nameof(Supported))]
    public async Task InterruptCharacterCancelsForegroundReadWithoutClosingTheShell()
    {
        await using var pty = UnixPty.Start(_root.FullName, 24, 80);
        await Send(pty, "read -r -t 10 -p \"<reading:$$>\" answer");
        await Until(pty, text => text.Contains($"<reading:{pty.ProcessId}>", StringComparison.Ordinal));
        await pty.WriteAsync(new byte[] { 3 }, Ct);
        await Until(pty, text => text.Contains("$ ", StringComparison.Ordinal));
        await Send(pty, "printf '<status:%s>\\n' \"$?\"; exit 0");
        await Until(pty, text => text.Contains("<status:130>", StringComparison.Ordinal));
        Assert.Equal(0, await pty.ExitCode.WaitAsync(Ct));
    }

    [Theory(Skip = "Requires Linux 5.4 and glibc 2.36 or later.", SkipUnless = nameof(Supported))]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChildJobsCannotKeepTheTerminalOpen(bool normalExit)
    {
        await using var pty = UnixPty.Start(_root.FullName, 24, 80);
        await Send(pty, "(trap '' HUP; exec /bin/sleep 20) & printf '<job:%s>\\n' \"$!\"");
        var pattern = new Regex(@"<job:(\d+)>");
        var text = await Until(pty, pattern.IsMatch);
        int jobId = int.Parse(pattern.Match(text).Groups[1].Value);
        Assert.NotEqual(pty.ProcessId, jobId);
        using var job = new SafeFileHandle(pidfd_open(jobId, 0), ownsHandle: true);
        Assert.False(job.IsInvalid);
        Assert.False(Exited(job));
        if (normalExit)
        {
            await Send(pty, "exit 7");
            Assert.Equal(7, await pty.ExitCode.WaitAsync(Ct));
        }
        else
        {
            await Send(pty, "fg");
            await pty.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.True(pty.ExitCode.IsCompletedSuccessfully);
        }
        Assert.True(Exited(job));
        await pty.DisposeAsync();
        Assert.Equal(0, await pty.ReadAsync(new byte[8], Ct));
    }

    [Fact(Skip = "Requires Linux 5.4 and glibc 2.36 or later.", SkipUnless = nameof(Supported))]
    public void RejectsInvalidDirectoriesAndWindowSizesBeforeSpawning()
    {
        Assert.Throws<ArgumentException>(() => UnixPty.Start("relative", 24, 80));
        Assert.Throws<DirectoryNotFoundException>(() => UnixPty.Start(Path.Combine(_root.FullName, "missing"), 24, 80));
        Assert.Throws<ArgumentOutOfRangeException>(() => UnixPty.Start(_root.FullName, 0, 80));
        Assert.Throws<ArgumentOutOfRangeException>(() => UnixPty.Start(_root.FullName, 24, 65536));
    }

    public void Dispose()
    {
        _deadline.Dispose();
        _root.Delete(true);
    }
}
