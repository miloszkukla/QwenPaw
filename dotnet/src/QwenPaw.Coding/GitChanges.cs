namespace QwenPaw.Coding;

public sealed partial class GitProject
{
    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        InProjectAsync(cancellationToken, async () =>
        {
            if (ProjectPaths.Metadata(Root) != null)
                throw new InvalidOperationException("This project already has a Git repository.");
            await GitAsync(["init", "--initial-branch=main"], cancellationToken).ConfigureAwait(false);
            // Preserve any user .gitignore. These defaults belong only to the new local repository.
            var info = new DirectoryInfo(Path.Combine(Root, ".git", "info"));
            ProjectPaths.NoLink(info);
            info.Create();
            var excludes = new FileInfo(Path.Combine(info.FullName, "exclude"));
            ProjectPaths.NoLink(excludes);
            string defaults = "\n# QwenPaw local exclusions\n.qwenpaw/\n.env\n.env.local\n.venv/\n__pycache__/\nnode_modules/\n.DS_Store\n";
            if (agentWorkspace)
                defaults += string.Concat(AgentState.Order(StringComparer.Ordinal).Select(path => $"/{path}\n"));
            await File.AppendAllTextAsync(excludes.FullName, defaults, cancellationToken).ConfigureAwait(false);
            return true;
        }, allowMissing: true, mutating: true);

