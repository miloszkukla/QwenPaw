using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed record UsageSummary(string ProviderId, string Model, long Runs,
    long InputTokens, long OutputTokens, long CachedTokens);

public sealed partial class PawStore
{
    public void SaveRun(RunInfo run) => Write(db =>
    {
        if (run.Usage is { InputTokens: < 0 } or { OutputTokens: < 0 } or { CachedTokens: < 0 })
            throw new ArgumentOutOfRangeException(nameof(run), "Token counters cannot be negative.");

        run = run with { StartedAt = run.StartedAt.ToUniversalTime(), EndedAt = run.EndedAt?.ToUniversalTime() };
        if (ById<RunInfo>(db, "runs", run.Id) is { } existing)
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
        db.Query("""
            SELECT json_extract(r.payload, '$.ProviderId'), json_extract(r.payload, '$.Model'), count(*),
                sum(coalesce(json_extract(r.payload, '$.Usage.InputTokens'), 0)),
                sum(coalesce(json_extract(r.payload, '$.Usage.OutputTokens'), 0)),
                sum(coalesce(json_extract(r.payload, '$.Usage.CachedTokens'), 0))
            FROM runs r JOIN chats c ON c.id = r.chat_id
            WHERE $1 IS NULL OR c.agent_id = $1
            GROUP BY 1, 2 ORDER BY 1, 2
            """, row => new UsageSummary(row.GetString(0), row.GetString(1), row.GetInt64(2),
            row.GetInt64(3), row.GetInt64(4), row.GetInt64(5)), agentId).ToArray());
}
