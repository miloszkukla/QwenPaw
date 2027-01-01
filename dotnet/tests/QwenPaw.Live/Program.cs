using System.Diagnostics;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Runtime;
using QwenPaw.Scroll;
using QwenPaw.Storage;
using QwenPaw.Workspace;

// Explicit live smoke check. No network or Codex request is made by dotnet test.
if (args is ["codex", "--openui"])
    return await InteractiveCheck.RunAsync();
if (args is ["codex" or "managed", "--read-file"])
    return await SelectedToolCheck.RunAsync(args[0] == "managed");
if (args is ["codex" or "managed", "--session"])
    return await SessionRecallCheck.RunAsync(args[0] == "managed");
if (args is ["codex", "--long-result"])
    return await LongResultCheck.RunAsync();
if (args is ["codex" or "managed", "--project"])
    return await ProjectCheck.RunAsync(args[0] == "managed");
if (args is ["managed-decision"])
    return await DecisionSmoke.RunManagedAsync();
if (args is ["decision", var endpoint, var alias])
    return await DecisionSmoke.RunAsync(endpoint, alias);

bool lean = args.Contains("--lean");
bool chinese = args.Contains("--summary-zh");
bool outcomeSummary = args.Contains("--summary-outcome");
bool summary = chinese || outcomeSummary || args.Contains("--summary");
bool visual = args.Contains("--visual");
bool scratch = args.Contains("--scratch");
bool sql = scratch || args.Contains("--sql");
if (sql && (visual || summary || lean)) throw new ArgumentException("Use --sql on its own.");
args = args.Where(option => option is not ("--lean" or "--summary" or "--summary-outcome" or "--summary-zh" or "--visual" or "--sql" or "--scratch")).ToArray();
if (args is not (["codex" or "managed"] or ["local", _, _]))
{
    Console.Error.WriteLine("Use codex, managed, or local <loopback-base-url> <model>. Optionally add --lean, --summary, --summary-outcome, --summary-zh, --visual, --sql or --scratch.");
    return 2;
}

var profile = args[0] switch
{
    "codex" => ModelRouter.Codex,
    "managed" => ModelRouter.Local with { Temperature = 0 },
    _ => new ProviderProfile("local", "QwenPaw Local", ProviderKind.OpenAI, args[1], args[2],
        ContextSize: 8192, Temperature: 0, MaxTokens: 256)
};
if (args[0] == "local" && !new Uri(profile.BaseUrl).IsLoopback)
    throw new ArgumentException("Only a local test endpoint is supported.");
