using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed record UsageSummary(string ProviderId, string Model, long Runs,
    long InputTokens, long OutputTokens, long CachedTokens);

public sealed partial class PawStore
{
    public void SaveRun(RunInfo run) => Write(db =>
    {
        var existing = ById<RunInfo>(db, "runs", run.Id);
        run = NormalizeUsage(run, existing);
        run = run with { StartedAt = run.StartedAt.ToUniversalTime(), EndedAt = run.EndedAt?.ToUniversalTime() };
        if (existing != null)
        {
            if (existing == run)
                return;
            if (existing.ChatId != run.ChatId || existing.StartedAt != run.StartedAt)
                throw new InvalidOperationException("A run's original chat and start time cannot change.");
            if (existing.State is not (RunState.Running or RunState.WaitingForApproval))
                throw new InvalidOperationException("A finished run cannot be updated.");
        }
        else if (run.State is RunState.Running or RunState.WaitingForApproval)
        {
            if (RequireChat(db, run.ChatId).Archived)
                throw new InvalidOperationException("Unarchive this chat before starting a run.");
            RequireIdle(db, run.ChatId);
        }
        Save(db, "runs", run.Id, run);
    });

    public IReadOnlyList<RunInfo> Runs(string? chatId = null) => Read(db =>
        List<RunInfo>(db, """
            SELECT payload FROM runs WHERE $1 IS NULL OR chat_id = $1 ORDER BY started DESC, rowid DESC
            """, chatId));

    public IReadOnlyList<UsageSummary> Usage(string? agentId = null) => Read(db =>
        db.Query(UsagePoints + """
            SELECT provider, model, count(DISTINCT run_key),
                sum(input_tokens), sum(output_tokens), sum(cached_tokens)
            FROM points
            GROUP BY 1, 2 ORDER BY 1, 2
            """, row => new UsageSummary(row.GetString(0), row.GetString(1), row.GetInt64(2),
            row.GetInt64(3), row.GetInt64(4), row.GetInt64(5)), agentId, null).ToArray());
}
