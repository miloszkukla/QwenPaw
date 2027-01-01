using System.Text;
using System.Text.Json;
using QwenPaw.Workspace;

namespace QwenPaw.Portability;

public static partial class UpstreamMigration
{
    private const string DefaultHistory = "history.db";
    private sealed record HistoryRequest(string File, string? Config = null, string? Rejection = null);

    private sealed record HistorySource(HistoryRequest Request, bool Present, bool Wal)
    {
        internal void Describe(string agent, List<string> warnings)
        {
            if (Request.Rejection != null)
            {
                string alternative = Present ? "Using history.db instead." : "No workspace history.db was found.";
                warnings.Add($"Agent {agent} skipped a custom history path in {Request.Config}. " +
                    $"The db_filename field {Request.Rejection}. {alternative}");
            }
            else if (Request.File != DefaultHistory)
            {
                string status = Present ? "Using" : "Missing";
                warnings.Add($"Agent {agent} has a custom history path in {Request.Config}. " +
                    $"{status} {Request.File}. The separate history.db is ignored. Registered transcripts take precedence.");
            }
        }
    }

    private static readonly HashSet<string> ReservedHistoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "workspaces", "agents", "transcripts", "transcript_catalog", "history_archive", "qwenpaw", "inbox",
        "plugins", "apps", "creator-runtime", "memory", "digest", "skill", "active_skills", "customized_skills",
        "config", "agent", "providers", "channels", "settings", "variables", "chats", "jobs", "mcp",
        "models", "locks", "logs", "cache", "caches", "sessions", "checkpoints", "backups"
    };

    private static readonly HashSet<string> SensitiveHistoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "auth", "oauth", "oauth2", "authentication", "authorization", "login", "credentials", "credential",
        "key", "keys", "keychain", "keyring", "keystore", "cookie", "cookies", "vault", "private",
        "secret", "secrets", "token", "tokens", "passwd", "password", "passwords", "env", "envs",
        "bearer", "bearertoken", "accesstoken", "authtoken", "refreshtoken", "clientsecret", "accesskey"
    };

    // Match upstream's workspace-relative slash normalization, without expanding home directories,
    // resolving parent components or treating another workspace's storage as this agent's history.
    private static HistoryRequest HistoryPath(SourceAgent agent, string config, JsonElement profile)
    {
        var field = profile;
        foreach (var key in new[] { "running", "light_context_config", "scroll_config", "db_filename" })
            if (field.ValueKind != JsonValueKind.Object || !field.TryGetProperty(key, out field))
                return new(DefaultHistory);

        HistoryRequest Skip(string reason) => new(DefaultHistory, config, reason);
        if (field.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(field.GetString()))
            return Skip("requires a nonempty string");
        string raw = field.GetString()!;
        if (raw.Length > 2048 || raw.Any(char.IsControl) || !raw.IsNormalized(NormalizationForm.FormKC))
            return Skip("contains an invalid or ambiguous path");
        string path = raw.Trim().Replace('\\', '/');
        if (path.StartsWith('/') || path.Contains(':') || path.StartsWith('~'))
            return Skip("must be relative to this workspace");
        if (path.EndsWith('/') || path == "." || path.EndsWith("/.", StringComparison.Ordinal))
            return Skip("must name a database file");

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToArray();
        if (parts.Contains("..")) return Skip("contains parent traversal");
        path = string.Join('/', parts);
        if (path == DefaultHistory) return new(DefaultHistory, config);
        if (path.Equals(DefaultHistory, StringComparison.OrdinalIgnoreCase))
            return Skip("uses ambiguous casing for the default filename");

        string extension = Path.GetExtension(parts[^1]);
        if (extension.ToLowerInvariant() is not (".db" or ".sqlite" or ".sqlite3"))
            return Skip("requires a .db, .sqlite or .sqlite3 filename");
        parts[^1] = parts[^1][..^extension.Length];
        foreach (string part in parts)
        {
            if (part != part.Trim() || part.Any(c => !char.IsLetterOrDigit(c) && c is not ('.' or ' ' or '-' or '_')))
                return Skip("contains an invalid or ambiguous path segment");
            if (Credentials.IsMatch(part) || WorkspaceService.ContainsCredentials(part) ||
                part.Split(['.', ' ', '-', '_']).Any(SensitiveHistoryNames.Contains))
                return Skip("refers to a credential or private path");
            if (!WorkspaceService.IsSafePackageSegment(part) || !ProfileArchive.Portable(part) ||
                ReservedHistoryNames.Contains(part))
                return Skip("refers to reserved workspace storage");
        }
        try { Transfer.ValidatePath(WorkspaceFile(agent, path) + "-journal"); }
        catch (InvalidDataException) { return Skip("is not a portable database path"); }
        return new(path, config);
    }

    private static string WorkspaceFile(SourceAgent agent, string path) =>
        agent.Relative.Length == 0 ? path : agent.Relative + "/" + path;

    private static Dictionary<string, HistorySource> CollectHistories(string root, Snapshot snapshot, SourcePlan source,
        CancellationToken token)
    {
        var histories = new Dictionary<string, HistorySource>(StringComparer.Ordinal);
        VisitScrollProfiles(root, source, token, (agent, config, profile) =>
        {
            var request = HistoryPath(agent, config, profile);
            var history = InspectHistory(root, agent, request, token);
            histories.Add(agent.Id, history);
            if (history.Present) snapshot.Database(WorkspaceFile(agent, request.File));
        });
        return histories;
    }

    private static HistorySource InspectHistory(string root, SourceAgent agent, HistoryRequest request,
        CancellationToken token)
    {
        var folder = Path.Combine(root, agent.Relative);
        Transfer.CheckParents(folder);
        var parts = request.File.Split('/');
        foreach (string part in parts[..^1])
        {
            if (!HistoryEntries(folder, agent.Id, [part], token).Contains(part)) return new(request, false, false);
            folder = Path.Combine(folder, part);
            if (!Directory.Exists(folder))
                throw new InvalidDataException($"Agent {agent.Id} has a non-directory in its history path.");
        }

        string name = parts[^1];
        string[] names = [name, name + "-wal", name + "-shm", name + "-journal"];
        var entries = HistoryEntries(folder, agent.Id, names, token);
        try
        {
            foreach (var entry in entries) Transfer.RequireRegular(Path.Combine(folder, entry));
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"Agent {agent.Id} requires regular history and SQLite sidecar files with one link.", ex);
        }
        if (entries.Count > 0 && !entries.Contains(name))
            throw new InvalidDataException($"Agent {agent.Id} has SQLite history sidecars without their database.");
        if (entries.Contains(name + "-journal") && new FileInfo(Path.Combine(folder, name + "-journal")).Length != 0)
            throw new InvalidOperationException($"Close the upstream writer and finish rollback recovery for agent {agent.Id}.");
        return new(request, entries.Contains(name), entries.Contains(name + "-wal"));
    }

    private static HashSet<string> HistoryEntries(string folder, string agentId, string[] expected, CancellationToken token)
    {
        var matches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileName(entry);
            if (!expected.Contains(name.Normalize(NormalizationForm.FormKC).TrimEnd(' ', '.'), StringComparer.OrdinalIgnoreCase)) continue;
            if (!expected.Contains(name, StringComparer.Ordinal) || !matches.Add(name))
                throw new InvalidDataException($"Agent {agentId} has ambiguous spellings of a history path.");
            try { Transfer.CheckLink(entry); }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException($"Agent {agentId} has a linked history path or SQLite sidecar.", ex);
            }
        }
        return matches;
    }

    private static void PrepareHistory(string root, string scratch, SourceAgent agent, HistorySource history,
        CancellationToken token)
    {
        var path = Path.Combine(scratch, agent.Relative, history.Request.File);
        if (InspectHistory(root, agent, history.Request, token) != history ||
            history.Present != File.Exists(path) || history.Wal != File.Exists(path + "-wal"))
            throw new IOException($"The history files for agent {agent.Id} changed during review. Preview again.");
        if (!history.Present || history.Request.File == DefaultHistory) return;

        // PawStore reads history.db beside the registry. Rename only the captured copy and its paired WAL.
        string target = Path.Combine(scratch, agent.Relative, DefaultHistory);
        File.Move(path, target);
        if (history.Wal) File.Move(path + "-wal", target + "-wal");
    }
}
