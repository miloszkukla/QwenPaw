using System.Runtime.InteropServices;

namespace QwenPaw.Terminal;

internal sealed partial class UnixPty
{
    // Linux x86-64 and AArch64 glibc ABI. The opaque spawn/signal buffers are
    // initialized and destroyed by libc. No managed code runs in the child.
    private static unsafe class Native
    {
        private const string Lib = "libc.so.6";
        internal const int ReadWrite = 2, NoControllingTty = 0x100, NonBlocking = 0x800, CloseOnExec = 0x80000;
        internal const short SetSignalDefault = 4, SetSignalMask = 8, SetSession = 0x80;
        internal const int Interrupted = 4, Again = 11, NoProcess = 3, IoError = 5, NoChild = 10;
        internal const int WaitPidFd = 3, Exited = 4, NoWait = 0x01000000, NoHang = 1;
        internal const int Kill = 9;
        internal const int GetSession = 0x5429, SetWindowSize = 0x5414;

        [StructLayout(LayoutKind.Sequential)]
        internal struct WindowSize
        {
            internal ushort Rows, Columns, Width, Height;
        }

        [StructLayout(LayoutKind.Explicit, Size = 128)]
        internal struct ChildInfo
        {
            [FieldOffset(16)] internal int Pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PollFd
        {
            internal int Fd;
            internal short Events, Returned;
        }

        [DllImport(Lib)]
        internal static extern nint gnu_get_libc_version();
        [DllImport(Lib, SetLastError = true)]
        internal static extern int posix_openpt(int flags);
        [DllImport(Lib, SetLastError = true)]
        internal static extern int grantpt(int fd);
        [DllImport(Lib, SetLastError = true)]
        internal static extern int unlockpt(int fd);
        [DllImport(Lib)]
        internal static extern int ptsname_r(int fd, [Out] byte[] path, nuint size);
        [DllImport(Lib, SetLastError = true)]
        internal static extern int ioctl(int fd, nuint request, ref WindowSize size);
        [DllImport(Lib, SetLastError = true)]
        internal static extern int ioctl(int fd, nuint request, out int session);
        [DllImport(Lib, SetLastError = true)]
        internal static extern nint read(int fd, byte* buffer, nuint length);
        [DllImport(Lib, SetLastError = true)]
        internal static extern nint write(int fd, byte* buffer, nuint length);

        [DllImport(Lib)]
        internal static extern int posix_spawn_file_actions_init(void* actions);
        [DllImport(Lib)]
        internal static extern int posix_spawn_file_actions_destroy(void* actions);
        [DllImport(Lib)]
        internal static extern int posix_spawn_file_actions_addchdir_np(void* actions, string directory);
        [DllImport(Lib)]
        internal static extern int posix_spawn_file_actions_addopen(void* actions, int fd, string path, int flags, uint mode);
        [DllImport(Lib)]
        internal static extern int posix_spawn_file_actions_adddup2(void* actions, int oldFd, int newFd);
        [DllImport(Lib)]
        internal static extern int posix_spawn_file_actions_addclosefrom_np(void* actions, int first);
        [DllImport(Lib)]
        internal static extern int posix_spawnattr_init(void* attributes);
        [DllImport(Lib)]
        internal static extern int posix_spawnattr_destroy(void* attributes);
        [DllImport(Lib)]
        internal static extern int posix_spawnattr_setflags(void* attributes, short flags);
        [DllImport(Lib)]
        internal static extern int posix_spawnattr_setsigmask(void* attributes, void* signals);
        [DllImport(Lib)]
        internal static extern int posix_spawnattr_setsigdefault(void* attributes, void* signals);
        [DllImport(Lib, SetLastError = true)]
        internal static extern int sigemptyset(void* signals);
        [DllImport(Lib, SetLastError = true)]
        internal static extern int sigfillset(void* signals);
        [DllImport(Lib)]
        internal static extern int posix_spawn(out int pid, string executable, void* actions, void* attributes,
            [In] string?[] argv, [In] string?[] envp);

        [DllImport(Lib, SetLastError = true)]
        internal static extern int pidfd_open(int pid, uint flags);
        [DllImport(Lib, SetLastError = true)]
        internal static extern int pidfd_send_signal(int fd, int signal, nint info, uint flags);
        [DllImport(Lib, SetLastError = true)]
        internal static extern int poll(ref PollFd fds, nuint count, int timeout);
        [DllImport(Lib, SetLastError = true)]
        internal static extern int getsid(int pid);
        [DllImport(Lib, SetLastError = true)]
        internal static extern int kill(int pid, int signal);
        [DllImport(Lib, SetLastError = true)]
        internal static extern int waitid(int kind, int id, out ChildInfo info, int options);
        [DllImport(Lib, SetLastError = true)]
        internal static extern int waitpid(int pid, out int status, int options);
    }
}
