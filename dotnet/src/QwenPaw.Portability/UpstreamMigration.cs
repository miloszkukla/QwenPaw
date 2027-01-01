using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QwenPaw.Core;
using QwenPaw.Scheduling;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Portability;

/// <summary>Builds and reviews a native profile from a read-only upstream directory.</summary>
public static partial class UpstreamMigration
{
    private sealed record SourceAgent(string Id, string Relative);
    private sealed record SourcePlan(SourceAgent[] Agents, string? Active);
    private static readonly string[] Documents =
        ["AGENTS.md", "SOUL.md", "PROFILE.md", "MEMORY.md", "HEARTBEAT.md", "CONTACTS.md", "BOOTSTRAP.md"];
    private static readonly string[] SkillRoots = ["skills", "skill", "customized_skills", "active_skills"];
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex Credentials = new(
        @"-----BEGIN [^\n]*PRIVATE KEY-----|(?:api[_-]?key|password|access[_-]?token|secret)\s*[:=]\s*\S+|Bearer\s+[a-z0-9._-]{12,}|\bsk-[a-z0-9_-]{16,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static MigrationPlan Preview(string sourceRoot, CancellationToken cancellationToken = default) =>
        Preview(sourceRoot, false, cancellationToken);

    public static MigrationPlan Preview(string sourceRoot, bool resumeScroll, CancellationToken cancellationToken)
    {
        using var stage = new Stage();
        return Prepare(Transfer.Root(sourceRoot), stage, null, resumeScroll, cancellationToken);
    }

    public static MigrationReport Apply(string sourceRoot, string destinationRoot, string reviewedFingerprint,
        CancellationToken cancellationToken = default) =>
        Apply(sourceRoot, destinationRoot, reviewedFingerprint, false, cancellationToken);

    public static MigrationReport Apply(string sourceRoot, string destinationRoot, string reviewedFingerprint,
        bool resumeScroll, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewedFingerprint);
        var source = Transfer.Root(sourceRoot);
        var destination = Transfer.Destination(destinationRoot, source);
        using var stage = new Stage(destination);
        var plan = Prepare(source, stage, reviewedFingerprint, resumeScroll, cancellationToken);
        var agents = plan.Agents;
        cancellationToken.ThrowIfCancellationRequested();
        stage.Publish(destination);
        return new MigrationReport(agents.Count, agents.Sum(a => a.Documents), agents.Sum(a => a.Skills),
            agents.Sum(a => a.Jobs), agents.Sum(a => a.Chats), agents.Sum(a => a.Messages), plan.Warnings)
        {
            KanbanCards = plan.KanbanCards,
            Missions = plan.Missions,
            CreatorProjects = plan.CreatorProjects,
            ScrollSettings = plan.ScrollSettings,
            ResumedScrollChats = plan.ResumedScrollChats,
            ResumedScrollSummaries = plan.ResumedScrollSummaries,
            SkippedScrollCheckpoints = plan.SkippedScrollCheckpoints,
            ClearedMessages = agents.Sum(a => a.ClearedMessages),
            ReplacedMessages = agents.Sum(a => a.ReplacedMessages),
            SuppressedLegacyGenerations = agents.Sum(a => a.SuppressedLegacyGenerations)
        };
    }