    public Task StageAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default) =>
        ChangeIndexAsync(paths, stage: true, all: false, cancellationToken);

    public Task UnstageAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default) =>
        ChangeIndexAsync(paths, stage: false, all: false, cancellationToken);

    public Task StageAllAsync(CancellationToken cancellationToken = default) =>
        ChangeIndexAsync([], stage: true, all: true, cancellationToken);

    public Task UnstageAllAsync(CancellationToken cancellationToken = default) =>
        ChangeIndexAsync([], stage: false, all: true, cancellationToken);

    private Task ChangeIndexAsync(IEnumerable<string> paths, bool stage, bool all, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(paths);
        string[] selected = paths.Take(4097).ToArray();
        if (!all && selected.Length is 0 or > 4096)
            throw new ArgumentException("Select between one and 4096 files, or use the explicit all-files action.", nameof(paths));
        return InProjectAsync(token, async () =>
        {
            var status = await ReadStatusAsync(token).ConfigureAwait(false);
            var candidates = status.Changes.Where(x => x.Staged != stage).ToDictionary(x => x.Path, StringComparer.Ordinal);
            var entries = new HashSet<string>(StringComparer.Ordinal);
            foreach (string path in all ? candidates.Keys.AsEnumerable() : selected)
            {
                ProjectPaths.FilePath(Root, path);
                if (stage && IsPrivate(path))
                    throw new UnauthorizedAccessException("The selected changes include private project state.");
                if (!candidates.TryGetValue(path, out var file))
                    throw new InvalidOperationException("The selected changes no longer match Git status.");
                entries.Add(path);
                if (file.Status == "R" && file.OriginalPath != null)
                    entries.Add(ProjectPaths.FilePath(Root, file.OriginalPath));
            }
            if (entries.Count == 0)
                return false;

            // NUL-delimited literal pathspecs preserve spaces and leading dashes and
            // avoid both expansion and platform command-line length limits.
            string input = string.Join('\0', entries) + '\0';
            string[] args = stage ? ["add"] : status.Head.Length == 0
                ? ["rm", "--cached", "--ignore-unmatch"]
                : ["restore", "--staged"];
            await GitAsync([.. args, "--pathspec-from-file=-", "--pathspec-file-nul"], token, input).ConfigureAwait(false);
            return true;
        }, mutating: true);
    }

    public Task<CommitInfo> CommitAsync(string message, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(message) || message.Length > 16384 || message.Contains('\0'))
            throw new ArgumentException("Provide a nonempty commit message of up to 16,384 characters.", nameof(message));
        return InProjectAsync(cancellationToken, async () =>
        {
            var status = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
            if (!status.Changes.Any(x => x.Staged))
                throw new InvalidOperationException("Stage the changes to commit first.");
            if (status.Changes.Any(x => x.Staged && (IsPrivate(x.Path) || x.OriginalPath != null && IsPrivate(x.OriginalPath))))
                throw new UnauthorizedAccessException("The index includes private project metadata.");
            string sign = await GitAsync(["config", "--local", "--includes", "--type=bool", "--get", "commit.gpgsign"],
                cancellationToken, allowOne: true).ConfigureAwait(false);
            if (sign.Trim() == "true")
                throw new InvalidOperationException("This project requires signed commits. Use its normal Git CLI.");
            await GitAsync(["-c", $"user.name={authorName}", "-c", $"user.email={authorEmail}",
                "commit", "--file=-"], cancellationToken, message.Trim() + "\n").ConfigureAwait(false);
            return (await ReadHistoryAsync(1, cancellationToken).ConfigureAwait(false)).Single();
        }, mutating: true);
    }

    public Task CheckoutAsync(string branch, bool create = false, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(branch) || branch.Length > 240 || branch[0] == '-' ||
            branch is "HEAD" or "@" || branch.Contains("@{", StringComparison.Ordinal) || branch.Any(char.IsControl))
            throw new ArgumentException("Provide a local Git branch name.", nameof(branch));
        return InProjectAsync(cancellationToken, async () =>
        {
            await GitAsync(["check-ref-format", $"refs/heads/{branch}"], cancellationToken).ConfigureAwait(false);
            if (!create)
            {
                string reference = $"refs/heads/{branch}";
                await GitAsync(["show-ref", "--verify", "--quiet", reference], cancellationToken).ConfigureAwait(false);
                await CheckPrivateTreeAsync(reference, cancellationToken).ConfigureAwait(false);
            }
            string[] args = create ? ["switch", "--no-guess", "--no-recurse-submodules", "-c", branch]
                : ["switch", "--no-guess", "--no-recurse-submodules", branch];
            await GitAsync(args, cancellationToken).ConfigureAwait(false);
            return true;
        }, mutating: true);
    }

    private async Task CheckPrivateTreeAsync(string reference, CancellationToken token)
    {
        string privateEntries = await GitAsync(["ls-tree", "-z", reference, "--", ".qwenpaw"], token).ConfigureAwait(false);
        if (privateEntries.Length != 0)
            throw new UnauthorizedAccessException("The selected tree contains reserved .qwenpaw metadata.");
    }

    /// <summary>Rediscover this project's managed worktrees after restarting the desktop.</summary>
    public Task<IReadOnlyList<ProjectFork>> ListForksAsync(CancellationToken cancellationToken = default) =>
        InProjectAsync<IReadOnlyList<ProjectFork>>(cancellationToken, async () =>
        {
            string? common = ProjectPaths.Metadata(Root);
            string raw = await GitAsync(["worktree", "list", "--porcelain", "-z"], cancellationToken).ConfigureAwait(false);
            var results = new List<ProjectFork>();
            foreach (string record in raw.Split("\0\0", StringSplitOptions.RemoveEmptyEntries))
            {
                string[] fields = record.Split('\0');
                string? Value(string key) => fields.FirstOrDefault(x => x.StartsWith(key, StringComparison.Ordinal))?[key.Length..];
                string? id = Value("branch refs/heads/fork/");
                string? path = Value("worktree ");
                string? head = Value("HEAD ");
                if (id == null || path == null || head == null || !ProjectPaths.ValidForkId(id))
                    continue;
                string expected = Path.Combine(Root, ".qwenpaw", "worktrees", id);
                if (!ProjectPaths.Comparer.Equals(expected, Path.GetFullPath(path)) || !Directory.Exists(expected))
                    continue;
                if (ProjectPaths.Comparer.Equals(common, ProjectPaths.Metadata(expected)))
                    results.Add(new(expected, $"fork/{id}", head));
            }
            return results;
        });

    /// <summary>Create an isolated worktree from committed HEAD. Never copy untracked files or local secrets.</summary>
    public Task<ProjectFork> ForkAsync(string? id = null, CancellationToken cancellationToken = default)
    {
        id ??= Guid.NewGuid().ToString("N")[..12];
        if (!ProjectPaths.ValidForkId(id))
            throw new ArgumentException("Fork identifiers accept letters, digits, hyphens and underscores.", nameof(id));

        return InProjectAsync(cancellationToken, async () =>
        {
            string head = await HeadAsync(cancellationToken).ConfigureAwait(false);
            if (head.Length == 0)
                throw new InvalidOperationException("Make the project's first commit before creating a fork.");
            await CheckPrivateTreeAsync(head, cancellationToken).ConfigureAwait(false);

            string parent = Path.Combine(Root, ".qwenpaw", "worktrees");
            string target = ProjectPaths.DirectoryPath(Path.Combine(parent, id), requireExists: false);
            if (Directory.Exists(target) || File.Exists(target))
                throw new IOException("That worktree path already exists.");
            Directory.CreateDirectory(parent);
            ProjectPaths.DirectoryPath(parent);
            string branch = $"fork/{id}";
            await GitAsync(["worktree", "add", "--no-track", "-b", branch, "--", target, head],
                cancellationToken).ConfigureAwait(false);
            if (!ProjectPaths.Comparer.Equals(ProjectPaths.Metadata(target), ProjectPaths.Metadata(Root)))
                throw new InvalidDataException("Git created an unexpected worktree. Inspect the repository manually.");
            return new ProjectFork(target, branch, head);
        }, mutating: true);
    }
}
