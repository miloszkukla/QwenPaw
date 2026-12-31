using System.Diagnostics;
using QwenPaw.Core;
using QwenPaw.Decisions;
using QwenPaw.Host;
using QwenPaw.Scroll;
using QwenPaw.Storage;

internal static class DecisionSmoke
{
    internal static async Task<int> RunAsync(string endpoint, string alias)
    {
        var key = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("QWENPAW_TEST_DECISION_KEY"))
            ? null : "QWENPAW_TEST_DECISION_KEY";
        using var client = new DecisionClient(new(alias, endpoint, key, ReviewEnabled: true, CompactionEnabled: true,
            ReviewTimeoutSeconds: 300, CompactionTimeoutSeconds: 300, DropThreshold: 1, PreviewChars: 100));
        return await CheckAsync(client);
    }

    internal static async Task<int> RunManagedAsync()
    {
        var temp = Directory.CreateTempSubdirectory("paw-managed-");
        try
        {
            await using var host = new PawHost(temp.FullName);
            host.SetLocalThreads(2);
            host.SaveDecisionModel("default", PawHost.ManagedDecisionDefaults with
            {
                ReviewEnabled = true, CompactionEnabled = true, DropThreshold = 1, PreviewChars = 100
            });
            using var client = host.OpenDecisionClient("default")!;
            if (host.Models.IsPiccoloRunning) return 1;
            var result = await CheckAsync(client);
            if (!host.Models.IsPiccoloRunning || host.Models.IsRunning) return 1;
            await host.Models.StopPiccoloAsync();
            return host.Models.IsPiccoloRunning ? 1 : result;
        }
        finally { temp.Delete(true); }
    }

    // Use the full probability interval to test the preview and recovery path deterministically.
    private static async Task<int> CheckAsync(DecisionClient client)
    {
        var timer = Stopwatch.StartNew();
        var review = await client.ReviewAsync(new("read", "read_file", """{"file_path":"reports/weekly.csv"}"""), true);
        Console.WriteLine($"Review {review.Status} · impact {review.Impact} · approval {review.RequiresApproval} · " +
            $"{review.Usage?.InputTokens} tokens · {timer.Elapsed.TotalSeconds:F2}s");
        if (review.Status != DecisionStatus.Completed || review.Usage?.InputTokens is not > 0 || !review.RequiresApproval)
            return 1;

        var temp = Directory.CreateTempSubdirectory("paw-decision-");
        try
        {
            var profile = new ProviderProfile("test", "Test", ProviderKind.OpenAI, "http://localhost", "model",
                ContextSize: 2048, MaxTokens: 256);
            var chat = ChatSpec.Create("main");
            string code = Guid.NewGuid().ToString("N");
            var text = string.Concat(Enumerable.Repeat("Public weather report from May. ", 155)) + code +
                string.Concat(Enumerable.Repeat(" No change in conditions.", 156));
            timer.Restart();
            using (var store = new PawStore(temp.FullName))
            {
                store.SaveProvider(profile);
                store.SaveAgent(new("main", "Main", "", profile.Id));
                store.SaveChat(chat);
                store.Append(chat.Id, new(Role.User, "Read my notes."));
                for (int i = 0; i < 6; i++)
                {
                    store.Append(chat.Id, new(Role.Assistant, "", [new($"call-{i}", "read_file", "{}")]));
                    store.Append(chat.Id, new(Role.Tool, i == 0 ? text : $"Current report {i}",
                        ToolCallId: $"call-{i}", ToolName: "read_file"));
                }
                store.Append(chat.Id, new(Role.Assistant, "Reviewed."));
                store.Append(chat.Id, new(Role.User, "Which recent reports should I read?"));
                DecisionSelection? receipt = null;
                var manager = new ScrollContextManager(store, chat)
                {
                    DecisionModel = client, SelectionCompleted = result => receipt = result
                };
                var window = await manager.PrepareAsync(profile, "", []);
                Console.WriteLine($"Selection {receipt?.Status} · {receipt?.Previews.Count} preview(s) · " +
                    $"{receipt?.Usage?.InputTokens} tokens · {timer.Elapsed.TotalSeconds:F2}s");
                if (receipt?.Status != DecisionStatus.Completed || receipt.Usage?.InputTokens is not > 0 ||
                    receipt.Previews.Count != 1 || window.Messages.Any(m => m.Text.Contains(code)) ||
                    !window.Messages.Any(m => m.ToolCallId == "call-0" && m.ContextTag == "decision_compacted"))
                    return 1;
            }
            using var reopened = new PawStore(temp.FullName);
            var restored = new ScrollContextManager(reopened, chat);
            var replay = restored.Recall.Read(new("recall_tool", ToolCallId: "call-0", Seq: 3));
            if (!replay.Text.Contains(text, StringComparison.Ordinal)) return 1;
            Console.WriteLine("PASS · mandatory approval preserved · full evidence recovered after restart");
            return 0;
        }
        finally { temp.Delete(true); }
    }
}
