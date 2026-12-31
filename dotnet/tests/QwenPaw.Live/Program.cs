using System.Diagnostics;
using QwenPaw.Core;
using QwenPaw.Harness;
using QwenPaw.Providers;
using QwenPaw.Runtime;
using QwenPaw.Scroll;
using QwenPaw.Storage;
using QwenPaw.Workspace;

// Explicit live smoke check. No network or Codex request is made by dotnet test.
if (args is not (["codex"] or ["local", _, _]))
{
    Console.Error.WriteLine("Use codex, or local <loopback-base-url> <model>.");
    return 2;
}

var profile = args[0] == "codex"
    ? new ProviderProfile("codex", "Codex", ProviderKind.Codex, "codex://local", "gpt-6.3-astra",
        ContextSize: 128_000, ReasoningEffort: "max", ServiceTier: "fast")
    : new ProviderProfile("local", "QwenPaw Local", ProviderKind.OpenAI, args[1], args[2],
        ContextSize: 8192, Temperature: 0, MaxTokens: 256);
if (profile.Kind != ProviderKind.Codex && !new Uri(profile.BaseUrl).IsLoopback)
    throw new ArgumentException("Only a local test endpoint is supported.");
using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
IAgentLoop model = profile.Kind == ProviderKind.Codex ? new CodexLoop() : new AgentLoop(client);
var temp = Directory.CreateTempSubdirectory("paw-test-");
try
{
    var phrase = "ORCHID-" + Random.Shared.Next(100000, 999999);
    var chat = ChatSpec.Create("main");
    var workspace = new WorkspaceService(Path.Combine(temp.FullName, "workspace"));
    workspace.InitializeAgentFiles();
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    using (var seed = new PawStore(temp.FullName))
    {
        seed.SaveProvider(profile);
        seed.SaveAgent(new("main", "QwenPaw", "You are a helpful QwenPaw assistant.", profile.Id, MaxSteps: 4));
        new ScrollOptions(GenerateSummaries: false).Save(seed, "main");
        seed.SaveChat(chat);
        seed.Append(chat.Id, new(Role.User, "Remember the exact project verification code " + phrase + "."));
        seed.Append(chat.Id, new(Role.Assistant, "Saved.\n⟦ project verification code | recorded ⟧"));
        seed.Append(chat.Id, new(Role.User, "What color is the sky?"));
        seed.Append(chat.Id, new(Role.Assistant, "Usually blue."));
        await using var saved = new PawRuntime(temp.FullName, seed, model, _ => workspace);
        var first = await saved.CompactAsync(chat.Id, cancellationToken: timeout.Token);
        if (first.Evicted != 2 || first.Messages.Any(m => m.Text.Contains(phrase, StringComparison.Ordinal)))
            throw new InvalidOperationException("The verification code was not removed from live context.");
        Console.WriteLine($"Archived {first.Evicted} rows. Estimated input after compaction: {first.Tokens} tokens.");
    }

    using var store = new PawStore(temp.FullName);
    await using var runtime = new PawRuntime(temp.FullName, store, model, _ => workspace);
    var watch = Stopwatch.StartNew();
    var run = runtime.Start(chat.Id,
        "Call recall_history once with op=\"expand\", lo=1, hi=2 to read the archived project verification code. " +
        "Then reply with that exact code only. Do not guess or use other tools.");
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
    bool called = messages.Any(m => m.ToolName == "recall_history" && m.Role == Role.Tool &&
        !m.IsError && m.Text.Contains(phrase, StringComparison.Ordinal));
    var answer = EvictionIndex.VisibleText(messages[^1]);
    bool exact = answer.Trim() == phrase;
    Console.WriteLine($"{profile.Name} {outcome.State} in {watch.Elapsed.TotalSeconds:F2}s. " +
        $"Retrieved original evidence: {called}. Exact answer: {exact}. Usage: {outcome.Usage}.");
    if (outcome.Error != null) Console.Error.WriteLine(outcome.Error);
    if (!exact) Console.Error.WriteLine("Final reply: " + answer[..Math.Min(answer.Length, 250)]);
    return outcome.State == RunState.Completed && called && exact ? 0 : 1;
}
finally
{
    temp.Delete(true);
}