    private static MigrationPlan Prepare(string root, Stage stage, string? expected, bool resumeScroll, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var warnings = new List<string>
        {
            "Imported agents use the local model with tools and shell access disabled.",
            "Imported skills require review. Imported schedules are paused and have no external delivery.",
            "Provider credentials, channels, MCP configuration, scripts and external project paths are omitted."
        };
        var snapshot = new Snapshot(root);
        var source = Discover(root, snapshot, warnings);
        foreach (var agent in source.Agents) Collect(root, snapshot, agent, token);
        CollectApplications(root, snapshot, source, warnings, token);
        var histories = CollectHistories(root, snapshot, source, token);
        var captured = snapshot.Capture(stage.Scratch, token);
        var scroll = ReadScrollSettings(stage.Scratch, source, histories, warnings, token);
        // A preview produced by an older reader can include cleared or superseded messages.
        bool conversations = histories.Values.Any(h => h.Present) ||
            source.Agents.Any(a => File.Exists(Path.Combine(stage.Scratch, a.Relative, "chats.json")));
        var fingerprint = Transfer.Hash(resumeScroll
            ? JsonSerializer.SerializeToUtf8Bytes(new { Version = 5, resumeScroll, source, captured, scroll, histories })
            : conversations
            ? JsonSerializer.SerializeToUtf8Bytes(new { Version = 4, source, captured, scroll, histories })
            : histories.Values.Any(h => h.Request.Config != null)
            ? JsonSerializer.SerializeToUtf8Bytes(new { Version = 3, source, captured, scroll, histories })
            : scroll.Count == 0
            ? JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, source, captured })
            : JsonSerializer.SerializeToUtf8Bytes(new { Version = 2, source, captured, scroll }));
        var restored = resumeScroll ? new List<string>() : null;
        if (expected is not null && restored == null) Transfer.RequireFingerprint(fingerprint, expected);
        if (snapshot.Excluded.Count > 0)
            warnings.Add($"Skipped {snapshot.Excluded.Count} non-document or unsupported workspace entries.");

        var results = new List<MigrationAgent>();
        int cards, missions, projects;
        using (var store = new PawStore(stage.Content))
        using (var scheduler = new JobScheduler(Path.Combine(stage.Content, "jobs.json"),
                   (_, _) => throw new InvalidOperationException("Schedules cannot execute during migration.")))
        {
            store.SaveProvider(Transfer.Local);
            foreach (var agent in source.Agents)
            {
                token.ThrowIfCancellationRequested();
                var history = histories[agent.Id];
                PrepareHistory(root, stage.Scratch, agent, history, token);
                var result = ImportAgent(stage, agent, history, store, scheduler, warnings, restored, token);
                if (scroll.TryGetValue(agent.Id, out var settings))
                {
                    NativeScroll(settings).Save(store, agent.Id);
                    result = result with { Scroll = settings };
                }
                results.Add(result);
            }
            if (restored != null)
            {
                // Bind the actual remapped states as well as the bytes. A validation
                // fallback in either pass must not silently change the reviewed result.
                fingerprint = Transfer.Hash(JsonSerializer.SerializeToUtf8Bytes(new { fingerprint, restored }));
                if (expected != null) Transfer.RequireFingerprint(fingerprint, expected);
            }
            cards = ImportBoard(stage, store, warnings, token);
            missions = ImportMissions(stage, store, source, results, warnings, token);
            projects = ImportCreator(stage, source, warnings, token);
            var active = results.FirstOrDefault(a => a.Id == source.Active) ??
                results.FirstOrDefault(a => a.Id == "default") ?? results[0];
            store.SetSetting("active-agent", active.Id);
        }
        File.Delete(Path.Combine(stage.Content, "jobs.json.lock"));
        return new MigrationPlan(fingerprint, results, warnings)
        {
            KanbanCards = cards,
            Missions = missions,
            CreatorProjects = projects
        };
    }

    private static MigrationAgent ImportAgent(Stage stage, SourceAgent agent, HistorySource history, PawStore store,
        JobScheduler scheduler, List<string> warnings, List<string>? restored, CancellationToken token)
    {
        var root = Path.Combine(stage.Scratch, agent.Relative);
        var metadata = Path.Combine(root, "agent.json");
        var name = agent.Id;
        var description = "";
        var heartbeats = 0;
        var included = new List<string>();
        if (File.Exists(metadata))
        {
            using var config = Document(metadata);
            var entry = config.RootElement;
            if (entry.TryGetProperty("heartbeat", out var heartbeat) && heartbeat.ValueKind == JsonValueKind.Object)
                heartbeats = ImportHeartbeat(stage, heartbeat, agent.Id, scheduler, warnings);
            if (Field(entry, "id") is { } id && id != agent.Id)
                throw new InvalidDataException("Agent metadata conflicts with the selected workspace.");
            var label = Field(entry, "name");
            if (label is { Length: > 0 and <= 128 } && !label.Any(char.IsControl) && !Credentials.IsMatch(label))
                name = label;
            var text = Field(entry, "description");
            if (text is { Length: <= 100000 } && !Credentials.IsMatch(text)) description = text;
            if (Field(entry, "backend") is { } backend && backend != "qwenpaw")
                warnings.Add($"Agent {agent.Id} uses an external backend. Only its local data will be migrated.");
            included.Add("agent.json");
        }
        store.SaveAgent(new AgentProfile(agent.Id, name, description, Transfer.Local.Id,
            ToolsEnabled: false, ShellEnabled: false));
        var workspace = new WorkspaceService(Transfer.Workspace(stage.Content, agent.Id));
        workspace.InitializeAgentFiles();
        PersonaTransfer.Apply(store, stage.Content, agent.Id, restricted: true);
        var documents = 0;
        var skills = 0;
        if (Directory.Exists(root))
        {
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                         .Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                if (!relative.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith(".qwenpaw/missions/", StringComparison.Ordinal)) continue;
                var parts = relative.Split('/');
                var skill = parts.Length == 3 && SkillRoots.Contains(parts[0]);
                try
                {
                    if (new FileInfo(path).Length > (skill ? 262144 : 8388608))
                        throw new InvalidDataException("Document exceeds its import limit.");
                    var content = File.ReadAllText(path, Utf8);
                    if (Credentials.IsMatch(content)) throw new InvalidDataException("Potential credential.");
                    if (skill)
                    {
                        workspace.SaveSkill(parts[1], content);
                        skills++;
                    }
                    else
                    {
                        workspace.WriteTextAsync(relative, content, token).GetAwaiter().GetResult();
                        documents++;
                    }
                    included.Add(relative);
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or
                    UnauthorizedAccessException or InvalidOperationException)
                {
                    warnings.Add($"{agent.Id}/{relative} was skipped. Check its size, format, credentials and skill name.");
                }
            }
        }
        var jobs = heartbeats + ImportJobs(root, agent.Id, scheduler, warnings, included, token);
        var result = new ImportResult(0, 0, 0);
        var checkpoints = new LegacyScrollCheckpoints(restored, token);
        if (File.Exists(Path.Combine(root, "chats.json")) || history.Present)
        {
            ResolveChatIds(root, agent.Id, store, warnings);
            try { result = store.ImportUpstream(root, agent.Id, restored != null ? checkpoints.Restore : null); }
            catch (Exception ex) when (history.Present && history.Request.File != DefaultHistory &&
                ex is InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
            {
                throw new InvalidDataException($"Agent {agent.Id} could not import conversations using {history.Request.File}. " +
                    "Check the selected Scroll database, chat registry and transcripts.", ex);
            }
            if (history.Present) included.Add(history.Request.File);
            if (history.Wal) included.Add(history.Request.File + "-wal");
            foreach (var file in new[] { "chats.json", "transcript_catalog.db" })
                if (File.Exists(Path.Combine(root, file))) included.Add(file);
            if (Directory.Exists(Path.Combine(root, "transcripts"))) included.Add("transcripts/");
            if (Directory.Exists(Path.Combine(root, "sessions"))) included.Add("sessions/");
            if (result.Skipped > 0) warnings.Add($"Skipped {result.Skipped} duplicate conversations for {agent.Id}.");
            if (result.ClearedMessages > 0)
                warnings.Add($"Agent {agent.Id} omitted {result.ClearedMessages} messages through the last context reset.");
            if (result.ReplacedMessages > 0)
                warnings.Add($"Agent {agent.Id} omitted {result.ReplacedMessages} messages from superseded or unsuccessful replacements.");
            if (result.SuppressedLegacyGenerations > 0)
                warnings.Add($"Agent {agent.Id} omitted {result.SuppressedLegacyGenerations} older or unverified Scroll generations.");
            if (checkpoints.Resumed > 0)
                warnings.Add($"Agent {agent.Id} uses saved summaries as background in {checkpoints.Resumed} legacy " +
                    (checkpoints.Resumed == 1 ? "chat. " : "chats. ") +
                    "Review the summaries before enabling Scroll recall.");
            if (checkpoints.Skipped > 0)
                warnings.Add($"Agent {agent.Id} could not verify {checkpoints.Skipped} Scroll checkpoints. " +
                    "Those chats reopen with their full imported history.");
        }
        return new MigrationAgent(agent.Id, name, documents, skills, jobs, result.Chats, result.Messages,
            included.Order(StringComparer.Ordinal).ToArray())
        {
            ClearedMessages = result.ClearedMessages,
            ReplacedMessages = result.ReplacedMessages,
            ResumedScrollChats = checkpoints.Resumed,
            ResumedScrollSummaries = checkpoints.Resumed,
            SkippedScrollCheckpoints = checkpoints.Skipped,
            SuppressedLegacyGenerations = result.SuppressedLegacyGenerations
        };
    }

    private static JsonDocument Document(string path)
    {
        using var file = Transfer.Open(path);
        if (file.Length > Transfer.MaxManifest) throw new InvalidDataException("Configuration file is too large.");
        return JsonDocument.Parse(file, new JsonDocumentOptions { MaxDepth = 48, AllowDuplicateProperties = false });
    }

    private static string? Field(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var item) &&
        item.ValueKind == JsonValueKind.String ? item.GetString() : null;
}
