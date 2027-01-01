using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QwenPaw.Terminal;

internal sealed partial class UnixPty
{
    // One monitor exclusively owns waitpid. Keep the leader unreaped until after the
    // session sweep so its numeric ID cannot be assigned to an unrelated session.
    private async Task<int> MonitorAsync(SafeFileHandle leader)
    {
        using (leader)
        {
            int fd = Fd(leader);
            int status;
            try
            {
                while (!Exited(fd))
                {
                    if (_closing)
                    {
                        // Give bash a chance to reap its own foreground and background jobs.
                        if (KillJobs()) await Task.Delay(40).ConfigureAwait(false);
                        CloseMaster();
                        await Task.Delay(80).ConfigureAwait(false);
                        break;
                    }
                    await Task.Delay(30).ConfigureAwait(false);
                }
            }
            finally
            {
                try
                {
                    if (!Exited(fd)) Terminate(fd);
                    // A parent may have forked as it was being signalled. Repeat the
                    // bounded scan until no live jobs remain, including on normal exit.
                    var elapsed = Stopwatch.StartNew();
                    while (KillJobs())
                    {
                        if (elapsed.Elapsed > TimeSpan.FromSeconds(2))
                            throw new IOException("Terminal jobs did not stop.");
                        await Task.Delay(20).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // A failed observation must never leave the reaper waiting on a live shell.
                    _closing = true;
                    CloseMaster();
                    Terminate(fd);
                    throw;
                }
                finally
                {
                    Check(Wait(ProcessId, out status, 0));
                }
            }
            int signal = status & 0x7f;
            return signal == 0 ? (status >> 8) & 0xff : 128 + signal;
        }
    }

    private bool Exited(int fd)
    {
        while (true)
        {
            int result = Native.waitid(Native.WaitPidFd, fd, out var info,
                Native.Exited | Native.NoHang | Native.NoWait);
            if (result == 0) return info.Pid == ProcessId;
            int error = Marshal.GetLastPInvokeError();
            if (error != Native.Interrupted) throw Failure(error);
        }
    }

    private static int Wait(int pid, out int status, int options)
    {
        int result;
        do { result = Native.waitpid(pid, out status, options); }
        while (result == -1 && Marshal.GetLastPInvokeError() == Native.Interrupted);
        return result;
    }

    private static void Terminate(int pidFd)
    {
        if (Native.pidfd_send_signal(pidFd, Native.Kill, 0, 0) == 0) return;
        int error = Marshal.GetLastPInvokeError();
        if (error != Native.NoProcess) throw Failure(error);
    }

    private bool KillJobs()
    {
        bool signalled = false;
        // Interactive job control creates independent process groups. Only inspect
        // numeric PIDs and session membership. Never read command lines or environments.
        foreach (var entry in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(entry), out int pid) || pid <= 0 ||
                pid == ProcessId || Native.getsid(pid) != ProcessId)
                continue;
            int fd = Native.pidfd_open(pid, 0);
            if (fd < 0 && Marshal.GetLastPInvokeError() == Native.NoProcess)
                continue;
            using var job = Handle(fd);
            // Recheck the session after pinning the process to avoid PID reuse races.
            if (Native.getsid(pid) != ProcessId) continue;
            var poll = new Native.PollFd { Fd = fd, Events = 1 };
            int ready;
            do { ready = Native.poll(ref poll, 1, 0); }
            while (ready < 0 && Marshal.GetLastPInvokeError() == Native.Interrupted);
            if (Check(ready) != 0) continue; // Already exited, possibly awaiting its parent's waitpid.
            Terminate(fd);
            signalled = true;
        }
        return signalled;
    }
}
