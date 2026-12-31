using System.Diagnostics;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scroll;
using QwenPaw.Storage;
using QwenPaw.Visual;
using QwenPaw.Workspace;

internal sealed class VisualCheck(IAgentLoop model, string phrase) : IAgentLoop
{
    private bool _imageSeen;

    private void Validate(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Any(m => m.Text.Contains(phrase, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The phrase leaked into a text field.");
        if (!messages.Any(m => m.ContextTag == "visual_history" && m.Attachments?.Length > 0))
            throw new InvalidOperationException("The conversation was not compressed.");
        _imageSeen = true;
    }

    public IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
        CancellationToken cancellationToken = default)
    {
        if (request.RefreshContext is { } refresh)
        {
            Validate(request.History);
            request = request with { RefreshContext = async (overflow, token) =>
            {
                var history = await refresh(overflow, token);
                Validate(history);
                return history;
            }};
        }
        return model.RunAsync(request, execute, cancellationToken);
    }

    public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile profile, CancellationToken token) =>
        model.ListModelsAsync(profile, token);

    public static async Task<int> RunAsync(string directory, ProviderProfile profile, IAgentLoop model,
        WorkspaceService workspace, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var phrase = string.Join(' ', Random.Shared.GetItems<string>(
            ["marble", "forest", "garden", "cedar", "violet", "river", "ocean", "crane", "maple",
                "ember", "salmon", "teal", "picnic", "pine", "planet", "atlas", "sail", "tiger", "whale", "fawn"], 4));
        using var store = new PawStore(directory);
        store.SaveProvider(profile);
        store.SaveAgent(new("main", "QwenPaw", "You are a helpful QwenPaw assistant.", profile.Id));
        new ScrollOptions(GenerateSummaries: false).Save(store, "main");
        var chat = ChatSpec.Create("main");
        store.SaveChat(chat);
        var probe = new VisualCheck(model, phrase);
        await using var runtime = new PawRuntime(directory, store, probe, _ => workspace);
        bool verified = await runtime.ProbeImagesAsync(profile, token);
        Console.WriteLine($"Image-only capability challenge: {verified} in {clock.Elapsed.TotalSeconds:F2}s.");
        if (!verified) return 1;
        store.Append(chat.Id, new(Role.User, "The four word lighthouse passphrase is " + phrase + "."));
        var padding = string.Concat(Enumerable.Repeat(" x=42, y=18, z=71, r=0.25, ok=true.", 218));
        store.Append(chat.Id, new(Role.Assistant, "Acknowledged." + padding));
        store.Append(chat.Id, new(Role.User, "What color is the sky?"));
        store.Append(chat.Id, new(Role.Assistant, "Usually blue."));
        var run = runtime.Start(chat.Id,
            "Read the earliest user message from the image. Reply with the exact four word lighthouse passphrase only. Do not call tools.",
            options: RunOptions.ScrollOnly() with { VisualEffort = VisualEffort.Low });
        using var cancel = token.Register(() => runtime.Stop(chat.Id, run.Snapshot.Info.Id));
        var result = await run.Completion;
        var receipt = runtime.LastVisualReceipt(chat.Id);
        var history = store.History(chat.Id);
        bool exact = EvictionIndex.VisibleText(history[^1]).Trim() == phrase;
        bool clean = history.All(m => m.Role != Role.Tool && m.Attachments is not { Length: > 0 }) &&
            history[0].Text.Contains(phrase, StringComparison.Ordinal);
        Console.WriteLine($"{profile.Name} {result.State} in {clock.Elapsed.TotalSeconds:F2}s. Exact answer: {exact}. " +
            $"Text-only storage: {clean}. Visual Compact: {receipt?.Reason}, pages {receipt?.ImageCount}, " +
            $"estimated savings {receipt?.SavingsRatio:P1}.");
        if (result.Error != null) Console.Error.WriteLine(result.Error);
        return result.State == RunState.Completed && receipt is { Applied: true } && probe._imageSeen && exact && clean ? 0 : 1;
    }
}
