using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Visual;

namespace QwenPaw.Runtime;

public sealed partial class PawRuntime
{
    public VisualCompactService Visual { get; } = new();

    public Task<bool> ProbeImagesAsync(ProviderProfile provider, CancellationToken token, string? agentId = null) =>
        Visual.ProbeAsync(provider, _loop, token, agentId);

    public VisualCompactReceipt? LastVisualReceipt(string chatId) =>
        _store.Setting("visual-receipt:" + chatId) is { } value
            ? System.Text.Json.JsonSerializer.Deserialize<VisualCompactReceipt>(value) : null;

    private bool HistoryReadAllowed(ChatSpec chat, string name)
    {
        var current = _store.Agents().FirstOrDefault(agent => agent.Id == chat.AgentId);
        if (current?.ToolsEnabled != true || current.DisabledTools?.Contains(name) == true ||
            current.DisabledTools?.Contains("recall_history") == true) return false;
        var settings = ScrollOptions.Load(_store, chat.AgentId);
        return settings.Enabled && (name != "recall_history_sql" || settings.EnableHistoryQueries);
    }

    private ProviderProfile SummaryProvider(ScrollOptions settings, ProviderProfile active)
    {
        var provider = settings.SummaryProviderId is not { } id ? active :
            _store.Providers().FirstOrDefault(p => p.Id == id)
                ?? throw new InvalidOperationException("The selected summary provider is unavailable.");
        // Match the reserve used to fit Scroll's evidence against the selected summary model.
        return provider with { MaxTokens = Math.Min(provider.MaxTokens, Math.Clamp(provider.ContextSize / 4, 256, 4000)) };
    }

    // Keep room for the tool catalog and current user request on small CPU models.
    // Full notes and skills remain accessible through guarded workspace tools.
    private static string BoundWorkspace(string context, ProviderProfile provider)
    {
        int budget = Math.Max(128, provider.ContextSize / 6);
        var counter = QwenTokenCounter.Instance;
        if (context.Length < budget || counter.Count(context) <= budget) return context;
        int lo = 0, hi = context.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo + 1) / 2;
            if (counter.Count(context[..mid]) <= budget) lo = mid;
            else hi = mid - 1;
        }
        return TextBounds.Clip(context, lo);
    }

    // Summary and memory calls use the selected transport but have no tools, chat
    // side effects or nested compaction policy.
    public async Task<string> GenerateTextAsync(ProviderProfile provider, string prompt, CancellationToken token,
        Action<TokenUsage>? onUsage = null, string? agentId = null, string? instructions = null)
    {
        var request = new TurnRequest(provider with { MaxTokens = Math.Min(4000, provider.MaxTokens) },
            instructions == null ? [new(Role.User, prompt)] : [new(Role.System, instructions), new(Role.User, prompt)],
            [], MaxSteps: 1, AgentId: agentId);
        string? text = null;
        await foreach (var ev in _loop.RunAsync(request, (_, _) =>
            throw new InvalidOperationException("Tools are unavailable."), token).ConfigureAwait(false))
        {
            if (ev.Kind == TurnEventKind.Usage && ev.Usage != null) onUsage?.Invoke(ev.Usage);
            if (ev is { Kind: TurnEventKind.Message, Message: { Role: Role.Assistant, IsPartial: false } message })
            {
                if (message.ToolCalls?.Length > 0) throw new InvalidDataException("A text-only request returned a tool call.");
                text = message.Text;
            }
        }
        return text ?? throw new InvalidDataException("The model returned no text.");
    }

    public async Task<ScrollWindow> CompactAsync(string chatId, string? focus = null,
        CancellationToken cancellationToken = default)
    {
        using var lease = RunLease.TryAcquire(_profile, chatId) ?? throw new ChatBusyException();
        var chat = _store.GetChat(chatId) ?? throw new KeyNotFoundException("Chat not found.");
        var agent = _store.Agents().Single(a => a.Id == chat.AgentId);
        var provider = _store.Providers().Single(p => p.Id == (chat.ProviderId ?? agent.ProviderId));
        var settings = ScrollOptions.Load(_store, chat.AgentId);
        if (!agent.ToolsEnabled || !settings.Enabled || agent.DisabledTools?.Contains(RecallHistory.Definition.Name) == true)
            throw new InvalidOperationException("Enable Scroll and recall_history before compacting this chat.");
        var manager = new ScrollContextManager(_store, chat, settings);
        var workspace = _workspace(agent);
        var context = BoundWorkspace(await workspace.BuildContextAsync("", cancellationToken).ConfigureAwait(false), provider);
        var prompt = string.Join("\n\n", agent.Instructions, context, manager.ModelGuidance);
        return await manager.PrepareAsync(provider, prompt, [.. workspace.Tools, RecallHistory.Definition],
            (input, ct) =>
            {
                var summary = SummaryProvider(settings, provider);
                var started = DateTimeOffset.UtcNow;
                return GenerateTextAsync(summary, input, ct, usage =>
                {
                    var now = DateTimeOffset.UtcNow;
                    _store.SaveRun(new RunInfo(Guid.NewGuid().ToString("N"), chat.Id, summary.Id, summary.Model,
                        RunState.Completed, started, now, usage)
                    {
                        UsageSlices = [new(summary.Id, summary.Model, "scroll", usage, now)]
                    });
                }, agent.Id, instructions: manager.SummaryInstructions);
            }, force: true, focus: focus,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
