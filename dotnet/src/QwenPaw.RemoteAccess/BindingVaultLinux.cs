using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QwenPaw.RemoteAccess;

internal sealed partial class BindingVault
{
    // All operations stay relative to the locked directory, including replacement and cleanup.
    private sealed class LinuxStorage : Storage
    {
        private const int CloseOnExec = 0x80000, NonBlock = 0x800, CreateExclusive = 0xc1;
        private const int Missing = 2, Exists = 17;
        private static readonly bool Arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
        private static readonly int NoFollow = Arm ? 0x8000 : 0x20000;
        private static readonly int DirectoryFlags = CloseOnExec | NoFollow | (Arm ? 0x4000 : 0x10000);
        private readonly SafeFileHandle _directory;
        private readonly string _path;

        internal LinuxStorage(string path)
        {
            _path = path;
            _directory = OpenDirectory(path, create: true);
            try
            {
                Inspect(_directory, directory: true);
                if (flock(_directory, 2 | 4) != 0) // LOCK_EX | LOCK_NB
                    throw new IOException("The remote binding directory is locked.");
            }
            catch
            {
                _directory.Dispose();
                throw;
            }
        }

        private static SafeFileHandle OpenDirectory(string path, bool create)
        {
            int root = open("/", DirectoryFlags);
            if (root < 0) throw new IOException("Cannot open the remote binding root.");
            var current = new SafeFileHandle(root, ownsHandle: true);
            try
            {
                foreach (string part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    int next = openat(current, part, DirectoryFlags, 0);
                    if (next < 0 && create && Marshal.GetLastPInvokeError() == Missing)
                    {
                        if (mkdirat(current, part, 0x1c0) != 0 && Marshal.GetLastPInvokeError() != Exists)
                            throw new IOException("Cannot create the remote binding directory.");
                        Flush(current);
                        next = openat(current, part, DirectoryFlags, 0);
                    }
                    if (next < 0) throw new IOException("Unsafe or inaccessible remote binding path.");
                    current.Dispose();
                    current = new SafeFileHandle(next, ownsHandle: true);
                }
                return current;
            }
            catch
            {
                current.Dispose();
                throw;
            }
        }

        private static Stat Inspect(SafeFileHandle handle, bool directory)
        {
            // STATX_BASIC_STATS on the descriptor itself (AT_EMPTY_PATH).
            if (statx(handle, "", 0x1000, 0x7ff, out var info) != 0 || (info.Mask & 0x10f) != 0x10f)
                throw new IOException("Cannot inspect the remote binding.");
            if (info.Owner != geteuid() || info.Mode != (directory ? 0x41c0 : 0x8180) ||
                !directory && info.Links != 1)
                throw new UnauthorizedAccessException("Expected private, owner-only remote binding storage.");
            return info;
        }

        internal override FileStream? OpenRead()
        {
            using var current = OpenDirectory(_path, create: false);
            var expected = Inspect(_directory, directory: true);
            var actual = Inspect(current, directory: true);
            if (expected.Inode != actual.Inode || expected.Device != actual.Device)
                throw new IOException("The remote binding directory changed.");
            return OpenFile(Name, create: false);
        }

        internal override FileStream Create(string staging) => OpenFile(staging, create: true)!;

        private FileStream? OpenFile(string name, bool create)
        {
            int flags = CloseOnExec | NoFollow | NonBlock | (create ? CreateExclusive : 0);
            int fd = openat(_directory, name, flags, 0x180);
            if (fd < 0 && !create && Marshal.GetLastPInvokeError() == Missing) return null;
            if (fd < 0) throw new IOException("Unsafe or inaccessible remote binding file.");
            var handle = new SafeFileHandle(fd, ownsHandle: true);
            try
            {
                Inspect(handle, directory: false);
                return new FileStream(handle, create ? FileAccess.Write : FileAccess.Read);
            }
            catch
            {
                handle.Dispose();
                if (create) Remove(name);
                throw;
            }
        }

        internal override void Replace(string staging)
        {
            if (renameat(_directory, staging, _directory, Name) != 0)
                throw new IOException("Cannot replace the remote binding.");
        }

        internal override void Remove(string name)
        {
            if (unlinkat(_directory, name, 0) != 0)
                throw new IOException("Cannot delete the remote binding file.");
        }

        private static void Flush(SafeFileHandle directory)
        {
            if (fsync(directory) != 0) throw new IOException("Cannot flush the remote binding directory.");
        }

        internal override void Sync() => Flush(_directory);
        public override void Dispose() => _directory.Dispose();

        // Linux statx has the same layout on 32- and 64-bit ABIs.
        [StructLayout(LayoutKind.Explicit, Size = 256)]
        private struct Stat
        {
            [FieldOffset(0)] internal uint Mask;
            [FieldOffset(16)] internal uint Links;
            [FieldOffset(20)] internal uint Owner;
            [FieldOffset(28)] internal ushort Mode;
            [FieldOffset(32)] internal ulong Inode;
            [FieldOffset(136)] internal ulong Device;
        }

        [DllImport("libc")] private static extern int open(string path, int flags);
        [DllImport("libc", SetLastError = true)]
        private static extern int openat(SafeFileHandle dir, string path, int flags, uint mode);
        [DllImport("libc", SetLastError = true)]
        private static extern int mkdirat(SafeFileHandle dir, string path, uint mode);
        [DllImport("libc")] private static extern uint geteuid();
        [DllImport("libc")] private static extern int flock(SafeFileHandle fd, int operation);
        [DllImport("libc")] private static extern int fsync(SafeFileHandle fd);
        [DllImport("libc")] private static extern int unlinkat(SafeFileHandle dir, string path, int flags);
        [DllImport("libc")]
        private static extern int renameat(SafeFileHandle from, string source, SafeFileHandle to, string target);
        [DllImport("libc")]
        private static extern int statx(SafeFileHandle dir, string path, int flags, uint mask, out Stat stat);
    }
}
