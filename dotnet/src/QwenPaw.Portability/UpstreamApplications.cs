using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Creator;
using QwenPaw.Kanban;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Portability;

public static partial class UpstreamMigration
{
    private static readonly string[] BoardFiles =
        ["plugins/agent-kanban/data/issues.json", "plugins/apps/agent-kanban/data/issues.json"];
    private const string CreatorRoot = "creator-runtime";

    private static void CollectApplications(string root, Snapshot snapshot, SourcePlan source, List<string> warnings,
        CancellationToken token)
    {
        var analysis = Path.Combine(root, "apps", "qwenpaw-data");
        Transfer.CheckParents(analysis);
        if (Directory.Exists(analysis))
            warnings.Add("The external Python Data engine and its connection settings remain upstream. Import local exports separately.");

        foreach (var board in BoardFiles)
        {
            Transfer.CheckParents(Path.GetDirectoryName(Path.Combine(root, board))!);
            Optional(board, 4 * 1024 * 1024);
        }

        foreach (var agent in source.Agents)
        {
            var parent = agent.Relative.Length == 0 ? ".qwenpaw/missions" : agent.Relative + "/.qwenpaw/missions";
            foreach (var path in Children(parent, "mission-*"))
            {
                Optional(path + "/task.md", 128 * 1024);
                Optional(path + "/loop_config.json", 256 * 1024);
                Optional(path + "/prd.json", 256 * 1024);
            }
        }

        foreach (var path in Children(CreatorRoot, "*"))
        {
            if (source.Agents.Length != 1 && File.Exists(Path.Combine(root, path, "project.json")))
            {
                warnings.Add("Creator projects have no agent owner. Migrate them from a single-agent profile.");
                break;
            }
            Optional(path + "/project.json", Transfer.MaxManifest);
        }

        IEnumerable<string> Children(string relative, string pattern)
        {
            var parent = Path.Combine(root, relative);
            Transfer.CheckParents(parent);
            if (!Directory.Exists(parent)) yield break;
            foreach (var path in Directory.EnumerateDirectories(parent, pattern).Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                Transfer.CheckLink(path);
                var id = Path.GetFileName(path);
                if (id.Length > 0 && char.IsAsciiLetterOrDigit(id[0]) &&
                    id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
                    yield return relative + "/" + id;
            }
        }

        void Optional(string path, int limit)
        {
            var file = new FileInfo(Path.Combine(root, path));
            Transfer.CheckLink(file.FullName);
            if (!file.Exists) return;
            if (file.Length > limit)
                throw new InvalidDataException("An upstream application record exceeds its import limit.");
            snapshot.Include(path);
        }
    }

    private static int ImportBoard(Stage stage, PawStore store, List<string> warnings, CancellationToken token)
    {
        var files = BoardFiles.Select(p => Path.Combine(stage.Scratch, p)).Where(File.Exists).ToArray();
        if (files.Length == 0) return 0;
        if (files.Length > 1)
            throw new InvalidDataException("Choose a profile with one unambiguous Agent Kanban board.");
        var preview = KanbanService.ParseUpstream(File.ReadAllText(files[0], Utf8), DateTimeOffset.UnixEpoch);
        var cards = new List<KanbanCard>();
        var agents = store.Agents().Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var unknown = 0;
        foreach (var original in preview.Cards)
        {
            token.ThrowIfCancellationRequested();
            if (Credentials.IsMatch(original.Title) || Credentials.IsMatch(original.Description)) continue;
            var card = original;
            if (card.Assignee != null && !agents.Contains(card.Assignee))
            {
                unknown++;
                card = card with
                {
                    Assignee = null,
                    Column = card.Column == KanbanColumn.Todo ? KanbanColumn.Backlog : card.Column,
                    QueuedAt = null,
                    Error = null
                };
            }
            cards.Add(card);
        }
        if (cards.Count != preview.Cards.Count)
            warnings.Add("Skipped Kanban cards containing possible credentials.");
        if (unknown > 0) warnings.Add($"Cleared {unknown} Kanban assignments to missing agents.");
        if (cards.Count > 0)
        {
            warnings.Add("Imported Kanban work requires review and explicit requeue before dispatch.");
            var json = new JsonSerializerOptions(Transfer.Json)
            {
                IgnoreReadOnlyProperties = true,
                Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
            };
            store.SetSetting("kanban:board:v1", JsonSerializer.Serialize(cards, json));
        }
        return cards.Count;
    }

    private static int ImportCreator(Stage stage, SourcePlan source, List<string> warnings, CancellationToken token)
    {
        var path = Path.Combine(stage.Scratch, CreatorRoot);
        if (!Directory.Exists(path) || source.Agents.Length != 1) return 0;
        var id = source.Agents[0].Id;
        CreatorService? creator = null;
        var count = 0;
        foreach (var project in Directory.EnumerateDirectories(path).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            using var document = Document(Path.Combine(project, "project.json"));
            var data = document.RootElement;
            if (Field(data, "project_id") != Path.GetFileName(project))
                throw new InvalidDataException("Creator project identity conflicts with its source folder.");
            var name = Field(data, "name");
            var description = Field(data, "description");
            if (string.IsNullOrWhiteSpace(description)) description = name;
            if (string.IsNullOrWhiteSpace(name) || name.Length > 160 || name.Any(char.IsControl) ||
                string.IsNullOrWhiteSpace(description) || description.Length > 16000 ||
                Credentials.IsMatch(name) || Credentials.IsMatch(description))
            {
                warnings.Add("Skipped a Creator project with an invalid brief or possible credentials.");
                continue;
            }
            var mode = Field(data, "scenario") switch
            {
                "video_edit" => CreatorMode.Editing,
                "short_drama" => CreatorMode.ShortDrama,
                _ => CreatorMode.General
            };
            creator ??= new CreatorService(Path.Combine(stage.Content, "creator", Transfer.Hash(id)),
                new WorkspaceService(Transfer.Workspace(stage.Content, id)));
            creator.CreateAsync(name, description, mode, cancellationToken: token).GetAwaiter().GetResult();
            count++;
        }
        if (count > 0)
            warnings.Add($"Imported Creator briefs for {id}. Source media, timelines and runtime files remain upstream.");
        return count;
    }
}
