using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Advisor;

public sealed partial class AdvisorRun
{
    private async Task<AdvisorDecision> AskAsync(AdvisorPurpose purpose, string prompt, AdvisorTriggerEvent? trigger,
        string? question, CancellationToken token)
    {
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(_options.TimeoutSeconds), _session.Clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timer.Token);
        var budget = deadline.Token;
        int maximum = purpose == AdvisorPurpose.Consult ? 1 : 3;
        int attempts = 0;
        string text = "The advisor could not be reached.";
        AdvisorVerdict verdict = AdvisorVerdict.Failed;
        TokenUsage? usage = null;
        string? model = null;
        try
        {
            for (int attempt = 1; attempt <= maximum; attempt++)
            {
                budget.ThrowIfCancellationRequested();
                attempts = attempt;
                Notify(new(purpose, AdvisorStage.Started, attempt));
                AdvisorReply reply;
                try
                {
                    reply = await InvokeAsync(new AdvisorRequest(purpose, _system, prompt, attempt), budget)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    budget.ThrowIfCancellationRequested();
                    verdict = AdvisorVerdict.Failed;
                    text = "The advisor could not be reached.";
                    if (purpose != AdvisorPurpose.Plan || attempt == maximum)
                        break;
                    Notify(new(purpose, AdvisorStage.Retrying, attempt));
                    await Task.Delay(TimeSpan.FromSeconds(2 * attempt), _session.Clock, budget).ConfigureAwait(false);
                    continue;
                }

                budget.ThrowIfCancellationRequested();
                usage = Add(usage, reply.Usage);
                model = reply.Model == null ? null : AdvisorPrompts.Clean(reply.Model, 128);
                string answer = AdvisorPrompts.Clean(reply.Text?.Trim(), 8192);
                if (purpose == AdvisorPurpose.Followup)
                {
                    verdict = AdvisorPrompts.ParseFollowup(reply.Text);
                    if (verdict != AdvisorPrompts.ParseFollowup(answer))
                        verdict = AdvisorVerdict.Invalid;
                    if (verdict == AdvisorVerdict.Invalid)
                    {
                        text = "The advisor did not provide a valid follow-up verdict.";
                        if (attempt < maximum)
                            Notify(new(purpose, AdvisorStage.Retrying, attempt));
                        continue;
                    }
                }
                else
                {
                    if (purpose == AdvisorPurpose.Plan && answer.Length == 0)
                    {
                        text = "The advisor returned an empty opening plan.";
                        if (attempt < maximum)
                            Notify(new(purpose, AdvisorStage.Retrying, attempt));
                        continue;
                    }
                    verdict = AdvisorVerdict.None;
                }
                text = answer.Length > 0 ? answer : "The advisor had nothing to add.";
                break;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            verdict = AdvisorVerdict.Failed;
            text = "The advisor reached the time limit.";
        }

        token.ThrowIfCancellationRequested();
        bool inject = purpose == AdvisorPurpose.Plan && verdict == AdvisorVerdict.None ||
            purpose == AdvisorPurpose.Followup && verdict == AdvisorVerdict.Adjust;
        var decision = new AdvisorDecision(purpose, verdict, text, inject ? Exchange(purpose, text) : [],
            trigger, attempts, usage, model);
        _session.Record(decision, prompt, question, _lifetime);
        var stage = verdict is AdvisorVerdict.Failed or AdvisorVerdict.Invalid ? AdvisorStage.Failed : AdvisorStage.Completed;
        Notify(new(purpose, stage, attempts, text, verdict));
        return decision;
    }

    private async Task<AdvisorReply> InvokeAsync(AdvisorRequest request, CancellationToken token)
    {
        var gate = new Lock();
        int remaining = 8192;
        void Forward(string delta)
        {
            if (_observer == null || string.IsNullOrEmpty(delta))
                return;
            lock (gate)
            {
                if (remaining <= 0 || token.IsCancellationRequested)
                    return;
                string piece = AdvisorPrompts.Clip(delta, remaining);
                remaining -= piece.Length;
                if (piece.Length > 0)
                    Notify(new(request.Purpose, AdvisorStage.Delta, request.Attempt, piece));
            }
        }

        try
        {
            var invocation = request with { Stream = Forward };
            var reply = await Task.Run(() => _ask(invocation, token), token).WaitAsync(token).ConfigureAwait(false);
            return reply ?? throw new InvalidOperationException();
        }
        finally
        {
            lock (gate)
                remaining = 0;
        }
    }

    private void Notify(AdvisorSignal signal)
    {
        if (_observer == null || _lifetime.IsCancellationRequested)
            return;
        try { _observer(signal); }
        catch (Exception) { }
    }

    private static TokenUsage? Add(TokenUsage? total, TokenUsage? current)
    {
        if (current == null)
            return total;
        static int Sum(int? left, int right) => (int)Math.Min(int.MaxValue, (long)(left ?? 0) + Math.Max(0, right));
        return new(Sum(total?.InputTokens, current.InputTokens), Sum(total?.OutputTokens, current.OutputTokens),
            Sum(total?.CachedTokens, current.CachedTokens));
    }

    private static ChatMessage[] Exchange(AdvisorPurpose purpose, string text)
    {
        bool plan = purpose == AdvisorPurpose.Plan;
        string tag = plan ? "advisor_plan" : "advisor_followup";
        var call = new ToolCall("call_adv_" + Guid.NewGuid().ToString("N"),
            plan ? ConsultTool.Name : "consult_advisor_followup",
            JsonSerializer.Serialize(new { question = plan ? AdvisorPrompts.PlanQuestion : AdvisorPrompts.FollowupQuestion }));
        return
        [
            new ChatMessage(Role.Assistant, "", [call]) { ContextTag = tag },
            new ChatMessage(Role.Tool, text, ToolCallId: call.Id, ToolName: call.Name) { ContextTag = tag }
        ];
    }
}