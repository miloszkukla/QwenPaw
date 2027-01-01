using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace QwenPaw.Terminal;

internal sealed partial class UnixPty : ITerminalPty
{
    private readonly SafeFileHandle _master;
    private readonly object _io = new();
    private volatile bool _closing;

    private UnixPty(SafeFileHandle master, SafeFileHandle child, int pid)
    {
        _master = master;
        ProcessId = pid;
        ExitCode = MonitorAsync(child);
    }

    public int ProcessId { get; }
    public Task<int> ExitCode { get; }

    internal static bool Supported
    {
        get
        {
            if (!OperatingSystem.IsLinux() || Environment.OSVersion.Version < new Version(5, 4) ||
                RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
                return false;
            try
            {
                return Version.TryParse(Marshal.PtrToStringAnsi(Native.gnu_get_libc_version()), out var version) &&
                    version >= new Version(2, 36);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
        }
    }

    internal static UnixPty Start(string directory, int rows, int columns)
    {
        if (!Supported || !Directory.Exists("/proc/self"))
            throw new PlatformNotSupportedException();
        if (!Path.IsPathFullyQualified(directory) || directory.Contains('\0'))
            throw new ArgumentException("An absolute working directory is required.", nameof(directory));
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException();

        var size = Size(rows, columns);
        // Verify pidfd support before allowing an interactive process to start.
        using (var probe = Handle(Native.pidfd_open(Environment.ProcessId, 0)))
        {
            Check(Native.pidfd_send_signal(Fd(probe), 0, 0, 0));
            // Our own pidfd is never a child. ECHILD confirms that waitid(P_PIDFD) is available.
            if (Native.waitid(Native.WaitPidFd, Fd(probe), out _,
                Native.Exited | Native.NoHang | Native.NoWait) != -1 || Marshal.GetLastPInvokeError() != Native.NoChild)
                throw new PlatformNotSupportedException();
        }
        var master = Handle(Native.posix_openpt(Native.ReadWrite | Native.NoControllingTty |
            Native.CloseOnExec | Native.NonBlocking));
        int pid = 0;
        SafeFileHandle? child = null;
        try
        {
            int fd = Fd(master);
            Check(Native.grantpt(fd));
            Check(Native.unlockpt(fd));
            byte[] path = new byte[128];
            SpawnCheck(Native.ptsname_r(fd, path, (nuint)path.Length));
            string slave = Encoding.ASCII.GetString(path, 0, Array.IndexOf(path, (byte)0));
            Check(Native.ioctl(fd, Native.SetWindowSize, ref size));
            pid = Spawn(directory, slave);
            child = Handle(Native.pidfd_open(pid, 0));
            Check(Native.ioctl(fd, Native.GetSession, out int sid));
            if (sid != pid) throw new IOException("The shell did not acquire its own terminal.");
            return new UnixPty(master, child, pid);
        }
        catch
        {
            master.Dispose();
            child?.Dispose();
            // The child has never been exposed to input. Only signal it if it is still our direct child.
            if (pid > 0 && Wait(pid, out _, Native.NoHang) == 0)
            {
                Native.kill(pid, Native.Kill);
                Wait(pid, out _, 0);
            }
            throw;
        }
    }

    private static unsafe int Spawn(string directory, string slave)
    {
        // glibc's 64-bit file actions, spawn attributes and sigset_t occupy 80, 336 and 128 bytes.
        long* actions = stackalloc long[10];
        long* attributes = stackalloc long[42];
        long* signals = stackalloc long[16];
        SpawnCheck(Native.posix_spawn_file_actions_init(actions));
        try
        {
            // SETSID precedes these file actions. Opening the slave here makes it the controlling TTY.
            SpawnCheck(Native.posix_spawn_file_actions_addchdir_np(actions, directory));
            SpawnCheck(Native.posix_spawn_file_actions_addopen(actions, 0, slave, Native.ReadWrite, 0));
            SpawnCheck(Native.posix_spawn_file_actions_adddup2(actions, 0, 1));
            SpawnCheck(Native.posix_spawn_file_actions_adddup2(actions, 0, 2));
            SpawnCheck(Native.posix_spawn_file_actions_addclosefrom_np(actions, 3));
            SpawnCheck(Native.posix_spawnattr_init(attributes));
            try
            {
                Check(Native.sigemptyset(signals));
                SpawnCheck(Native.posix_spawnattr_setsigmask(attributes, signals));
                Check(Native.sigfillset(signals));
                SpawnCheck(Native.posix_spawnattr_setsigdefault(attributes, signals));
                SpawnCheck(Native.posix_spawnattr_setflags(attributes,
                    Native.SetSession | Native.SetSignalMask | Native.SetSignalDefault));
                SpawnCheck(Native.posix_spawn(out int pid, "/bin/bash", actions, attributes,
                    ["bash", "--noprofile", "--norc", "-i", null],
                    ["PATH=/usr/bin:/bin", "SHELL=/bin/bash", "TERM=xterm-256color", "LANG=C.UTF-8",
                        "HOME=/dev/null", "INPUTRC=/dev/null", "HISTFILE=/dev/null", "HISTSIZE=0", "PS1=$ ", null]));
                return pid;
            }
            finally { Native.posix_spawnattr_destroy(attributes); }
        }
        finally { Native.posix_spawn_file_actions_destroy(actions); }
    }

    private static Native.WindowSize Size(int rows, int columns)
    {
        if (rows is < 1 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(rows));
        if (columns is < 1 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(columns));
        return new() { Rows = (ushort)rows, Columns = (ushort)columns };
    }

    public bool Resize(int rows, int columns)
    {
        var size = Size(rows, columns);
        lock (_io)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            Check(Native.ioctl(Fd(_master), Native.SetWindowSize, ref size));
            return true;
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        int delay = 1;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read;
            lock (_io)
            {
                if (_closing || buffer.IsEmpty) return 0;
                read = Read(Fd(_master), buffer.Span);
            }
            if (read >= 0) return read;
            await Task.Delay(delay, token).ConfigureAwait(false);
            delay = Math.Min(16, delay * 2);
        }
    }

    private static unsafe int Read(int fd, Span<byte> bytes)
    {
        fixed (byte* buffer = bytes)
        {
            int result = (int)Native.read(fd, buffer, (nuint)bytes.Length);
            if (result >= 0) return result;
            return Marshal.GetLastPInvokeError() switch
            {
                Native.Again or Native.Interrupted => -1,
                Native.IoError => 0, // Linux returns EIO after the last slave closes.
                int error => throw Failure(error)
            };
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        while (!data.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int written;
            lock (_io)
            {
                ObjectDisposedException.ThrowIf(_closing, this);
                written = Write(Fd(_master), data.Span);
            }
            if (written == 0) await Task.Delay(4, token).ConfigureAwait(false);
            else data = data[written..];
        }
    }

    private static unsafe int Write(int fd, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* buffer = bytes)
        {
            int result = (int)Native.write(fd, buffer, (nuint)bytes.Length);
            if (result >= 0) return result;
            int error = Marshal.GetLastPInvokeError();
            if (error is Native.Again or Native.Interrupted) return 0;
            throw Failure(error);
        }
    }

    private static int Fd(SafeFileHandle handle) => (int)handle.DangerousGetHandle();
    private static SafeFileHandle Handle(int fd) => new(Check(fd), ownsHandle: true);
    private static int Check(int result) => result >= 0 ? result : throw Failure(Marshal.GetLastPInvokeError());
    private static IOException Failure(int error) => new($"Linux terminal operation failed (errno {error}).");

    private static void SpawnCheck(int error)
    {
        if (error != 0) throw Failure(error);
    }

    public async ValueTask DisposeAsync()
    {
        _closing = true;
        try { await ExitCode.ConfigureAwait(false); }
        finally { CloseMaster(); }
    }

    private void CloseMaster()
    {
        lock (_io) _master.Dispose();
    }
}
