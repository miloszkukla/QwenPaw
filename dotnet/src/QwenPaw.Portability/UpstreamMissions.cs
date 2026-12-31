using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Loops;
using QwenPaw.Storage;

namespace QwenPaw.Portability;

public static partial class UpstreamMigration
{
    private static int ImportMissions(Stage stage, PawStore store, SourcePlan source, List<MigrationAgent> results,
        List<string> warnings, CancellationToken token)
    {
        var count = 0;
        var loops = new LoopService(store);
        foreach (var agent in source.Agents)
        {
            var root = Path.Combine(stage.Scratch, agent.Relative);
            var parent = Path.Combine(root, ".qwenpaw", "missions");
            if (!Directory.Exists(parent)) continue;
            var files = new List<string>();
            var chats = 0;
            foreach (var directory in Directory.EnumerateDirectories(parent).Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var task = Path.Combine(directory, "task.md");
                var prd = Path.Combine(directory, "prd.json");
                var config = Path.Combine(directory, "loop_config.json");
                if (!File.Exists(task) || !File.Exists(prd))
                {
                    warnings.Add($"Skipped an incomplete mission for {agent.Id}.");
                    continue;
                }

                var objective = File.ReadAllText(task, Utf8).Trim();
                using var settings = File.Exists(config) ? Document(config) : null;
                var entry = settings?.RootElement ?? default;
                var instructions = Field(entry, "verification_instructions");
                var budget = new LoopBudget(Math.Clamp(Integer(entry, "max_iterations", 20), 1, 100),
                    MaxRetriesPerStory: Math.Clamp(Integer(entry, "max_retries_per_story", 3), 0, 10));
                var plan = ReadPlan(prd);
                if (objective.Length is 0 or > 32000 || instructions is { Length: > 4000 } ||
                    Credentials.IsMatch(objective) || Credentials.IsMatch(instructions ?? "") ||
                    plan.Stories.Any(story => Credentials.IsMatch(story.Title) ||
                        Credentials.IsMatch(story.Description ?? "") || story.AcceptanceCriteria.Any(Credentials.IsMatch)))
                {
                    warnings.Add($"Skipped an invalid or potentially sensitive mission for {agent.Id}.");
                    continue;
                }

                var chat = ChatSpec.Create(agent.Id, $"Mission {Path.GetFileName(directory)}", source: "mission-import");
                store.SaveChat(chat);
                loops.CreateMission(chat.Id, objective, plan.Stories, instructions, budget);
                files.AddRange(Directory.EnumerateFiles(directory)
                    .Select(file => Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/')));
                chats++;
            }
            if (chats == 0) continue;
            var index = results.FindIndex(result => result.Id == agent.Id);
            var result = results[index];
            results[index] = result with
            {
                Chats = result.Chats + chats,
                Files = result.Files.Concat(files).Order(StringComparer.Ordinal).ToArray()
            };
            count += chats;
        }
        if (count > 0)
            warnings.Add("Imported mission plans require confirmation in new chats. Commands, paths and prior verdicts were omitted.");
        return count;
    }

    private static MissionPlan ReadPlan(string path)
    {
        using var document = Document(path);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("userStories", out var stories) ||
            stories.ValueKind != JsonValueKind.Array || stories.GetArrayLength() is 0 or > 100)
            throw new InvalidDataException("Invalid mission plan.");

        // Preserve the story specification only. The original worker's verdicts and command
        // configuration cannot count as verification of the new workspace.
        var userStories = stories.EnumerateArray().Select(story =>
        {
            if (story.ValueKind != JsonValueKind.Object || !story.TryGetProperty("acceptanceCriteria", out var criteria))
                throw new InvalidDataException("Missing mission acceptance criteria.");
            return new
            {
                id = Field(story, "id"),
                title = Field(story, "title"),
                description = Field(story, "description"),
                acceptanceCriteria = criteria,
                priority = Integer(story, "priority", 1),
                dependsOn = story.TryGetProperty("dependsOn", out var deps) ? deps : (JsonElement?)null
            };
        });
        return LoopPrompts.ParsePlan(JsonSerializer.Serialize(new { userStories }));
    }

    private static int Integer(JsonElement source, string key, int fallback) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(key, out var item) &&
        item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var result) ? result : fallback;
}
