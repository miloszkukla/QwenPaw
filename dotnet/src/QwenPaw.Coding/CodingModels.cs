namespace QwenPaw.Coding;

public sealed record ProjectRoot(string Path, string? Label = null);

public sealed record ProjectDirectory(string Path, string? Label, bool Exists, bool IsWorkspace, string? NestedWith);

public sealed record ProjectSnapshot(IReadOnlyList<ProjectDirectory> Projects, string Source, bool Enabled)
{
    public ProjectDirectory Primary => Projects[0];
}

public sealed record ChangedFile(string Path, string Status, bool Staged, string? OriginalPath = null);

public sealed record GitStatus(string Branch, IReadOnlyList<ChangedFile> Changes, int Ahead, int Behind,
    bool IsRepository, string Head, string? Upstream = null)
{
    public bool IsDetached => Branch == "HEAD" && Head.Length != 0;
}

public sealed record BranchInfo(string Name, bool Current, bool Remote);

public sealed record CommitInfo(string Hash, string Author, DateTimeOffset Date, string Message);

public sealed record ProjectFork(string Path, string Branch, string Head);

public sealed class GitException(string message, int exitCode) : InvalidOperationException(message)
{
    public int ExitCode { get; } = exitCode;
}
