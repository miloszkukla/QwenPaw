using System.Globalization;
using System.Text;
using DirectoryId = QwenPaw.Coding.EditorDirectory.DirectoryId;
using DirectoryLease = QwenPaw.Coding.EditorDirectory.DirectoryLease;

namespace QwenPaw.Coding;

/// <summary>One editor grant. No saved project settings or Git command access.</summary>
internal sealed class ProjectTurn : IDisposable
{
    private static readonly HashSet<string> PrivateDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".config", ".local", ".cache", ".codex", ".claude", ".openai", ".qwenpaw", ".copaw",
        ".mozilla", ".pki", ".password-store", ".npm", ".nuget", ".dotnet", ".m2", ".var",
        "AppData", "Application Data", "Application Support", "Keychains"
    };

    private sealed record Folder(string Path, DirectoryId Identity)
    {
        internal static Folder Capture(string path, List<DirectoryLease>? retain = null)
        {
            var directory = ProjectPaths.DirectoryPath(path);
            return new(directory, EditorDirectory.Identify(directory, retain));
        }

        internal void Recheck()
        {
            if (this != Capture(Path)) throw new ProjectFileConflictException();
        }
    }

    private sealed record Repository(string? Common, DirectoryId? CommonId, Folder? Owner, string? Admin,
        DirectoryId? AdminId);

    private readonly Folder profile;
    private readonly Folder workspace;
    private readonly Folder source;
    private readonly Repository repository;
    private readonly Func<string, bool> protectedPath;
    private readonly Func<bool> stillSelected;
    private readonly List<DirectoryLease>? leases = OperatingSystem.IsWindows() ? [] : null;
    private int revoked;

    internal Guid Id { get; } = Guid.NewGuid();
    internal string Root => source.Path;

    internal ProjectTurn(string directory, string profileRoot, string workspaceRoot, Func<string, bool> protectedPath,
        Func<bool> stillSelected)
    {
        this.protectedPath = protectedPath;
        this.stillSelected = stillSelected;
        if (!stillSelected()) throw new ProjectFileConflictException();
        try
        {
            profile = Folder.Capture(LiteralPath(profileRoot), leases);
            workspace = Folder.Capture(LiteralPath(workspaceRoot), leases);
            var selected = LiteralPath(directory);
            var codex = CodexParent(selected);
            source = ProjectFolder(selected, codex, leases);
            repository = InspectRepository(leases);
            if (codex != null && repository.Owner == null) throw Denied();
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref revoked, 1) != 0 || leases == null) return;
        foreach (var lease in leases) lease.Dispose();
    }

    internal string? CheckedMetadata()
    {
        try
        {
            if (Volatile.Read(ref revoked) != 0 || !stillSelected()) throw new ProjectFileConflictException();
            if (leases != null)
                foreach (var lease in leases) lease.Recheck();
            profile.Recheck();
            workspace.Recheck();
            source.Recheck();
            if (repository != InspectRepository() || Volatile.Read(ref revoked) != 0)
                throw new ProjectFileConflictException();
            return repository.Common;
        }
        catch
        {
            // A stale grant cannot be resurrected by moving a directory back or reselecting it.
            Dispose();
            throw;
        }
    }

    private Repository InspectRepository(List<DirectoryLease>? retain = null)
    {
        Folder? owner = null;
        string? admin = null;
        string? common = ProjectPaths.Metadata(Root, (candidate, record) =>
        {
            // Check the owner before opening its reciprocal Git pointers.
            owner = ProjectFolder(candidate, retain: retain);
            admin = record;
        });
        return new(common, common == null ? null : EditorDirectory.Identify(common, retain), owner,
            admin, admin == null ? null : EditorDirectory.Identify(admin, retain));
    }

    internal void CheckPath(string path)
    {
        int start = 0;
        while (true)
        {
            int slash = path.IndexOf('/', start);
            int end = slash < 0 ? path.Length : slash;
            if (Private(path[start..end]) || protectedPath(path[..end])) throw Denied();
            if (slash < 0) return;
            start = end + 1;
        }
    }

    private static bool Private(string name) =>
        PrivateDirectories.Contains(name) || name.StartsWith(".qwenpaw", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(".copaw", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(".codex.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(".codex-", StringComparison.OrdinalIgnoreCase);

    internal static string ReadPointer(FileInfo file)
    {
        if (!EditorDirectory.RegularPointer(file))
            throw new UnauthorizedAccessException("Linked worktree pointers cannot be used for a turn.");
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = stream.Length;
        if (length is <= 0 or > 8192) throw new InvalidDataException("Unsupported worktree pointer.");
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.Length != length) throw new ProjectFileConflictException();
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new InvalidDataException("Worktree pointers must use valid UTF-8."); }
    }

    internal static string LiteralPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path) || path.Length > 4096 ||
            path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Select an absolute local folder.");
        string literal = Path.TrimEndingDirectorySeparator(path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));
        if (!ProjectPaths.Comparer.Equals(literal, Path.GetFullPath(literal))) throw Denied();
        string root = Path.GetPathRoot(literal)!;
        if (literal == root) throw Denied();
        foreach (var part in literal[root.Length..].Split(Path.DirectorySeparatorChar))
        {
            if (part.Length is 0 or > 255 || part[^1] is ' ' or '.' || part.IndexOfAny(['\\', ':']) >= 0 ||
                OperatingSystem.IsWindows() && part.Contains('~')) throw Denied();
            for (int i = 0; i < part.Length;)
            {
                if (!Rune.TryGetRuneAt(part, i, out var rune) ||
                    Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
                    throw Denied();
                i += rune.Utf16SequenceLength;
            }
        }
        return literal;
    }

    private static string? CodexParent(string path)
    {
        var checkout = new DirectoryInfo(path);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(home) || checkout.Name.StartsWith('.') ||
            checkout.Parent is not { Parent: { Parent: { } codex } trees } slot ||
            !ProjectPaths.ValidForkId(slot.Name) || !ProjectPaths.Comparer.Equals(trees.Name, "worktrees") ||
            !ProjectPaths.Comparer.Equals(codex.FullName, Path.Combine(home, ".codex"))) return null;
        return codex.FullName;
    }

    private Folder ProjectFolder(string path, string? codex = null, List<DirectoryLease>? retain = null)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
        if (Path.IsPathFullyQualified(home) &&
            (string.Equals(path.Normalize(), Path.TrimEndingDirectorySeparator(home).Normalize(), StringComparison.OrdinalIgnoreCase)
             || ProjectPaths.Contains(path, home))) throw Denied();
        if (SystemLocation(path)) throw Denied();
        if (OperatingSystem.IsMacOS() && Path.IsPathFullyQualified(home))
        {
            string library = Path.Combine(home, "Library");
            if (ProjectPaths.Comparer.Equals(library, path) || ProjectPaths.Contains(library, path)) throw Denied();
        }
        foreach (var ancestor in Ancestors(path))
        {
            GitProject.CheckTurnPart(ancestor.Name);
            if (Private(ancestor.Name) && !ProjectPaths.Comparer.Equals(ancestor.FullName, codex) &&
                !WindowsTempParent(ancestor, path)) throw Denied();
        }
        var folder = Folder.Capture(path, retain);
        Separate(folder, profile);
        Separate(folder, workspace);
        return folder;
    }

    private static bool WindowsTempParent(DirectoryInfo ancestor, string project)
    {
        if (!OperatingSystem.IsWindows() || !ancestor.Name.Equals("AppData", StringComparison.OrdinalIgnoreCase))
            return false;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        return ProjectPaths.Comparer.Equals(local, Path.Combine(ancestor.FullName, "Local")) &&
            ProjectPaths.Contains(Path.Combine(local, "Temp"), project);
    }

    private static bool SystemLocation(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            string first = path[Path.GetPathRoot(path)!.Length..].Split(Path.DirectorySeparatorChar)[0];
            return first.Equals("Windows", StringComparison.OrdinalIgnoreCase) ||
                   first.Equals("ProgramData", StringComparison.OrdinalIgnoreCase);
        }
        string[] blocked = ["/proc", "/sys", "/dev", "/etc", "/run", "/boot", "/var/lib", "/var/log", "/private/etc"];
        if (blocked.Any(dir => path == dir || ProjectPaths.Contains(dir, path))) return true;
        return path is "/tmp" or "/var" or "/usr" or "/home" or "/Users" or "/private/tmp" ||
            OperatingSystem.IsMacOS() && (path is "/System" or "/Library" ||
                ProjectPaths.Contains("/System", path) || ProjectPaths.Contains("/Library", path));
    }

    private static IEnumerable<DirectoryInfo> Ancestors(string path)
    {
        for (var dir = new DirectoryInfo(path); dir.Parent != null; dir = dir.Parent)
        {
            // ProjectPaths permits these two system aliases on macOS. Compare their descendants by identity.
            if (OperatingSystem.IsMacOS() && dir.FullName is "/tmp" or "/var") continue;
            yield return dir;
        }
    }

    private static void Separate(Folder selected, Folder forbidden)
    {
        if (ProjectPaths.Comparer.Equals(selected.Path, forbidden.Path) ||
            ProjectPaths.Contains(selected.Path, forbidden.Path) || ProjectPaths.Contains(forbidden.Path, selected.Path) ||
            Ancestors(selected.Path).Any(dir => EditorDirectory.Identify(dir.FullName) == forbidden.Identity) ||
            Ancestors(forbidden.Path).Any(dir => EditorDirectory.Identify(dir.FullName) == selected.Identity))
            throw Denied();
    }

    private static UnauthorizedAccessException Denied() =>
        new("Choose a trusted source folder separate from private application, profile and workspace data.");
}
