using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace QwenPaw.RemoteAccess;

internal sealed partial class BindingVault
{
    // On other platforms the caller must control the parent directory throughout the vault lifetime.
    private sealed class PortableStorage : Storage
    {
        private const UnixFileMode FileModeBits = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        private const UnixFileMode DirectoryModeBits = FileModeBits | UnixFileMode.UserExecute;
        private readonly DirectoryInfo _root;
        private readonly FileStream _lock;

        internal PortableStorage(string path)
        {
            _root = new DirectoryInfo(path);
            CheckPath();
            if (!_root.Exists)
            {
                if (OperatingSystem.IsWindows())
                    CreatePrivate(_root);
                else
                    Directory.CreateDirectory(path, DirectoryModeBits);
            }
            CheckRoot();
            _lock = Open("binding.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite);
        }

        private static void RejectLink(FileSystemInfo item)
        {
            item.Refresh();
            if (item.LinkTarget != null || item.Exists && (item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unexpected link in the remote binding path.");
        }

        private void CheckPath()
        {
            for (DirectoryInfo? part = _root; part != null; part = part.Parent)
                RejectLink(part);
        }

        private void CheckRoot()
        {
            CheckPath();
            if (OperatingSystem.IsWindows())
                CheckAcl(_root.GetAccessControl());
            else if (File.GetUnixFileMode(_root.FullName) != DirectoryModeBits)
                throw new UnauthorizedAccessException("Expected a private remote binding directory.");
        }

        [SupportedOSPlatform("windows")]
        private static void CreatePrivate(DirectoryInfo directory)
        {
            using var user = WindowsIdentity.GetCurrent();
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            acl.SetOwner(user.User!);
            acl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
            directory.Create(acl);
        }

        [SupportedOSPlatform("windows")]
        private static void CheckAcl(FileSystemSecurity acl)
        {
            using var user = WindowsIdentity.GetCurrent();
            var owner = user.User!;
            if (!owner.Equals(acl.GetOwner(typeof(SecurityIdentifier))))
                throw new UnauthorizedAccessException("Invalid remote binding owner.");
            bool allowed = false;
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                if (!owner.Equals(rule.IdentityReference))
                    throw new UnauthorizedAccessException("Remote binding permissions are too broad.");
                allowed = true;
            }
            if (!allowed) throw new UnauthorizedAccessException("Missing private remote binding permissions.");
        }

        private FileStream Open(string name, FileMode mode, FileAccess access)
        {
            string path = Path.Combine(_root.FullName, name);
            RejectLink(new FileInfo(path));
            var share = mode == FileMode.Open ? FileShare.Read | FileShare.Delete : FileShare.None;
            var options = new FileStreamOptions { Mode = mode, Access = access, Share = share };
            if (!OperatingSystem.IsWindows() && mode != FileMode.Open)
                options.UnixCreateMode = FileModeBits;
            var stream = new FileStream(path, options);
            try
            {
                if (OperatingSystem.IsWindows())
                    CheckAcl(stream.GetAccessControl());
                else if (File.GetUnixFileMode(stream.SafeFileHandle) != FileModeBits)
                    throw new UnauthorizedAccessException("Expected a private remote binding file.");
                return stream;
            }
            catch
            {
                stream.Dispose();
                if (mode == FileMode.CreateNew) File.Delete(path);
                throw;
            }
        }

        internal override FileStream? OpenRead()
        {
            CheckRoot();
            try { return Open(Name, FileMode.Open, FileAccess.Read); }
            catch (FileNotFoundException) { return null; }
        }

        internal override FileStream Create(string staging) => Open(staging, FileMode.CreateNew, FileAccess.Write);

        internal override void Replace(string staging)
        {
            string target = Path.Combine(_root.FullName, Name);
            RejectLink(new FileInfo(target));
            File.Move(Path.Combine(_root.FullName, staging), target, overwrite: true);
        }

        internal override void Remove(string name)
        {
            string path = Path.Combine(_root.FullName, name);
            RejectLink(new FileInfo(path));
            File.Delete(path);
        }

        public override void Dispose() => _lock.Dispose();
    }
}