if (summary) profile = profile with { ContextSize = 8192, MaxTokens = 1024 };
var temp = Directory.CreateTempSubdirectory("paw-test-");
try
{
    await using var model = new ModelRouter(temp.FullName);
    var phrase = "ORCHID-" + Random.Shared.Next(100000, 999999);
    var chat = ChatSpec.Create("main");
    var workspace = new WorkspaceService(Path.Combine(temp.FullName, "workspace"));
    workspace.InitializeAgentFiles();
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    if (visual) return await VisualCheck.RunAsync(temp.FullName, profile, model, workspace, timeout.Token);
    using (var seed = new PawStore(temp.FullName))
    {
        seed.SaveProvider(profile);
        seed.SaveAgent(new("main", "QwenPaw", "You are a helpful QwenPaw assistant.", profile.Id, MaxSteps: scratch ? 7 : 4));
        if (chinese) seed.SetSetting("persona:main", """{"language":"zh"}""");
        new ScrollOptions(GenerateSummaries: summary, EnableHistoryQueries: sql).Save(seed, "main");
        seed.SaveChat(chat);
        var padding = summary ? string.Concat(Enumerable.Repeat(" Routine progress.", 3500)) : "";
        if (outcomeSummary)
        {
            seed.Append(chat.Id, new(Role.User, "Inspect the log and remember the exact project verification code and outcome."));
            seed.Append(chat.Id, new(Role.Assistant, "", [new("inspect-log", "read_file", """{"file_path":"verification.log"}""")]));
            seed.Append(chat.Id, new(Role.Tool, "Log start." + padding + "\nVerification failed. Project verification code " + phrase,
                ToolCallId: "inspect-log", ToolName: "read_file", IsError: true));
            seed.Append(chat.Id, new(Role.Assistant, "I recorded the result.\n⟦ verification log | inspected ⟧"));
        }
        else
        {
            seed.Append(chat.Id, new(Role.User, "Remember the exact project verification code " + phrase + "."));
            seed.Append(chat.Id, new(Role.Assistant, "Saved." + padding + "\n⟦ project verification code | recorded ⟧"));
        }
        seed.Append(chat.Id, new(Role.User, "What color is the sky?"));
        seed.Append(chat.Id, new(Role.Assistant, "Usually blue."));
        if (!summary)
        {
            await using var saved = new PawRuntime(temp.FullName, seed, model, _ => workspace);
            var first = await saved.CompactAsync(chat.Id, cancellationToken: timeout.Token);
            if (first.Evicted != 2 || first.Messages.Any(m => m.Text.Contains(phrase, StringComparison.Ordinal)))
                throw new InvalidOperationException("The verification code was not removed from live context.");
            Console.WriteLine($"Archived {first.Evicted} rows. Estimated input after compaction: {first.Tokens} tokens.");
        }
    }

    using var store = new PawStore(temp.FullName);
    await using var runtime = new PawRuntime(temp.FullName, store, model, _ => workspace)
    {
        CreateHistoryQuery = (recall, bytes) => new QwenPaw.Data.HistoryAnalysis(recall, bytes).Bind()
    };
    var watch = Stopwatch.StartNew();
    var run = runtime.Start(chat.Id, scratch ?
        "Use only recall_history_sql. Make exactly five calls, in order. " +
        "First save SELECT seq FROM history WHERE content LIKE '%project verification code%' AND role='user' " +
        "with save_as='matches'. Second use op='tables'. Third use op='schema' with table='matches'. " +
        "Fourth use op='digest'. Last query SELECT content FROM history JOIN matches USING(seq). " +
        "Return the exact project verification code from the matching message, with no other text." : sql ?
        "Use recall_history_sql twice. First query SELECT seq FROM history WHERE content LIKE '%project verification code%' " +
        "AND role='user' with save_as='matches'. Next query SELECT content FROM history JOIN matches USING(seq). " +
        "Return the exact project verification code from the matching message, with no other text. Use no other tools." : summary ?
        "From the archived task summary, return only the exact project verification code. Do not call tools." :
        "Call recall_history once with op=\"expand\", lo=1, hi=2 to read the archived project verification code. " +
        "Then reply with that exact code only. Do not guess or use other tools.",
        options: lean ? RunOptions.ScrollOnly() : null);
    bool firstOutput = true;
    using var cancel = timeout.Token.Register(() => runtime.Stop(chat.Id, run.Snapshot.Info.Id));
    await foreach (var frame in run.WatchAsync())
    {
        if (firstOutput && (frame.Partial?.Text.Length > 0 || frame.Messages > 0))
        {
            Console.WriteLine($"First output or tool call in {watch.Elapsed.TotalSeconds:F2}s.");
            firstOutput = false;
        }
        if (frame.Approval != null) runtime.Decide(chat.Id, frame.Info.Id, frame.Approval.Id, false);
    }
    var outcome = await run.Completion;
    var messages = store.History(chat.Id);
    bool called = messages.Any(m => m.ToolName == (sql ? "recall_history_sql" : "recall_history") && m.Role == Role.Tool &&
        !m.IsError && m.Text.Contains(phrase, StringComparison.Ordinal));
    if (sql)
    {
        var calls = messages.Where(m => m.Role == Role.Tool).ToArray();
        called &= calls.Length == (scratch ? 5 : 2) && calls.All(m => m is { ToolName: "recall_history_sql", IsError: false })
            && calls[0].Text.Contains("\"saved_as\":\"matches\"", StringComparison.Ordinal)
            && calls[..^1].All(m => !m.Text.Contains(phrase, StringComparison.Ordinal));
        if (scratch)
        {
            called &= calls.Length == 5 && calls[1].Text == """{"tables":["matches"]}""" &&
                calls[2].Text.Contains("\"name\":\"seq\"", StringComparison.Ordinal) &&
                calls[3].Text.Contains("\"rows\":1", StringComparison.Ordinal);
            Console.WriteLine($"Saved, listed, inspected, counted and joined the scratch table: {called}.");
        }
    }
    var answer = EvictionIndex.VisibleText(messages[^1]);
    bool exact = answer.Trim() == phrase;
    var state = new ScrollContextManager(store, chat).State;
    bool summarized = state.Summary is { Stale: false, Lo: 1, Hi: >= 2 } savedSummary &&
        savedSummary.Markdown.Contains(phrase, StringComparison.Ordinal) && state.EvictedRows >= 2;
    if (chinese)
    {
        bool localized = state.Summary?.Markdown.Count(c => c is >= '\u4e00' and <= '\u9fff') >= 5;
        summarized &= localized;
        Console.WriteLine($"Chinese summary with fixed section headings: {localized}.");
    }
    if (outcomeSummary)
    {
        var archive = new ScrollContextManager(store, chat);
        var query = new RecallQuery("recall_tool", ToolCallId: "inspect-log");
        var text = new System.Text.StringBuilder();
        int pages = 0;
        do
        {
            var page = archive.Recall.Read(query, timeout.Token);
            text.Append(page.Text);
            pages++;
            query = query with { Cursor = page.NextCursor };
        } while (query.Cursor != null && pages < 100);
        bool recovered = text.ToString().Contains("Verification failed. Project verification code " + phrase, StringComparison.Ordinal);
        summarized &= recovered && state.EvictedRows >= 4 &&
            (chinese ? state.Summary?.Markdown.Contains("失败") : state.Summary?.Markdown.Contains("fail", StringComparison.OrdinalIgnoreCase)) == true &&
            messages.Count(m => m.Role == Role.Tool) == 1;
        Console.WriteLine($"Archived log recovered in {pages} pages. Exact error at the end: {recovered}.");
    }
    if (summary) Console.WriteLine($"Automatically archived {state.EvictedRows} rows. Summary preserved exact decision: {summarized}.");
    Console.WriteLine($"{profile.Name} {outcome.State} in {watch.Elapsed.TotalSeconds:F2}s. " +
        $"Retrieved original evidence: {called}. Exact answer: {exact}. Usage: {outcome.Usage}.");
    if (outcome.Error != null) Console.Error.WriteLine(outcome.Error);
    if (!exact) Console.Error.WriteLine("Final reply: " + answer[..Math.Min(answer.Length, 250)]);
    return outcome.State == RunState.Completed && (summary ? summarized && !called : called) && exact ? 0 : 1;
}
finally
{
    temp.Delete(true);
}
