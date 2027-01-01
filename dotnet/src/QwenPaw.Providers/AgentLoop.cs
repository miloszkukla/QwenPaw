using System.Runtime.CompilerServices;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Providers;

/// <summary>One model request at a time per turn. The host owns the HTTP client, tool policy and transcript.</summary>
public sealed class AgentLoop(HttpClient client, Func<ProviderProfile, HttpClient>? selectClient = null) : IAgentLoop
{
    private readonly HttpClient _client = client ?? throw new ArgumentNullException(nameof(client));

    public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider,
        CancellationToken cancellationToken = default)
        => ModelDiscovery.FetchAsync(selectClient?.Invoke(provider) ?? _client, Endpoint.For(provider), cancellationToken);

    public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(execute);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.MaxSteps, 1);
        cancellationToken.ThrowIfCancellationRequested();

        var endpoint = Endpoint.For(request.Provider);
        var fallback = request.Fallback;
        var tools = request.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var history = request.RefreshContext is null ? PrepareHistory(request.History) : [];
        var replay = new Dictionary<string, JsonElement[]>();
        for (var step = 0; step < request.MaxSteps; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RefreshContext is { } refresh)
                history = PrepareHistory(await refresh(false, cancellationToken).ConfigureAwait(false));
            ModelResponse response;
            var recoveredOverflow = false;
            var attempt = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                response = new ModelResponse(endpoint.Protocol, LoopbackCredential.HasReasoningBudget(endpoint));
                var body = RequestBody.Create(endpoint, history, tools.Values, replay);
                var transport = selectClient?.Invoke(endpoint.Profile) ?? _client;
                await using var reader = response.StreamAsync(transport, endpoint, body, cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);
                ProviderException? failure = null;
                while (true)
                {
                    try
                    {
                        if (!await reader.MoveNextAsync().ConfigureAwait(false))
                            break;
                    }
                    catch (Exception ex) when (ProviderException.IsTransportOrProtocolError(ex))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        failure = ProviderException.Sanitize(ex);
                        break;
                    }
                    yield return reader.Current;
                }

                if (failure is null)
                    break;

                // Reissuing a request after visible output could duplicate text or tool actions.
                if (response.Started)
                    throw failure;
                if (failure.IsContextOverflow && !recoveredOverflow && request.RefreshContext is { } recover)
                {
                    recoveredOverflow = true;
                    var compacted = PrepareHistory(await recover(true, cancellationToken).ConfigureAwait(false));
                    if (RequestBody.Create(endpoint, compacted, tools.Values, replay).Length < body.Length)
                    {
                        history = compacted;
                        yield return new(TurnEventKind.Status, "Retrying with a shorter context…");
                        continue;
                    }
                }
                if (failure.Retryable && attempt < 2)
                {
                    yield return new(TurnEventKind.Status, $"Provider unavailable. Retrying ({attempt + 1}/2)…");
                    await Task.Delay(failure.Delay(attempt++), cancellationToken).ConfigureAwait(false);
                    continue;
                }
                if (!failure.CanFallback || fallback is null || ProviderGeneration.Equivalent(fallback, endpoint.Profile))
                    throw failure;

                endpoint = Endpoint.For(fallback);
                fallback = null;
                replay.Clear();
                attempt = 0;
                yield return new(TurnEventKind.Status, $"Switching to {endpoint.Profile.Name} · {endpoint.Profile.Model}",
                    ActiveProvider: endpoint.Profile);
                if (request.RefreshContext is { } reselect)
                    history = PrepareHistory(await reselect(false, cancellationToken).ConfigureAwait(false));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (response.Usage is { } usage)
                yield return new(TurnEventKind.Usage, Usage: usage, ActiveProvider: endpoint.Profile);

            var message = response.BuildMessage();
            if (message.ToolCalls is { Length: > 0 } && step + 1 == request.MaxSteps)
                throw new ProviderException("The agent reached its step limit. No further tools were run.");

            history.Add(message);
            if (response.ReplayItems.Length > 0)
                replay[message.Id] = response.ReplayItems;
            yield return new(TurnEventKind.Message, Message: message);

            if (message.ToolCalls is not { Length: > 0 } calls)
                yield break;

            foreach (var call in calls)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = tools.ContainsKey(call.Name)
                    ? await execute(call, cancellationToken).ConfigureAwait(false)
                    : new ChatMessage(Role.Tool, "This tool is unavailable for this turn.", IsError: true);

                // Always bind the callback's output to the actual request. Publish each outcome
                // before processing the next call, even when cancellation races a side effect.
                result = result with { Role = Role.Tool, ToolCallId = call.Id, ToolName = call.Name, ToolCalls = null };
                history.Add(result);
                yield return new(TurnEventKind.Message, Message: result);
            }
        }
    }

    private static List<ChatMessage> PrepareHistory(IReadOnlyList<ChatMessage> source)
    {
        var history = new List<ChatMessage>(source.Count);
        for (var i = 0; i < source.Count; i++)
        {
            var message = source[i];
            if (message.Role == Role.Tool)
                continue;
            history.Add(message);
            if (message.Role != Role.Assistant || message.ToolCalls is not { Length: > 0 } calls)
                continue;

            // Cancellation or a crash can leave a persisted request without all its results.
            // Close the outstanding calls in the wire history only. Never replay a side effect.
            var results = new Dictionary<string, ChatMessage>(StringComparer.Ordinal);
            while (i + 1 < source.Count && source[i + 1].Role == Role.Tool)
            {
                var response = source[++i];
                if (response.ToolCallId is { } id)
                    results.TryAdd(id, response);
            }
            foreach (var call in calls)
            {
                history.Add(results.TryGetValue(call.Id, out var result)
                    ? result with { ToolName = call.Name }
                    : new(Role.Tool, "Interrupted. The outcome of this tool call is unknown. Do not retry automatically.",
                        ToolCallId: call.Id, ToolName: call.Name, IsError: true));
            }
        }
        return history;
    }
}
