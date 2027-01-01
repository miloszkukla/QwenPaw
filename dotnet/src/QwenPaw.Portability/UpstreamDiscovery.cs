using System.Text.Json;
using QwenPaw.Workspace;

namespace QwenPaw.Portability;

public static partial class UpstreamMigration
{
    private static SourcePlan Discover(string root, Snapshot snapshot, List<string> warnings)
    {
        if (File.Exists(Path.Combine(root, "qwenpaw.db")))
            throw new InvalidDataException("Choose a Python profile. Native profiles use ProfileArchive.");
        var workspaces = Path.Combine(root, "workspaces");
        Transfer.CheckLink(workspaces);
        var config = Path.Combine(root, "config.json");
        var selected = new List<SourceAgent>();
        string? active = null;
        bool registry = false;
        bool legacyContext = false;
        snapshot.Optional("config.json");
        if (File.Exists(config))
        {
            using var document = Document(config);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Expected a root configuration object.");
            if (document.RootElement.TryGetProperty("agents", out var agents))
            {
                if (agents.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Expected an agents configuration object.");
                legacyContext = agents.TryGetProperty("running", out var running) &&
                    running.ValueKind == JsonValueKind.Object && running.TryGetProperty("light_context_config", out _);
                active = Field(agents, "active_agent");
                if (agents.TryGetProperty("profiles", out var profiles))
                {
                    registry = true;
                    if (profiles.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Expected an object of agent profiles.");
                    foreach (var profile in profiles.EnumerateObject())
                    {
                        var id = profile.Name;
                        ValidateAgentId(id);
                        if (Field(profile.Value, "id") is { } registered && registered != id)
                            throw new InvalidDataException("Agent ID and profile key disagree.");
                        var workspace = Field(profile.Value, "workspace_dir");
                        var path = Path.Combine(workspaces, id);
                        if (!string.IsNullOrWhiteSpace(workspace))
                        {
                            var proposed = Path.GetFullPath(workspace, root);
                            if (Path.GetDirectoryName(proposed) == workspaces &&
                                WorkspaceService.IsSafePackageSegment(Path.GetFileName(proposed)))
                                path = proposed;
                            else
                                warnings.Add($"Agent {id} referenced an external path. Only workspaces/{id} is considered.");
                        }
                        Transfer.CheckLink(path);
                        if (!Directory.Exists(path))
                        {
                            warnings.Add($"Missing internal workspace for {id}. This agent was skipped.");
                            continue;
                        }
                        selected.Add(new SourceAgent(id, "workspaces/" + Path.GetFileName(path)));
                    }
                }
            }
        }
        if (!registry && Directory.Exists(workspaces))
        {
            foreach (var path in Directory.EnumerateDirectories(workspaces))
            {
                Transfer.CheckLink(path);
                var id = Path.GetFileName(path);
                ValidateAgentId(id);
                selected.Add(new SourceAgent(id, "workspaces/" + id));
            }
        }
        if (selected.Count == 0 && !Directory.Exists(workspaces))
        {
            var metadata = Path.Combine(root, "agent.json");
            Transfer.CheckLink(metadata);
            if ((legacyContext && !registry) || File.Exists(metadata) || File.Exists(Path.Combine(root, "chats.json")) ||
                File.Exists(Path.Combine(root, "history.db")) || File.Exists(Path.Combine(root, "MEMORY.md")))
            {
                using var record = File.Exists(metadata) ? Document(metadata) : null;
                var id = record is null ? "default" : Field(record.RootElement, "id") ?? "default";
                ValidateAgentId(id);
                selected.Add(new SourceAgent(id, ""));
            }
        }
        if (selected.Count is 0 or > 1000)
            throw new InvalidDataException("Expected between one and 1,000 internal upstream workspaces.");
        if (selected.Select(a => a.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Count ||
            selected.Select(a => a.Relative).Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Count)
            throw new InvalidDataException("Duplicate agent or workspace reference.");
        return new SourcePlan(selected.OrderBy(a => a.Id, StringComparer.Ordinal).ToArray(), active);
    }

    private static void ValidateAgentId(string id)
    {
        if (id.Length is < 1 or > 63 || !char.IsAsciiLetterOrDigit(id[0]) ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new InvalidDataException("An upstream agent ID is not a valid native agent ID.");
    }

    private static void Collect(string root, Snapshot snapshot, SourceAgent agent, CancellationToken token)
    {
        var prefix = agent.Relative.Length == 0 ? "" : agent.Relative + "/";
        if (prefix != "") snapshot.Include(agent.Relative, directory: true);
        snapshot.Optional(prefix + "agent.json");
        snapshot.Optional(prefix + "jobs.json");
        snapshot.Optional(prefix + "chats.json");
        foreach (var name in Documents) snapshot.Optional(prefix + name);
        snapshot.Database(prefix + "history.db");
        snapshot.Database(prefix + "transcript_catalog.db");
        var transcripts = Path.Combine(root, prefix + "transcripts");
        Transfer.CheckLink(transcripts);
        if (Directory.Exists(transcripts))
        {
            snapshot.Include(prefix + "transcripts", directory: true);
            foreach (var file in Directory.EnumerateFiles(transcripts, "*.db"))
            {
                token.ThrowIfCancellationRequested();
                snapshot.Database(prefix + "transcripts/" + Path.GetFileName(file));
            }
        }

        if (File.Exists(Path.Combine(root, prefix + "chats.json")))
            snapshot.Tree(prefix + "sessions", (path, directory) =>
                WorkspaceService.IsSafePackageSegment(Path.GetFileName(path)) &&
                (directory ? !path[(prefix.Length + "sessions/".Length)..].Contains('/') :
                    path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)), token);

        foreach (var folder in new[] { "memory", "digest" })
            snapshot.Tree(prefix + folder, (path, directory) =>
                WorkspaceService.IsSafePackageSegment(Path.GetFileName(path)) &&
                (directory || path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)), token);

        foreach (var folder in SkillRoots)
        {
            var parent = prefix + folder;
            Transfer.CheckLink(Path.Combine(root, parent));
            if (!Directory.Exists(Path.Combine(root, parent))) continue;
            snapshot.Tree(parent, (path, directory) =>
            {
                var parts = path[(parent.Length + 1)..].Split('/');
                return WorkspaceService.IsSafePackageSegment(parts[0]) &&
                    (directory ? parts.Length == 1 : parts.Length == 2 && parts[1] == "SKILL.md");
            }, token);
            break;
        }
    }
}
