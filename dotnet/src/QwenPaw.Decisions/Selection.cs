using QwenPaw.Core;

namespace QwenPaw.Decisions;

public sealed partial class DecisionClient
{
    /// <summary>Reconstruct a selected projection from the original output, approved character limit and durable pointer.</summary>
    public static string Preview(string text, int limit, string reference) => Evidence.Preview(text, limit, reference);

    /// <summary>Propose recoverable replacements only for pairs with a host-supplied, durable call ID reference.</summary>
    public Task<DecisionSelection> SelectAsync(IReadOnlyList<ChatMessage> history,
        IReadOnlyDictionary<string, string> sourceReferences, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TokenUsage? consumed = null;
        DecisionSelection Empty(DecisionStatus status) => new([], status, consumed);
        if (!Options.CompactionEnabled)
            return Task.FromResult(Empty(DecisionStatus.Disabled));
        if (history.Count is < 4 or > 8192 || sourceReferences.Count is 0 or > 8192)
            return Task.FromResult(Empty(DecisionStatus.NoCandidates));
        var frozen = SelectionSnapshot.Capture(history, sourceReferences);
        if (frozen == null)
            return Task.FromResult(Empty(DecisionStatus.Withheld));
        return RunAsync(Options.CompactionTimeoutSeconds * .8, async token =>
        {
            var previews = new List<DecisionPreview>();
            foreach (var batch in Evidence.Batches(frozen.Messages, frozen.References, Options, token))
            {
                if (!frozen.Current(history, sourceReferences))
                    return Empty(DecisionStatus.Withheld);
                var response = await SendAsync(batch.Request, batch.Questions, token).ConfigureAwait(false);
                consumed = new(checked((consumed?.InputTokens ?? 0) + response.Usage.InputTokens),
                    checked((consumed?.OutputTokens ?? 0) + response.Usage.OutputTokens));
                foreach (var pair in batch.Pairs)
                {
                    double p = response.Answers[pair.Unit.Id].Probability;
                    if (p <= Options.DropThreshold)
                        previews.Add(new(pair.CallId, pair.MessageId, pair.Preview, pair.Reference, p));
                }
            }

            token.ThrowIfCancellationRequested();
            if (consumed == null)
                return Empty(DecisionStatus.NoCandidates);
            // Reject stale proposals before exposing them. The host checks again under its commit lock.
            if (!frozen.Current(history, sourceReferences))
                return Empty(DecisionStatus.Withheld);
            return new(previews.OrderBy(p => p.Probability).ToArray(), DecisionStatus.Completed, consumed);
        }, Empty, cancellationToken);
    }
}
