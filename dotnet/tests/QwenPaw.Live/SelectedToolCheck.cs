using System.Diagnostics;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

internal static class SelectedToolCheck
{
    internal static async Task<int> RunAsync(bool managed)
    {
        var root = Directory.CreateTempSubdirectory("paw-tool-test-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            await using var host = new PawHost(root.FullName);
            if (managed) host.SetLocalThreads(2);
            var profile = managed ? ModelRouter.Local : ModelRouter.Codex;
            var chat = host.CreateChat("default", providerId: profile.Id);
            var code = "CEDAR-" + Random.Shared.Next(100000, 999999);
            await host.Workspace(chat.AgentId).WriteTextAsync("ticket.md", code, timeout.Token);
            int tokens = ToolSelection.Estimate(host.SelectableTools(chat.AgentId).Single(t => t.Name == "read_file"));
            var watch = Stopwatch.StartNew();
            var run = host.StartTurn(chat.Id,
                "Call read_file once with file_path=\"ticket.md\". Reply with the exact code from that file and nothing else.",
                options: RunOptions.SelectTools(["read_file"], interactive: false));
            using var cancel = timeout.Token.Register(() => host.Runtime.Stop(chat.Id, run.Snapshot.Info.Id));
            var outcome = await run.Completion;
            var history = host.Store.History(chat.Id);
            var calls = history.Where(m => m.Role == Role.Tool).ToArray();
            bool evidence = calls is [{ ToolName: "read_file", IsError: false }] &&
                calls[0].Text.Contains(code, StringComparison.Ordinal);
            bool exact = history.LastOrDefault() is { Role: Role.Assistant } answer &&
                EvictionIndex.VisibleText(answer).Trim() == code;
            Console.WriteLine($"{profile.Name} {outcome.State} in {watch.Elapsed.TotalSeconds:F2}s. " +
                $"Tool estimate {tokens}. One successful read {evidence}. Exact answer {exact}. Usage {outcome.Usage}.");
            if (outcome.Error != null) Console.Error.WriteLine(outcome.Error);
            return outcome.State == RunState.Completed && evidence && exact ? 0 : 1;
        }
        finally { root.Delete(true); }
    }
}
