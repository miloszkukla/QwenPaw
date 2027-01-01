using System.Text.Json;

namespace QwenPaw.Coding;

/// <summary>Per-agent defaults with explicit per-chat overrides. Only a trusted local host should bind a path.</summary>
public sealed class ProjectSelection(string workspaceRoot)
{
    private sealed class State
    {
        public bool Enabled { get; set; }
        public List<ProjectRoot> Agent { get; set; } = [];
        public Dictionary<string, List<ProjectRoot>> Chats { get; set; } = new(StringComparer.Ordinal);
    }

    private const int MaxRoots = 10;
    private const int MaxStateBytes = 2 * 1024 * 1024;
    private static readonly Lock Gate = new();
    public string WorkspaceRoot { get; } = ProjectPaths.DirectoryPath(workspaceRoot);

    public ProjectSnapshot Get(string? chatId = null, ProjectFork? fork = null)
    {
        lock (Gate)
        {
            var state = Load();
            var roots = Effective(state, chatId, out string source);
            if (fork != null)
            {
                string forkPath = ProjectPaths.DirectoryPath(fork.Path);
                string? admin = ProjectPaths.Metadata(roots[0].Path);
                if (admin == null || !ProjectPaths.Comparer.Equals(admin, ProjectPaths.Metadata(forkPath)) ||
                    !ProjectPaths.Contains(Path.Combine(roots[0].Path, ".qwenpaw", "worktrees"), forkPath))
                    throw new UnauthorizedAccessException("The selected fork does not belong to this project.");
                roots = [new(forkPath, fork.Branch), .. roots.Skip(1).Where(r => !ProjectPaths.Comparer.Equals(r.Path, forkPath))];
                source = "fork";
            }

            var projects = roots.Select(root =>
            {
                string path = ProjectPaths.DirectoryPath(root.Path, requireExists: false);
                string? nested = roots.Where(r => ProjectPaths.Contains(r.Path, path)).Select(r => r.Path)
                    .OrderByDescending(x => x.Length).FirstOrDefault();
                return new ProjectDirectory(path, root.Label, Directory.Exists(path),
                    ProjectPaths.Comparer.Equals(WorkspaceRoot, path), nested);
            }).ToArray();
            return new(projects, source, state.Enabled);
        }
    }

    public GitProject Open(string? chatId = null, ProjectFork? fork = null,
        Func<string, bool>? isWorkspacePathProtected = null)
    {
        var primary = Get(chatId, fork).Primary;
        return new GitProject(primary.Path, agentWorkspace: primary.IsWorkspace)
        {
            EditorWorkspaceRoot = WorkspaceRoot,
            EditorChatId = chatId,
            EditorProtectedPath = isWorkspacePathProtected,
            EditorStillSelected = () => ProjectPaths.Comparer.Equals(Get(chatId, fork).Primary.Path, primary.Path)
        };
    }

    /// <summary>Open an explicitly authorized editor without consulting saved selections. Dispose it to revoke access.</summary>
    public GitProject OpenForTurn(string directory, string profileRoot, Func<string, bool> isWorkspacePathProtected,
        Func<bool> stillSelected)
    {
        ArgumentNullException.ThrowIfNull(isWorkspacePathProtected);
        ArgumentNullException.ThrowIfNull(stillSelected);
        var turn = new ProjectTurn(directory, profileRoot, WorkspaceRoot, isWorkspacePathProtected, stillSelected);
        try { return new GitProject(turn.Root) { EditorWorkspaceRoot = WorkspaceRoot, Turn = turn }; }
        catch { turn.Dispose(); throw; }
    }

    public void SetEnabled(bool enabled)
    {
        lock (Gate)
        {
            var state = Load();
            if (state.Enabled == enabled)
                return;
            state.Enabled = enabled;
            Save(state);
        }
    }

    public void Select(string path, string? label = null, string? chatId = null)
    {
        lock (Gate)
        {
            var state = Load();
            string selected = ProjectPaths.DirectoryPath(path);
            var prior = Effective(state, chatId, out string source);
            if (source == "workspace_fallback" || chatId != null && source != "session")
                prior = [];
            string? oldLabel = prior.FirstOrDefault(x => ProjectPaths.Comparer.Equals(x.Path, selected))?.Label;
            var ordered = new List<ProjectRoot> { new(selected, Label(label ?? oldLabel)) };
            ordered.AddRange(prior.Where(x => !ProjectPaths.Comparer.Equals(x.Path, selected)).Take(MaxRoots - 1));
            Set(state, chatId, ordered);
        }
    }

