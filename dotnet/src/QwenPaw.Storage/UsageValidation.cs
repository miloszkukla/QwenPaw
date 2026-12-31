using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    private static void CheckCounters(TokenUsage? usage)
    {
        if (usage is { InputTokens: < 0 } or { OutputTokens: < 0 } or { CachedTokens: < 0 })
            throw new ArgumentOutOfRangeException(nameof(usage), "Token counters cannot be negative.");
    }

    private static RunInfo NormalizeUsage(RunInfo run, RunInfo? existing)
    {
        CheckCounters(run.Usage);
        if (run.UsageSlices is not { } slices)
        {
            // A status-only update from an older caller must not erase a newer model breakdown.
            if (existing?.UsageSlices is not { } prior) return run;
            if (run.Usage != null && run.Usage != existing.Usage)
                throw new InvalidOperationException("Updating an attributed total requires its usage slices.");
            return run with { Usage = existing.Usage, UsageSlices = prior };
        }

        int input = 0, output = 0, cached = 0;
        for (int i = 0; i < slices.Length; i++)
        {
            var slice = slices[i];
            if (slice?.Usage == null || string.IsNullOrWhiteSpace(slice.ProviderId) ||
                string.IsNullOrWhiteSpace(slice.Model) || string.IsNullOrWhiteSpace(slice.Purpose))
                throw new ArgumentException("Each usage slice needs a provider, model, purpose and token counters.");
            CheckCounters(slice.Usage);
            checked
            {
                input += slice.Usage.InputTokens;
                output += slice.Usage.OutputTokens;
                cached += slice.Usage.CachedTokens;
            }
            if (slice.RecordedAt is { } timestamp)
                slices[i] = slice with { RecordedAt = timestamp.ToUniversalTime() };
        }
        var total = new TokenUsage(input, output, cached);
        if (run.Usage != null && run.Usage != total)
            throw new ArgumentException("The run total must match its usage slices.");
        return run with { Usage = total, UsageSlices = slices };
    }
}
