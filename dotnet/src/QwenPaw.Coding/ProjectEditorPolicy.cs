using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace QwenPaw.Coding;

public sealed partial class GitProject
{
    internal ProjectTurn? Turn { get; init; }
    internal string? EditorWorkspaceRoot { get; init; }
    internal string? EditorChatId { get; init; }
    internal Func<string, bool>? EditorProtectedPath { get; init; }
    internal Func<bool>? EditorStillSelected { get; init; }

    private string? EditorMetadata() => Turn == null ? ProjectPaths.Metadata(Root) : Turn.CheckedMetadata();

    internal static void CheckTurnPart(string part) => EditorPolicy.CheckPart(part);

    private sealed class EditorPolicy
    {
        private static readonly HashSet<string> SensitiveNames = new(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".qwenpaw", ".ssh", ".aws", ".azure", ".gnupg", ".netrc", "_netrc", ".npmrc", ".pypirc",
            ".git-credentials", ".docker", ".kube", ".gcloud", "credentials", "credentials.json", "secrets",
            "secrets.json", "keys.json", "cookies.txt", "cookies.json", "auth.json", "authorized_keys", "known_hosts",
            "id_rsa", "id_dsa", "id_ed25519", "id_ecdsa", "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"
        };

        private static readonly Regex Confidential = new(
            @"(?:^|[-_.])env(?:$|[-_.])|\.(?:pem|pfx|p12|key|jks|keystore|kdbx|sqlite[3]?|db)(?:$|[-.])" +
            @"|^(?:COM|LPT)[0-9¹²³](?:$|\.)|(?:^|[-_.])(?:credentials?|secrets?|tokens?|passwords?|api[-_]?keys?|private[-_]?keys?)(?:\.(?:json|ya?ml|toml|ini|txt|xml|cfg|conf))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        private static readonly Regex WorkspacePrivate = new(
            @"(?:^|[-_.])(?:credentials?|secrets?|tokens?|passwords?|api[-_]?keys?|private[-_]?keys?)(?:$|[-_.])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        private static readonly HashSet<string> PrivateWorkspaceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "mem_session", "mem_metadata", "plugin-state", "appsettings", "appsettings.json", "cookies",
            "sessions", "checkpoints", "backups", "skills", "logs", "agent.json", "config.json", "settings.json",
            "providers.json", "channels.json", "envs.json", "mcp.json", "jobs.json", "chats.json", "skill.json"
        };

        private readonly GitProject project;
        private readonly string? workspaceBase;
        internal EditorScope Scope { get; }

        internal EditorPolicy(GitProject project, string? common)
        {
            this.project = project;
            var root = project.Root;

            // A managed fork can live inside .qwenpaw only if its reciprocal worktree
            // pointers prove that it belongs to the surrounding project.
            var selected = new DirectoryInfo(root);
            var owner = common is null ? null : Path.GetDirectoryName(common);
            var managed = ProjectPaths.Comparer.Equals(selected.Parent?.Name, "worktrees") &&
                ProjectPaths.Comparer.Equals(selected.Parent?.Parent?.Name, ".qwenpaw");
            if (managed && (!ProjectPaths.ValidForkId(selected.Name) ||
                !ProjectPaths.Comparer.Equals(selected.Parent!.Parent!.Parent?.FullName, owner)))
                throw Denied();
            string logical = managed ? owner! : root;
            var workspace = project.EditorWorkspaceRoot ?? (project.agentWorkspace ? logical : null);
            Scope = new(root, common, workspace, project.EditorChatId, project.Turn?.Id);
            for (var dir = new DirectoryInfo(logical); dir is not null; dir = dir.Parent)
            {
                if (ProjectPaths.Comparer.Equals(dir.FullName, workspace))
                    break;
                if (SensitiveNames.Contains(dir.Name))
                    throw Denied();
            }

            if (workspace == null)
                return;
            workspaceBase = ProjectPaths.Comparer.Equals(workspace, root) ? "" :
                InWorkspace(workspace, logical) ?? (owner == null ? null : InWorkspace(workspace, owner));
            if (workspaceBase is { Length: > 0 })
                CheckWorkspace(workspaceBase);
        }

        private static string? InWorkspace(string workspace, string path)
        {
            if (ProjectPaths.Comparer.Equals(workspace, path))
                return "";
            return ProjectPaths.Contains(workspace, path)
                ? Path.GetRelativePath(workspace, path).Replace(Path.DirectorySeparatorChar, '/')
                : null;
        }

        internal void CheckSelection()
        {
            if (project.EditorStillSelected?.Invoke() == false ||
                !ProjectPaths.Comparer.Equals(Scope.Metadata, project.EditorMetadata()))
                throw new ProjectFileConflictException();
        }

        internal void Check(string path, bool directory)
        {
            if (directory && path.Length == 0)
                return;
            if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.Count(c => c == '/') >= 64 ||
                Path.IsPathRooted(path) || project.IsPrivate(path))
                throw Denied();
            foreach (var part in path.Split('/'))
                CheckPart(part);
            project.Turn?.CheckPath(path);
            if (workspaceBase != null)
                CheckWorkspace(workspaceBase.Length == 0 ? path : workspaceBase + "/" + path);
            else if (Scope.Workspace is { } workspace)
            {
                var full = Path.Combine(Scope.Root, path);
                if (ProjectPaths.Comparer.Equals(workspace, full) || ProjectPaths.Contains(workspace, full))
                    throw Denied(); // A broad project must not accidentally expose a nested agent workspace.
            }
            ProjectPaths.FilePath(Scope.Root, path, directory);
        }

        private void CheckWorkspace(string path)
        {
            var parts = path.Split('/');
            if (path.Length > 4096 || parts.Length > 100)
                throw Denied();
            for (var index = 0; index < parts.Length; index++)
            {
                var part = parts[index];
                CheckPart(part);
                if (part[0] is '.' or '~' || HasPrivatePrefix(part, PrivateWorkspaceNames) ||
                    index == 0 && HasPrivatePrefix(part, AgentState) || WorkspacePrivate.IsMatch(part))
                    throw Denied();
            }
            if (project.EditorProtectedPath?.Invoke(path) == true)
                throw Denied();
        }

        internal static void CheckPart(string part)
        {
            if (part.Length is 0 or > 255 || part is "." or ".." || part[^1] is ' ' or '.' ||
                part.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
                part.StartsWith(".qwenpaw-edit-", StringComparison.OrdinalIgnoreCase) ||
                (OperatingSystem.IsWindows() && part.Contains('~')))
                throw Denied();
            for (var index = 0; index < part.Length;)
            {
                if (!Rune.TryGetRuneAt(part, index, out var rune) ||
                    Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
                    throw Denied();
                index += rune.Utf16SequenceLength;
            }
            if (HasPrivatePrefix(part, SensitiveNames) || Confidential.IsMatch(part))
                throw Denied();
        }

        private static bool HasPrivatePrefix(string part, HashSet<string> names)
        {
            // Keep each backup suffix from exposing a protected name such as agent.json.bak.
            while (true)
            {
                if (names.Contains(part.TrimEnd()))
                    return true;
                var separator = part.LastIndexOf('.');
                if (separator <= 0)
                    return false;
                part = part[..separator];
            }
        }

        private static UnauthorizedAccessException Denied() =>
            new("Choose a local project path outside links, metadata and protected workspace files.");
    }
}
