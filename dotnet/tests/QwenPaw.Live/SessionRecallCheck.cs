using System.Diagnostics;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

internal static class SessionRecallCheck
{
    internal static async Task<int> RunAsync(bool managed)
    {
        var root = Directory.CreateTempSubdirectory("paw-session-test-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var profile = managed ? ModelRouter.Local : ModelRouter.Codex;
            var id = "inventory-" + Random.Shared.Next(100000, 999999);
            var code = "ELM-" + Random.Shared.Next(100000, 999999);
            var past = ChatSpec.Create("default", "Map inventory", id);
            var unrelated = ChatSpec.Create("default", "Unrelated task", source: "scheduled");
            await using (var seed = new PawHost(root.FullName))
            {
                if (managed) seed.SetLocalThreads(2);
                new ScrollOptions(GenerateSummaries: false).Save(seed.Store, "default");
                seed.Store.SaveChat(past);
                seed.Store.Append(past.Id, new(Role.User, "What is the reference code for the map collection?"));
                seed.Store.Append(past.Id, new(Role.Assistant, "The reference code is " + code));
                await seed.ArchiveConversationAsync(past.Id, true);
                seed.Store.SaveChat(unrelated);
                seed.Store.Append(unrelated.Id, new(Role.User, "Out-of-scope information"));
            }

            await using var host = new PawHost(root.FullName);
            var chat = host.CreateChat("default", "Lookup", profile.Id);
            var watch = Stopwatch.StartNew();
            var run = host.StartTurn(chat.Id,
                "Use recall_history twice. First call op=sessions. Read the session_id for 'Map inventory'. " +
                "Then call op=session with that session_id. Reply with the exact reference code for the map collection " +
                "and nothing else. Do not use any other operation.", options: RunOptions.ScrollOnly(interactive: false));
            using var cancel = timeout.Token.Register(() => host.Runtime.Stop(chat.Id, run.Snapshot.Info.Id));
            var outcome = await run.Completion;
            var messages = host.Store.History(chat.Id);
            var calls = messages.SelectMany(m => m.ToolCalls ?? []).ToArray();
            var replies = messages.Where(m => m.Role == Role.Tool).ToArray();
            bool matched = calls.Length == 2 && replies.Length == 2 && calls.All(c => c.Name == "recall_history") &&
                replies.All(r => !r.IsError) && calls[0].Id == replies[0].ToolCallId && calls[1].Id == replies[1].ToolCallId &&
                Argument(calls[0], "op") == "sessions" && Argument(calls[1], "op") == "session" &&
                Argument(calls[1], "session_id") == id && replies[0].Text.Contains(id, StringComparison.Ordinal) &&
                !replies[0].Text.Contains(code, StringComparison.Ordinal) && replies[1].Text.Contains(code, StringComparison.Ordinal);
            bool scoped = messages.All(m => !m.Text.Contains(unrelated.SessionId, StringComparison.Ordinal) &&
                !m.Text.Contains("Out-of-scope information", StringComparison.Ordinal));
            bool exact = messages.LastOrDefault() is { Role: Role.Assistant } answer &&
                EvictionIndex.VisibleText(answer).Trim() == code;
            Console.WriteLine($"{profile.Name} {outcome.State} in {watch.Elapsed.TotalSeconds:F2}s. " +
                $"List then replay {matched}. Isolated {scoped}. Exact answer {exact}. Usage {outcome.Usage}.");
            if (!matched) Console.WriteLine("Operations " + string.Join(", ", calls.Select(c => Argument(c, "op"))));
            if (outcome.Error != null) Console.Error.WriteLine(outcome.Error);
            return outcome.State == RunState.Completed && matched && scoped && exact ? 0 : 1;
        }
        finally { root.Delete(true); }
    }

    private static string? Argument(ToolCall call, string key)
    {
        try
        {
            var args = JsonElement.Parse(call.Arguments);
            return args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var value) &&
                value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}
