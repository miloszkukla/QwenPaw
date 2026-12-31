using QwenPaw.Advisor;
using QwenPaw.Core;

namespace QwenPaw.Runtime;

public sealed record AdvisorGrounding(string? Files, string? Guidance);

public sealed record AdvisorSelection(AdvisorSession Session, AdvisorOptions Options, string WorkerProviderId,
    string AdvisorProviderId, Func<CancellationToken, Task<AdvisorGrounding>> Grounding);

public sealed partial class PawRuntime
{
    private async Task<AdvisorRun> BeginAdvisingAsync(AdvisorSelection selection, LiveRun run, ChatSpec chat,
        Action<TokenUsage, ProviderProfile, string> usage, CancellationToken token)
    {
        if (selection.Session.ChatId != chat.Id || selection.Session.AgentId != chat.AgentId)
            throw new InvalidOperationException("The selected advisor belongs to another conversation.");
        var provider = _store.Providers().Single(p => p.Id == selection.AdvisorProviderId);
        string? thinking = selection.Options.AdvisorThinking switch
        {
            "inherit" => provider.ReasoningEffort,
            "off" when provider.Kind == ProviderKind.Codex => null,
            "off" when provider.Kind == ProviderKind.Responses => "none",
            "off" when provider.Kind == ProviderKind.OpenAI &&
                !provider.BaseUrl.Contains(".aliyuncs.com", StringComparison.OrdinalIgnoreCase) => null,
            var value => value
        };
        provider = provider with { ReasoningEffort = thinking, MaxTokens = Math.Min(4000, provider.MaxTokens) };
        var grounding = await selection.Grounding(token).ConfigureAwait(false);
        async Task<AdvisorReply> AskAsync(AdvisorRequest input, CancellationToken ct)
        {
            var purpose = "advisor-" + input.Purpose.ToString().ToLowerInvariant();
            var request = new TurnRequest(provider, input.Messages, [], MaxSteps: 1, AgentId: chat.AgentId);
            string? reply = null;
            TokenUsage? total = null;
            await foreach (var ev in _loop.RunAsync(request, (_, _) =>
                throw new InvalidOperationException("The advisor has no tools."), ct).WithCancellation(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (ev is { Kind: TurnEventKind.Text, Text: { } delta }) input.ReportDelta(delta);
                if (ev is { Kind: TurnEventKind.Usage, Usage: { } cost })
                {
                    usage(cost, provider, purpose);
                    total = new(checked((total?.InputTokens ?? 0) + cost.InputTokens),
                        checked((total?.OutputTokens ?? 0) + cost.OutputTokens),
                        checked((total?.CachedTokens ?? 0) + cost.CachedTokens));
                }
                if (ev is { Kind: TurnEventKind.Message, Message: { Role: Role.Assistant, IsPartial: false } message })
                {
                    if (message.ToolCalls?.Length > 0) throw new InvalidDataException("Advisor returned a tool request.");
                    reply = message.Text;
                }
            }
            return new(reply ?? throw new InvalidDataException("The advisor returned no answer."), total, provider.Model);
        }

        return selection.Session.StartRun(selection.Options, AskAsync, grounding.Files, grounding.Guidance, signal =>
        {
            if (signal.Stage == AdvisorStage.Delta) return;
            var status = signal.Stage switch
            {
                AdvisorStage.Started when signal.Purpose == AdvisorPurpose.Plan => "Advisor · Planning…",
                AdvisorStage.Started => "Advisor · Reviewing…",
                AdvisorStage.Retrying => "Advisor · Retrying…",
                AdvisorStage.Failed => "Advisor unavailable · Continuing with the worker…",
                _ => "Waiting for worker…"
            };
            run.Update(s => s with { Status = status });
        });
    }
}
