using System.Text;
using QwenPaw.Core;

namespace QwenPaw.ModelChecks;

internal sealed class ProbeReader(IAgentLoop loop, TurnRequest request, ModelProbe probe, TimeProvider clock)
{
    private const int MaxEvents = 2048;
    private const int MaxCharacters = 65536;
    private readonly long _started = clock.GetTimestamp();
    private readonly Lock _gate = new();
    private readonly UsageTotal _usage = new();
    private long? _firstOutput;
    private ToolCall? _accepted;
    private bool _rejected;

    private long Elapsed => (long)clock.GetElapsedTime(_started).TotalMilliseconds;

    internal ModelObservation Observation(Outcome outcome)
    {
        lock (_gate)
            return new(probe, outcome.Capability, outcome.Message, Elapsed,
                outcome == Outcome.Changed ? null : _usage.Value, outcome.HttpStatus, _firstOutput);
    }

    private void Visible()
    {
        lock (_gate) _firstOutput ??= Elapsed;
    }

    // Some loops yield the assistant message first, others provide the synthetic receipt callback
    // directly. This delegate has no access to the host's tool runner, workspace or conversation.
    private Task<ChatMessage> Acknowledge(ToolCall call, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _firstOutput ??= Elapsed;
            bool valid = probe == ModelProbe.Tools && _accepted == null && !_rejected && SyntheticProbe.IsExpected(call);
            if (valid) _accepted = call;
            else _rejected = true;
            return Task.FromResult(SyntheticProbe.Receipt(call?.Id, valid));
        }
    }

    private Outcome Finish(string answer, ToolCall[]? calls = null)
    {
        bool valid;
        lock (_gate)
        {
            if (_rejected) return Outcome.Response(probe, false);
            if (calls is { Length: > 0 })
            {
                if (probe != ModelProbe.Tools || calls.Length != 1 || !SyntheticProbe.IsExpected(calls[0]) ||
                    _accepted != null && _accepted != calls[0])
                    return Outcome.Response(probe, false);
                valid = true;
            }
            else valid = _accepted != null;
        }
        return Outcome.Response(probe, SyntheticProbe.Matches(probe, answer, valid));
    }

    internal async Task<Outcome> ReadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var output = new StringBuilder();
        string? complete = null;
        int events = 0;
        long characters = 0;
        await foreach (var ev in loop.RunAsync(request, Acknowledge, token).WithCancellation(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (++events > MaxEvents) return Outcome.Limit;
            if (ev.ActiveProvider is { } active && !SameRoute(active, request.Provider))
                return Outcome.Changed;
            characters += (long)(ev.Text?.Length ?? 0) + (ev.Message?.Text?.Length ?? 0) + (ev.Message?.Reasoning?.Length ?? 0);
            if (characters > MaxCharacters) return Outcome.Limit;

            switch (ev.Kind)
            {
                case TurnEventKind.Usage when ev.Usage != null:
                    lock (_gate) _usage.Add(ev.Usage);
                    break;
                case TurnEventKind.Text when !string.IsNullOrEmpty(ev.Text):
                    Visible();
                    output.Append(ev.Text);
                    break;
                case TurnEventKind.Message when ev.Message is { Role: Role.Assistant } assistant:
                    if (assistant.IsPartial || assistant.IsError || complete != null)
                        return Outcome.Response(probe, false);
                    if (assistant.ToolCalls is { Length: > 0 })
                    {
                        Visible();
                        return Finish(assistant.Text, assistant.ToolCalls);
                    }
                    if (!string.IsNullOrEmpty(assistant.Text)) Visible();
                    complete = assistant.Text;
                    break;
                case TurnEventKind.Message when ev.Message is { Role: Role.Tool }:
                    return Finish("");
            }
        }
        token.ThrowIfCancellationRequested();
        // Final assistant messages repeat streamed text in the native loops. They are authoritative.
        return Finish(complete ?? output.ToString());
    }

    private static bool SameRoute(ProviderProfile actual, ProviderProfile expected) =>
        actual.Id == expected.Id && actual.Kind == expected.Kind && actual.BaseUrl == expected.BaseUrl &&
        actual.Model == expected.Model && actual.KeyVariable == expected.KeyVariable;
}

internal sealed class UsageTotal
{
    private long _input, _output, _cached;
    private bool _seen, _invalid;

    internal void Add(TokenUsage usage)
    {
        _seen = true;
        if (usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.CachedTokens < 0 ||
            usage.CachedTokens > usage.InputTokens)
        {
            _invalid = true;
            return;
        }
        _input += usage.InputTokens;
        _output += usage.OutputTokens;
        _cached += usage.CachedTokens;
    }

    internal TokenUsage? Value => !_seen || _invalid || _input > int.MaxValue || _output > int.MaxValue || _cached > int.MaxValue
        ? null : new((int)_input, (int)_output, (int)_cached);
}