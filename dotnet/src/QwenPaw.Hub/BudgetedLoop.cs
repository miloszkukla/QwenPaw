using System.Runtime.CompilerServices;
using QwenPaw.Core;

namespace QwenPaw.Hub;

internal sealed class BudgetedLoop(HubBudgets budgets, string userId, IAgentLoop inner,
    HubBudgetPolicy? policy, CancellationToken stopping) : IAgentLoop
{
    public async Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider,
        CancellationToken cancellationToken = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping, cancellationToken);
        lifetime.Token.ThrowIfCancellationRequested();
        return await inner.ListModelsAsync(provider, lifetime.Token).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(execute);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping, cancellationToken);
        var token = lifetime.Token;
        token.ThrowIfCancellationRequested();
        var reservation = budgets.Reserve(userId, request, policy);
        bool exact = false;
        try
        {
            token.ThrowIfCancellationRequested();
            budgets.Dispatch(reservation);
            var active = request.Provider;
            bool complete = policy?.CompleteUsage ?? true;
            bool reported = false;
            bool final = false;

            // Both native loops emit additive usage before each assistant message. A step can
            // execute several tools, while fallback can change the active provider mid-turn.
            await foreach (var item in inner.RunAsync(request, execute, token).WithCancellation(token).ConfigureAwait(false))
            {
                if (item.ActiveProvider != null)
                    active = item.ActiveProvider;
                if (item.Usage is { InputTokens: >= 0, OutputTokens: >= 0, CachedTokens: >= 0 } usage)
                {
                    budgets.Record(reservation, active, usage);
                    reported = true;
                }
                else if (item.Kind == TurnEventKind.Usage || item.Usage != null)
                {
                    complete = false;
                }

                if (item.Kind == TurnEventKind.Message && item.Message is { Role: Role.Assistant } assistant)
                {
                    complete &= reported && !assistant.IsPartial;
                    reported = false;
                    final = assistant.ToolCalls is not { Length: > 0 };
                }
                else if (item.Kind is TurnEventKind.Text or TurnEventKind.Reasoning ||
                    item.Message?.Role == Role.Tool)
                {
                    final = false;
                }

                token.ThrowIfCancellationRequested();
                yield return item;
            }
            token.ThrowIfCancellationRequested();
            exact = complete && final && !reported;
        }
        finally
        {
            // An abandoned enumeration, provider error or cancellation must still close the ledger.
            budgets.Settle(reservation, exact);
        }
    }
}
