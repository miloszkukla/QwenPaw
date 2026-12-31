using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Loops;

namespace QwenPaw.Runtime;

public sealed partial class PawRuntime
{
    // Reminders are continuations of a real request and spend its remaining step budget.
    private async IAsyncEnumerable<TurnEvent> RunCheckedAsync(TurnRequest request, ExecuteTool invoke,
        RubricGate? rubric, [EnumeratorCancellation] CancellationToken token)
    {
        while (true)
        {
            int steps = 0;
            bool usedTools = false;
            ChatMessage? reply = null;
            var provider = request.Provider;
            await foreach (var ev in _loop.RunAsync(request, invoke, token).WithCancellation(token).ConfigureAwait(false))
            {
                if (ev.ActiveProvider != null) provider = ev.ActiveProvider;
                if (ev.Message is { Role: Role.Assistant } assistant)
                {
                    steps++;
                    reply = assistant;
                    usedTools |= assistant.ToolCalls?.Length > 0;
                }
                yield return ev;
            }
            if (rubric == null || reply is not { IsPartial: false } || steps >= request.MaxSteps ||
                rubric.Evaluate(reply.Text, usedTools) is not { Action: GateAction.Continue } check) yield break;

            token.ThrowIfCancellationRequested();
            var reminder = new ChatMessage(Role.User, check.Reason) { ContextTag = "rubric_evaluation" };
            yield return new(TurnEventKind.Status, "Checking the answer…");
            yield return new(TurnEventKind.Message, Message: reminder);
            var history = request.RefreshContext != null
                ? await request.RefreshContext(false, token).ConfigureAwait(false)
                : request.History.Append(reply).Append(reminder).ToArray();
            request = request with
            {
                Provider = provider, History = history, MaxSteps = request.MaxSteps - steps,
                Fallback = request.Fallback?.Id == provider.Id ? null : request.Fallback
            };
        }
    }
}
