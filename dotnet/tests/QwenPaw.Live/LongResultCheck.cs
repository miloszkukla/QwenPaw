using System.Diagnostics;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

internal static class LongResultCheck
{
    internal static async Task<int> RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("paw-long-result-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var watch = Stopwatch.StartNew();
            var value = "CYPRESS-" + Random.Shared.Next(100000, 999999);
            var contents = "Field notes for the June inventory.\n" +
                string.Concat(Enumerable.Repeat("Regular observation. No changes were reported.\n", 1200)) +
                "Final inventory code " + value;
            ChatSpec chat;
            ChatMessage result;
            await using (var seed = new PawHost(root.FullName))
            {
                var files = seed.Workspace("default");
                await files.WriteTextAsync("inventory.md", contents, timeout.Token);
                chat = seed.CreateChat("default", "June inventory", ModelRouter.Codex.Id);
                new ScrollOptions(GenerateSummaries: false, KeepLongToolResults: true,
                    RecallPageBytes: 65_536, ToolPreviewBytes: 1024).Save(seed.Store, "default");
                var run = seed.StartTurn(chat.Id,
                    "Call read_file exactly once for inventory.md without line limits. Do not recall any more pages. " +
                    "Reply only SAVED when you see the preview. Do not summarize the file.",
                    options: RunOptions.SelectTools(["read_file", "recall_history"]));
                using var stop = timeout.Token.Register(() => seed.Runtime.Stop(chat.Id, run.Snapshot.Info.Id));
                var outcome = await run.Completion;
                var messages = seed.Store.History(chat.Id);
                var tool = messages.Where(m => m.Role == Role.Tool).ToArray();
                if (outcome.State != RunState.Completed || tool.Length != 1 ||
                    tool[0] is not { IsError: false, ToolName: "read_file", ContextTag: ScrollContextManager.LongToolResult } ||
                    tool[0].Text != contents || messages.Any(m => m.Role != Role.Tool && m.Text.Contains(value, StringComparison.Ordinal)))
                {
                    Console.Error.WriteLine($"Initial file read failed. State {outcome.State}. Tool count {tool.Length}.");
                    return 1;
                }
                result = tool[0];
                Console.WriteLine($"Saved {result.Text.Length} characters in {watch.Elapsed.TotalSeconds:F2}s. Usage {outcome.Usage}.");
                await files.WriteTextAsync("inventory.md", "The inventory has been replaced.", timeout.Token);
            }

            await using var opened = new PawHost(root.FullName);
            var manager = new ScrollContextManager(opened.Store, chat);
            var projected = await manager.PrepareAsync(ModelRouter.Codex, "Test projection", [], cancellationToken: timeout.Token);
            if (projected.Messages.Any(m => m.Text.Contains(value, StringComparison.Ordinal)) ||
                !projected.Messages.Any(m => m.Id == result.Id && m.Text.Contains("recall_history", StringComparison.Ordinal)))
            {
                Console.Error.WriteLine("The model window did not contain a bounded recovery pointer.");
                return 1;
            }
            var replay = opened.StartTurn(chat.Id,
                $"Recover the original file from recall_history using op=recall_tool and tool_call_id={result.ToolCallId}. " +
                "Use exactly that one call. Reply only with the final inventory code at the end of the saved result.",
                options: RunOptions.ScrollOnly(interactive: false));
            using var cancel = timeout.Token.Register(() => opened.Runtime.Stop(chat.Id, replay.Snapshot.Info.Id));
            var final = await replay.Completion;
            var rows = opened.Store.Messages(chat.Id, final.Id, limit: 50).Select(r => r.Message).ToArray();
            var calls = rows.SelectMany(m => m.ToolCalls ?? []).ToArray();
            var replies = rows.Where(m => m.Role == Role.Tool).ToArray();
            bool success = calls.Length == 1 && calls[0].Name == "recall_history" &&
                JsonElement.Parse(calls[0].Arguments).GetProperty("op").GetString() == "recall_tool" &&
                JsonElement.Parse(calls[0].Arguments).GetProperty("tool_call_id").GetString() == result.ToolCallId &&
                replies.Length == 1 && !replies[0].IsError && replies[0].ToolCallId == calls[0].Id &&
                replies[0].Text.Contains(value, StringComparison.Ordinal);
            bool exact = rows.LastOrDefault() is { Role: Role.Assistant } answer && EvictionIndex.VisibleText(answer).Trim() == value;
            Console.WriteLine($"Codex {final.State} in {watch.Elapsed.TotalSeconds:F2}s total. " +
                $"Reopened and recovered {success}. Exact answer {exact}. Usage {final.Usage}.");
            return final.State == RunState.Completed && success && exact ? 0 : 1;
        }
        finally { root.Delete(true); }
    }
}
