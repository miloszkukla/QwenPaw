using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace QwenPaw.ComputerUse;

internal sealed partial class HelperDesktop : IDisposable
{
    private readonly Mutex _reservation;
    private readonly FileIdentity? _directory;

    private HelperDesktop(Mutex reservation, string endpoint, FileIdentity? directory)
    {
        _reservation = reservation;
        Endpoint = endpoint;
        _directory = directory;
    }

    internal string Endpoint { get; }

    internal static HelperDesktop Acquire()
    {
        string owner;
        if (OperatingSystem.IsWindows())
        {
            using var user = WindowsIdentity.GetCurrent();
            owner = user.User?.Value ?? throw new ComputerUseException("runtime_unavailable");
        }
        else if (OperatingSystem.IsMacOS())
            owner = geteuid().ToString(CultureInfo.InvariantCulture);
        else throw new ComputerUseException("runtime_unavailable");

        // Lifetime of this kernel object conveys ownership, so release is safe on any async continuation.
        var reservation = new Mutex(false, "QwenPaw.ComputerUse." + owner,
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false }, out bool acquired);
        try
        {
            if (!acquired) throw new ComputerUseException("desktop_busy");
            string name = "qwenpaw-cu-" + Guid.NewGuid().ToString("N");
            if (OperatingSystem.IsWindows()) return new(reservation, name, null);

            // The helper unlinks its socket before binding. Never supply an existing directory.
            string parent = "/private/tmp/" + name;
            if (mkdir(parent, 0x1c0) != 0) throw new ComputerUseException("runtime_unavailable");
            var directory = Inspect(parent);
            if (directory.Mode != 0x41c0 || directory.Owner != geteuid())
                throw new ComputerUseException("runtime_unavailable");
            return new(reservation, parent + "/peer.sock", directory);
        }
        catch
        {
            reservation.Dispose();
            throw;
        }
    }

    internal static async Task<Stream> ConnectAsync(Process child, string endpoint, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(ct).ConfigureAwait(false);
                if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid > int.MaxValue)
                    throw new ComputerUseException("helper_peer_mismatch");
                bool sameOwner = IsCurrentUser(child);
                VerifyPeer(child.Id, (int)pid, sameOwner, child.HasExited);
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }
        if (!OperatingSystem.IsMacOS()) throw new ComputerUseException("runtime_unavailable");
        var identity = Inspect(endpoint);
        if (identity.Owner != geteuid() || identity.Mode != 0xc180)
            throw new ComputerUseException("helper_peer_mismatch");
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint), ct).ConfigureAwait(false);
            uint length = sizeof(int);
            // Darwin SOL_LOCAL / LOCAL_PEERPID. Neither a pathname nor the helper's .pid file authenticates a peer.
            if (getsockopt(socket.SafeHandle, 0, 2, out int pid, ref length) != 0 || length != sizeof(int) ||
                getpeereid(socket.SafeHandle, out uint uid, out _) != 0)
                throw new ComputerUseException("helper_peer_mismatch");
            VerifyPeer(child.Id, pid, uid == geteuid(), child.HasExited);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static void VerifyPeer(int childPid, int peerPid, bool sameOwner, bool childExited)
    {
        if (childPid <= 0 || childPid != peerPid || !sameOwner || childExited)
            throw new ComputerUseException("helper_peer_mismatch");
    }

    internal static void CheckMacPath(string path, bool directory)
    {
        var item = Inspect(path);
        if ((item.Mode & 0xf000) != (directory ? 0x4000 : 0x8000) ||
            item.Owner != 0 && item.Owner != geteuid() || (item.Mode & 0x12) != 0 ||
            !directory && ((item.Mode & 0xc00) != 0 || (item.Mode & 0x49) == 0))
            throw new ComputerUseException("helper_invalid");
    }

    public void Dispose()
    {
        try
        {
            if (_directory is not { } expected) return;
            string parent = Path.GetDirectoryName(Endpoint)!;
            var actual = Inspect(parent);
            if (actual.Device != expected.Device || actual.Inode != expected.Inode ||
                actual.Owner != expected.Owner || actual.Mode != expected.Mode)
                throw new ComputerUseException("helper_cleanup_failed");
            File.Delete(Endpoint);
            File.Delete(Path.ChangeExtension(Endpoint, ".pid"));
            Directory.Delete(parent, recursive: false);
        }
        catch
        {
            throw new ComputerUseException("helper_cleanup_failed");
        }
        finally
        {
            _reservation.Dispose();
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct FileIdentity
    {
        [FieldOffset(0)] internal int Device;
        [FieldOffset(4)] internal ushort Mode;
        [FieldOffset(8)] internal ulong Inode;
        [FieldOffset(16)] internal uint Owner;
    }

    private static FileIdentity Inspect(string path)
    {
        if (!OperatingSystem.IsMacOS()) throw new ComputerUseException("runtime_unavailable");
        int status = RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? lstat64(path, out var item) : lstat(path, out item);
        if (status != 0) throw new ComputerUseException("runtime_unavailable");
        return item;
    }

    [DllImport("libc")] private static extern uint geteuid();
    [DllImport("libc")] private static extern int mkdir(string path, ushort mode);
    [DllImport("libc")] private static extern int lstat(string path, out FileIdentity item);
    [DllImport("libc", EntryPoint = "lstat$INODE64")]
    private static extern int lstat64(string path, out FileIdentity item);
    [DllImport("libc")]
    private static extern int getsockopt(SafeSocketHandle socket, int level, int name, out int value, ref uint length);
    [DllImport("libc")]
    private static extern int getpeereid(SafeSocketHandle socket, out uint uid, out uint gid);

    [SupportedOSPlatform("windows")]
    private static bool IsCurrentUser(Process child)
    {
        if (!OpenProcessToken(child.SafeHandle, 8, out var token)) return false; // TOKEN_QUERY
        using (token)
        using (var user = WindowsIdentity.GetCurrent())
        using (var peer = new WindowsIdentity(token.DangerousGetHandle()))
            return user.User is { } owner && peer.User is { } actual && owner.Equals(actual);
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle handle, out uint serverPid);
    [DllImport("advapi32.dll")]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [SupportedOSPlatform("windows")]
    internal static IDisposable BindJob(Process child)
    {
        var job = CreateJobObjectW(0, 0);
        // KILL_ON_JOB_CLOSE for host death. SILENT_BREAKAWAY_OK leaves independently opened apps alone.
        var limits = new JobLimits { Basic = new BasicLimits { Flags = 0x2000 | 0x1000 } };
        if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JobLimits>()) ||
            !AssignProcessToJobObject(job, child.SafeHandle))
        {
            job.Dispose();
            throw new ComputerUseException("runtime_unavailable");
        }
        return job;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll")] private static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);
    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref JobLimits limits, uint size);
    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle child);
}
