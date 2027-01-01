using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace QwenPaw.AgentImport;

internal static partial class QoderReader
{
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 32 };

    private sealed record HistoryItem(string? Title, DateTimeOffset? Updated, bool Quest);
    private sealed record QuestItem(string? Title, string? TaskId);

    private sealed class Index
    {
        public Dictionary<string, HistoryItem> History { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, QuestItem> Quests { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Archived { get; } = new(StringComparer.Ordinal);

        public void Load(ImportScan scan, SqliteConnection db)
        {
            using var command = db.CreateCommand();
            // Exclude views, virtual tables and generated columns before evaluating any source values.
            command.CommandText = """
                SELECT 1 FROM pragma_table_list
                WHERE schema='main' AND name='ItemTable' AND type='table'
                  AND (SELECT count(*) FROM pragma_table_xinfo('ItemTable')
                       WHERE hidden=0 AND name IN ('key','value'))=2
                LIMIT 1
                """;
            if (command.ExecuteScalar() is null)
            {
                scan.Warn("Skipped an unsupported Qoder history index.");
                return;
            }

            command.CommandText = """
                SELECT key, value FROM main.ItemTable
                WHERE typeof(key)='text' AND length(cast(key AS blob)) BETWEEN 1 AND 512
                  AND (key GLOB 'lingma.chat.localHistory.*' OR
                       key IN ('aicoding.questTaskListSnapshot', 'aicoding.questArchivedTaskList'))
                  AND typeof(value)='text' AND length(cast(value AS blob)) BETWEEN 1 AND 2097152
                LIMIT 1025
                """;
            using var reader = command.ExecuteReader();
            int rows = 0, characters = 0, items = 0;
            while (reader.Read())
            {
                scan.Token.ThrowIfCancellationRequested();
                string key = reader.GetString(0);
                string json = reader.GetString(1);
                if (++rows > 1024 || (characters += json.Length) > 8 << 20)
                {
                    scan.Warn("Reached the Qoder history index limit.");
                    break;
                }
                try
                {
                    using var document = JsonDocument.Parse(json, Strict);
                    var root = document.RootElement;
                    bool quest = key == "aicoding.questTaskListSnapshot";
                    if (!quest && root.ValueKind != JsonValueKind.Array) continue;
                    foreach (var item in quest ? Descendants(root) : root.EnumerateArray())
                    {
                        if (++items > 50_000)
                        {
                            scan.Warn("Reached the Qoder history item limit.");
                            return;
                        }
                        if ((items & 255) == 0) scan.Token.ThrowIfCancellationRequested();
                        if (quest) AddQuest(item);
                        else if (key == "aicoding.questArchivedTaskList")
                        {
                            if (StringValue(item) is { } taskId && ValidId(taskId)) Archived.Add(taskId);
                        }
                        else if (key.StartsWith("lingma.chat.localHistory.", StringComparison.Ordinal))
                            AddHistory(item, key.EndsWith(".quest", StringComparison.Ordinal));
                    }
                }
                catch (JsonException)
                {
                    scan.Warn("Ignored a malformed Qoder history entry.");
                }
            }
        }

        private void AddHistory(JsonElement item, bool quest)
        {
            string? id = Text(item, "sessionId") ?? Text(item, "id");
            if (id == null || !ValidId(id)) return;
            var at = Timestamp(Field(item, "timestamp"));
            if (History.TryGetValue(id, out var current))
            {
                int rank = Nullable.Compare(at, current.Updated);
                if (rank < 0 || rank == 0 && current.Quest && !quest) return;
            }
            History[id] = new(Title(Text(item, "title")), at, quest);
        }

        private void AddQuest(JsonElement item)
        {
            if (Text(item, "executionSessionId") is not { } id || !ValidId(id)) return;
            string? task = Text(item, "id") ?? Text(item, "taskId");
            Quests[id] = new(Title(Text(item, "name")) ?? Title(Text(item, "title")),
                ValidId(task) ? task : null);
        }

        private static IEnumerable<JsonElement> Descendants(JsonElement root)
        {
            yield return root;
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var child in root.EnumerateObject())
                    foreach (var item in Descendants(child.Value))
                        yield return item;
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in root.EnumerateArray())
                    foreach (var item in Descendants(child))
                        yield return item;
            }
        }
    }
}
