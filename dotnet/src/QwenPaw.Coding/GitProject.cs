namespace QwenPaw.Coding;

/// <summary>A trusted local checkout. Read operations never initialize, clone, fetch or switch a repository.</summary>
public sealed partial class GitProject : IDisposable
{
    // Bounded lock stripes also serialize linked worktrees that share the same Git metadata.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly HashSet<string> AgentState = new(StringComparer.OrdinalIgnoreCase)
    {
        "agent.json", "config.json", "envs.json", "settings.json", "providers.json", "channels.json", "mcp.json",
        "chats.json", "jobs.json", "skill.json", "memory_file_metadata.json", "copaw_file_metadata.json",
        "MEMORY.md", "memory", "digest", "sessions", "checkpoints", "missions", "ralph_loops", "embedding_cache",
        "browser", "dialog", "backup", "backups", "skills", "active_skills", "customized_skills", "tool_results",
        "tool_result", "logs", "credentials", "secrets", ".bootstrap_completed", ".reme_store_v1"
    };

    private readonly bool agentWorkspace;
    private readonly string authorName;
    private readonly string authorEmail;

    /// <summary>Revoke a scoped editor and release its directory handles. Ordinary checkouts own no handles.</summary>
    public void Dispose() => Turn?.Dispose();

    public GitProject(string root, string authorName = "QwenPaw", string authorEmail = "qwenpaw@localhost",
        bool agentWorkspace = false)
    {
        Root = ProjectPaths.DirectoryPath(root);
        this.agentWorkspace = agentWorkspace;
        this.authorName = Identity(authorName);
        this.authorEmail = Identity(authorEmail);
    }

    public string Root { get; }

    private static string Identity(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.Any(c => char.IsControl(c) || c is '<' or '>'))
            throw new ArgumentException("Git identity fields must be single-line names and email addresses.");
        return value.Trim();
    }

    private Task<string> GitAsync(string[] args, CancellationToken token, string? input = null, bool allowOne = false) =>
        GitRunner.RunAsync(Root, args, token, input, allowOne);

    private async Task<T> InProjectAsync<T>(CancellationToken token, Func<Task<T>> action,
        bool allowMissing = false, bool mutating = false)
    {
        token.ThrowIfCancellationRequested();
        if (Turn != null) throw new UnauthorizedAccessException("A turn project permits text editor operations only.");
        string? common = ProjectPaths.Metadata(Root);
        string key = common ?? Path.Combine(Root, ".git");
        var gate = Gates[ProjectPaths.Comparer.GetHashCode(key) & (Gates.Length - 1)];
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!ProjectPaths.Comparer.Equals(common, ProjectPaths.Metadata(Root)))
                throw new InvalidOperationException("The selected repository changed. Refresh the project.");
            if (common == null)
            {
                if (!allowMissing)
                    throw new InvalidOperationException("Select the root of a Git repository or initialize this project first.");
            }
            else
            {
                string top = (await GitAsync(["rev-parse", "--show-toplevel"], token).ConfigureAwait(false)).TrimEnd('\r', '\n');
                if (!ProjectPaths.Comparer.Equals(ProjectPaths.DirectoryPath(top), Root))
                    throw new UnauthorizedAccessException("Git resolved a different project root.");

                // A clean/smudge driver can run arbitrary programs even on status and diff.
                string filters = await GitAsync(["config", "--includes", "--name-only", "--get-regexp",
                    @"^filter\..*\.(process|clean|smudge)$"], token, allowOne: true).ConfigureAwait(false);
                if (filters.Length != 0)
                    throw new InvalidOperationException("This repository uses local Git content filters. Use the Git CLI for it.");
                if (mutating)
                    await CheckMutationPolicyAsync(common, token).ConfigureAwait(false);
            }
            return await action().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task CheckMutationPolicyAsync(string common, CancellationToken token)
    {
        string hooks = Path.Combine(common, "hooks");
        ProjectPaths.NoLink(new DirectoryInfo(hooks));
        string custom = await GitAsync(["config", "--local", "--includes", "--get", "core.hooksPath"],
            token, allowOne: true).ConfigureAwait(false);
        if (custom.Length != 0 || Directory.Exists(hooks) && Directory.EnumerateFiles(hooks)
            .Any(file => !file.EndsWith(".sample", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("This repository defines local hooks. Run the Git operation in its normal CLI.");
    }

    private async Task<string> HeadAsync(CancellationToken token) =>
        (await GitAsync(["rev-parse", "--verify", "--quiet", "HEAD"], token, allowOne: true).ConfigureAwait(false)).Trim();

    public Task<GitStatus> StatusAsync(CancellationToken cancellationToken = default) =>
        InProjectAsync(cancellationToken, () => ProjectPaths.Metadata(Root) == null
            ? Task.FromResult(new GitStatus("", [], 0, 0, false, ""))
            : ReadStatusAsync(cancellationToken), allowMissing: true);

    private async Task<GitStatus> ReadStatusAsync(CancellationToken token)
    {
        string raw = await GitAsync(["status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all",
            "--ignore-submodules=dirty", "--renames", "--"], token).ConfigureAwait(false);
        string branch = "", head = "";
        string? upstream = null;
        int ahead = 0, behind = 0;
        var changes = new List<ChangedFile>();
        string[] entries = raw.Split('\0');
        for (int i = 0; i < entries.Length; i++)
        {
            string entry = entries[i];
            if (entry.Length == 0)
                continue;
            if (entry.StartsWith("# branch.", StringComparison.Ordinal))
            {
                var parts = entry.Split(' ', 4);
                switch (parts[1])
                {
                    case "branch.oid": head = parts[2] == "(initial)" ? "" : parts[2]; break;
                    case "branch.head": branch = parts[2] == "(detached)" ? "HEAD" : parts[2]; break;
                    case "branch.upstream": upstream = parts[2]; break;
                    case "branch.ab":
                        ahead = int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
                        behind = -int.Parse(parts[3], System.Globalization.CultureInfo.InvariantCulture);
                        break;
                }
                continue;
            }
            if (entry.StartsWith("? ", StringComparison.Ordinal))
            {
                string path = entry[2..];
                if (!IsPrivate(path) && !path.EndsWith('/'))
                    changes.Add(new(path, "?", false));
                continue;
            }
            int count = entry[0] switch { '1' => 9, '2' => 10, 'u' => 11, _ => 0 };
            if (count == 0)
                throw new InvalidDataException("Unrecognized Git status entry.");
            var fields = entry.Split(' ', count);
            if (fields.Length != count || fields[1].Length != 2)
                throw new InvalidDataException("Incomplete Git status entry.");
            string? original = entry[0] == '2' ? entries[++i] : null;
            if (fields[1][0] != '.')
                changes.Add(new(fields[^1], fields[1][0].ToString(), true, original));
            if (fields[1][1] != '.')
                changes.Add(new(fields[^1], fields[1][1].ToString(), false));
        }
        return new(branch, changes, ahead, behind, true, head, upstream);
    }

    private bool IsPrivate(string path)
    {
        string[] parts = path.Split('/');
        return agentWorkspace && AgentState.Contains(parts[0]) || parts.Any(x =>
            x.Equals(".qwenpaw", StringComparison.OrdinalIgnoreCase) || x.Equals(".git", StringComparison.OrdinalIgnoreCase));
    }
}
