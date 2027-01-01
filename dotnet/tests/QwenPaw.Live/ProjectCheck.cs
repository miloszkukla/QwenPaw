using System.Diagnostics;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Scroll;

internal static class ProjectCheck
{
    internal static async Task<int> RunAsync(bool managed)
    {
        var root = Directory.CreateTempSubdirectory("paw-project-check-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var token = timeout.Token;
            var model = managed ? ModelRouter.Local : ModelRouter.Codex;
            var code = "ALDER-" + Random.Shared.Next(100000, 999999);
            var project = root.CreateSubdirectory("Map inventory");
            string file = Path.Combine(project.FullName, "inventory.md");
            string content = $"Exhibit code: {code}\r\nReview: pending\r\n";
            await File.WriteAllTextAsync(file, content, new UTF8Encoding(true), token);
            await using var host = new PawHost(root.CreateSubdirectory("profile").FullName);
            if (managed) host.SetLocalThreads(2);
            var chat = host.CreateChat("default", "Project files", model.Id);
            using var grant = host.OpenProject(chat.AgentId, project.FullName);
            var watch = Stopwatch.StartNew();
            var run = host.StartProjectTurn(grant, chat.Id,
                "Call project_read with path inventory.md. Then call project_replace on inventory.md using the exact " +
                "snapshot from your read, old_text set to pending and new_text set to verified. Do not call other tools. " +
                "After a successful replacement, reply with the exact exhibit code from the file and nothing else.");
            using var cancel = token.Register(() => host.Runtime.Stop(chat.Id, run.Snapshot.Info.Id));
            var seen = new HashSet<string>();
            int approved = 0;
            await foreach (var frame in run.WatchAsync(token))
            {
                if (frame.Approval is not { } review || !seen.Add(review.Id)) continue;
                var args = JsonElement.Parse(review.Call.Arguments);
                bool permit = review.LocalOnly && review.ChatId == chat.Id &&
                    review.Warning?.Contains(project.FullName.Replace(@"\", @"\\"), StringComparison.Ordinal) == true &&
                    args.GetProperty("path").GetString() == "inventory.md" &&
                    (approved == 0 && review.Call.Name == "project_read" ||
                     approved == 1 && review.Call.Name == "project_replace" &&
                     args.GetProperty("old_text").GetString() == "pending" && args.GetProperty("new_text").GetString() == "verified" &&
                     host.Store.History(chat.Id).LastOrDefault(m => m.Role == Role.Tool) is
                         { ToolName: "project_read", IsError: false } read &&
                     args.GetProperty("snapshot").GetString() == JsonElement.Parse(read.Text).GetProperty("snapshot").GetString());
                if (host.Tasks.Decide(review, permit) && permit) approved++;
            }
            var result = await run.Completion;
            var transcript = host.Store.History(chat.Id);
            var tools = transcript.Where(m => m.Role == Role.Tool).ToArray();
            bool matched = approved == 2 && seen.Count == 2 && tools.Length == 2 && tools.All(m => !m.IsError) &&
                tools[0].ToolName == "project_read" && tools[1].ToolName == "project_replace";
            byte[] written = await File.ReadAllBytesAsync(file, token);
            bool edited = written.AsSpan().StartsWith(Encoding.UTF8.Preamble) &&
                Encoding.UTF8.GetString(written, 3, written.Length - 3) == content.Replace("pending", "verified");
            bool exact = transcript.LastOrDefault() is { Role: Role.Assistant } answer &&
                EvictionIndex.VisibleText(answer).Trim() == code;
            Console.WriteLine($"{model.Name} {result.State} in {watch.Elapsed.TotalSeconds:F2}s. " +
                $"Approved read and edit {matched}. Exact bytes {edited}. Exact answer {exact}. Usage {result.Usage}.");
            if (!matched)
            {
                Console.WriteLine($"Reviewed {seen.Count} and approved {approved}.");
                foreach (var call in transcript.SelectMany(m => m.ToolCalls ?? []))
                {
                    var resultRow = tools.SingleOrDefault(t => t.ToolCallId == call.Id);
                    Console.WriteLine($"{call.Name} · success {resultRow?.IsError == false}");
                    if (call.Name != "project_replace" || resultRow?.IsError == false) continue;
                    var original = tools.FirstOrDefault(t => t.ToolName == "project_read" && !t.IsError);
                    if (original == null) continue;
                    var args = JsonElement.Parse(call.Arguments);
                    var snapshot = JsonElement.Parse(original.Text).GetProperty("snapshot").GetString();
                    string? Field(string key) => args.ValueKind == JsonValueKind.Object &&
                        args.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                    var oldText = Field("old_text");
                    var newText = Field("new_text");
                    var normalized = content.Replace("\r\n", "\n");
                    var equivalent = !string.IsNullOrEmpty(oldText) && newText != null &&
                        normalized.Replace(oldText, newText) == normalized.Replace("pending", "verified");
                    Console.WriteLine($"Exact path {Field("path") == "inventory.md"}, snapshot {Field("snapshot") == snapshot}, " +
                        $"old text {oldText == "pending"}, new text {newText == "verified"}. Equivalent edit {equivalent}.");
                }
            }
            if (result.Error != null) Console.Error.WriteLine(result.Error);
            return result.State == RunState.Completed && matched && edited && exact ? 0 : 1;
        }
        finally { root.Delete(true); }
    }
}
