namespace QwenPaw.Coding;

internal static class ProjectPaths
{
    internal static readonly StringComparer Comparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static string DirectoryPath(string path, bool requireExists = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.Any(char.IsControl))
            throw new ArgumentException("Select an absolute local project directory.", nameof(path));

        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Comparer.Equals(full, Path.GetPathRoot(full)))
            throw new UnauthorizedAccessException("Do not select a filesystem root as a project.");
        for (var dir = new DirectoryInfo(full); dir != null; dir = dir.Parent)
        {
            if (OperatingSystem.IsMacOS() && dir.FullName is "/tmp" or "/var")
                continue;
            if (dir.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Git metadata cannot be selected as a project.");
            NoLink(dir);
        }
        if (requireExists && !Directory.Exists(full))
            throw new DirectoryNotFoundException($"The selected project is unavailable: {full}");
        return full;
    }

    internal static void NoLink(FileSystemInfo entry)
    {
        if (entry.LinkTarget != null || entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException("Linked paths cannot be used for this project operation.");
    }

    internal static bool Contains(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative is not ("." or "..") &&
            !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    internal static bool ValidForkId(string id)
    {
        if (id.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(id[0]) ||
            !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return false;
        string upper = id.ToUpperInvariant();
        return upper is not ("CON" or "PRN" or "AUX" or "NUL") &&
            !(upper.Length == 4 && (upper.StartsWith("LPT") || upper.StartsWith("COM")) && char.IsAsciiDigit(upper[3]));
    }

    internal static string FilePath(string root, string path, bool directory = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (Path.IsPathRooted(path) || path.Length > 4096 || path.IndexOfAny(['\\', ':', '\0']) >= 0)
            throw new UnauthorizedAccessException("Choose a literal project-relative file path.");
        string current = root;
        string[] parts = path.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part is "" or "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                part.Equals(".qwenpaw", StringComparison.OrdinalIgnoreCase) ||
                OperatingSystem.IsWindows() && (part.EndsWith(' ') || part.EndsWith('.') || part.Contains('~')))
                throw new UnauthorizedAccessException("This path is reserved or leaves the project.");
            current = Path.Combine(current, part);
            if (i < parts.Length - 1 || directory)
            {
                NoLink(new DirectoryInfo(current));
                string marker = Path.Combine(current, ".git");
                NoLink(new FileInfo(marker));
                if (Directory.Exists(marker) || File.Exists(marker))
                    throw new UnauthorizedAccessException("Select the nested project directly.");
            }
            else
            {
                NoLink(new FileInfo(current));
                if (Directory.Exists(current))
                    throw new UnauthorizedAccessException("Select individual project files.");
            }
        }
        return path;
    }

    // Worktrees have a gitfile rather than a .git directory. Follow only reciprocal
    // links back to a real worktree record inside the owning repository.
    internal static string? Metadata(string root, Action<string, string>? validateWorktree = null)
    {
        DirectoryPath(root);
        string marker = Path.Combine(root, ".git");
        NoLink(new DirectoryInfo(marker));
        if (Directory.Exists(marker))
            return marker;
        var gitfile = new FileInfo(marker);
        NoLink(gitfile);
        if (!gitfile.Exists)
            return null;
        bool strict = validateWorktree != null;
        string pointer = Pointer(gitfile, strict);
        if (!pointer.StartsWith("gitdir: ", StringComparison.Ordinal))
            throw new InvalidDataException("This project has an invalid .git file.");
        var admin = new DirectoryInfo(strict ? ProjectTurn.LiteralPath(pointer[8..]) : Path.GetFullPath(pointer[8..], root));
        if (admin.Parent?.Name != "worktrees" || admin.Parent.Parent?.Name != ".git" ||
            admin.Parent.Parent.Parent is not { } owner)
            throw new UnauthorizedAccessException("This is not a supported local worktree.");
        validateWorktree?.Invoke(owner.FullName, admin.FullName);
        DirectoryPath(owner.FullName);
        NoLink(admin.Parent.Parent);
        NoLink(admin.Parent);
        NoLink(admin);
        if (!admin.Exists)
            throw new UnauthorizedAccessException("This is not a supported local worktree.");
        string reverse = Pointer(new FileInfo(Path.Combine(admin.FullName, "gitdir")), strict);
        string common = Pointer(new FileInfo(Path.Combine(admin.FullName, "commondir")), strict);
        if (strict)
        {
            ProjectTurn.LiteralPath(reverse);
            if (common is not ("../.." or @"..\..")) ProjectTurn.LiteralPath(common);
        }
        if (!Comparer.Equals(Path.GetFullPath(reverse, admin.FullName), marker) ||
            !Comparer.Equals(Path.GetFullPath(common, admin.FullName), admin.Parent.Parent.FullName))
            throw new UnauthorizedAccessException("The worktree metadata does not point back to this project.");
        return admin.Parent.Parent.FullName;
    }

    private static string Pointer(FileInfo file, bool strict)
    {
        NoLink(file);
        if (!file.Exists || file.Length is <= 0 or > 8192)
            throw new InvalidDataException("Unsupported worktree pointer.");
        string value = (strict ? ProjectTurn.ReadPointer(file) : File.ReadAllText(file.FullName)).TrimEnd('\r', '\n');
        if (value.Length == 0 || value.Any(char.IsControl))
            throw new InvalidDataException("Invalid worktree pointer.");
        return value;
    }
}