    public void SetProjects(IEnumerable<ProjectRoot> projects, string? chatId = null)
    {
        var roots = new List<ProjectRoot>();
        var paths = new HashSet<string>(ProjectPaths.Comparer);
        foreach (var project in projects)
        {
            string path = ProjectPaths.DirectoryPath(project.Path);
            if (paths.Add(path))
                roots.Add(new(path, Label(project.Label)));
            if (roots.Count > MaxRoots)
                throw new ArgumentException("Select at most ten projects.", nameof(projects));
        }
        if (roots.Count == 0)
            throw new ArgumentException("Select at least one project or call Clear.", nameof(projects));
        lock (Gate)
            Set(Load(), chatId, roots);
    }

    public void Clear(string? chatId = null)
    {
        lock (Gate)
            Set(Load(), chatId, []);
    }

    private void Set(State state, string? chatId, List<ProjectRoot> roots)
    {
        CheckId(chatId);
        if (chatId == null)
            state.Agent = roots;
        else if (roots.Count == 0)
            state.Chats.Remove(chatId);
        else
            state.Chats[chatId] = roots;
        Save(state);
    }

    private List<ProjectRoot> Effective(State state, string? chatId, out string source)
    {
        CheckId(chatId);
        if (chatId != null && state.Chats.TryGetValue(chatId, out var units))
        {
            source = "session";
            return units;
        }
        if (state.Agent.Count != 0)
        {
            source = chatId == null ? "agent" : "inherited";
            return state.Agent;
        }
        source = "workspace_fallback";
        return [new(WorkspaceRoot)];
    }

    private static string? Label(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return null;
        label = label.Trim();
        if (label.Length > 50 || label.Any(char.IsControl))
            throw new ArgumentException("Project labels must fit on one line of at most 50 characters.", nameof(label));
        return label;
    }

    private static void CheckId(string? chatId)
    {
        if (chatId != null && (string.IsNullOrWhiteSpace(chatId) || chatId.Length > 256 || chatId.Any(char.IsControl)))
            throw new ArgumentException("Choose a nonempty chat identifier of at most 256 characters.", nameof(chatId));
    }

    private FileInfo Storage()
    {
        ProjectPaths.DirectoryPath(WorkspaceRoot);
        var parent = new DirectoryInfo(Path.Combine(WorkspaceRoot, ".qwenpaw"));
        ProjectPaths.NoLink(parent);
        var file = new FileInfo(Path.Combine(parent.FullName, "projects.json"));
        ProjectPaths.NoLink(file);
        if (File.Exists(parent.FullName) || Directory.Exists(file.FullName))
            throw new InvalidDataException("A file or directory blocks the project settings location.");
        return file;
    }

    private State Load()
    {
        var file = Storage();
        if (!file.Exists)
            return new();
        if (file.Length is <= 0 or > MaxStateBytes)
            throw new InvalidDataException("Invalid project settings size.");
        try
        {
            var state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(file.FullName),
                new JsonSerializerOptions { AllowDuplicateProperties = false });
            if (state?.Agent == null || state.Chats == null || state.Agent.Count > MaxRoots ||
                state.Chats.Values.Any(roots => roots == null || roots.Count is 0 or > MaxRoots) ||
                state.Agent.Concat(state.Chats.Values.SelectMany(x => x)).Any(x => string.IsNullOrWhiteSpace(x?.Path)))
                throw new InvalidDataException("Invalid project settings.");
            return state;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Project settings contain invalid JSON.", ex);
        }
    }

    private void Save(State state)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state);
        if (bytes.Length > MaxStateBytes)
            throw new InvalidOperationException("The agent's project settings exceed 2 MiB.");
        var file = Storage();
        Directory.CreateDirectory(file.DirectoryName!);
        string temporary = Path.Combine(file.DirectoryName!, $"{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, file.FullName, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
