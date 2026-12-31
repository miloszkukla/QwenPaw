using System.Text.Json;
using QwenPaw.Storage;

namespace QwenPaw.Inbox;

public sealed partial class InboxStore
{
    public InboxMessage Publish(InboxMessage message) => Write(db => Publish(db, message));

    public InboxMessage PublishOnce(InboxMessage message) => Write(db =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message.SourceId);
        var existing = db.Query("""
            SELECT data FROM inbox WHERE agent = $1 AND source = $2
                AND json_extract(data, '$.SourceId') = $3 AND json_extract(data, '$.EventType') = $4 LIMIT 1
            """, row => Decode<InboxMessage>(row.GetString(0)), message.AgentId, message.SourceType,
            message.SourceId, message.EventType).SingleOrDefault();
        return existing ?? Publish(db, message);
    });

    private InboxMessage Publish(Database db, InboxMessage message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message.AgentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(message.SourceType);
        if (message.Decision is { } decision)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(decision.Id);
            if (decision.State != DecisionState.Pending)
                throw new ArgumentException("Only a new pending decision can be published.");
            var prior = FindDecision(db, message.AgentId, decision.Id);
            if (prior is not null)
                return prior;
        }
        var item = message with { Id = Guid.NewGuid().ToString("N"), CreatedAt = Clock.GetUtcNow(), Read = false };
        db.Execute("INSERT INTO inbox(data) VALUES($1)", Encode(item));
        // Pending requests remain actionable even at the history bound.
        var excess = (long)db.Scalar("SELECT MAX(0, COUNT(*) - 5000) FROM inbox")!;
        if (excess > 0)
        {
            var removed = db.Query("""
                SELECT agent, run_id FROM inbox WHERE decision_state IS NOT 'Pending'
                ORDER BY seq LIMIT $1
                """, row => (Agent: row.GetString(0), Run: row.IsDBNull(1) ? null : row.GetString(1)), excess).ToList();
            db.Execute("""
                DELETE FROM inbox WHERE seq IN (
                    SELECT seq FROM inbox WHERE decision_state IS NOT 'Pending' ORDER BY seq LIMIT $1
                )
                """, excess);
            foreach (var (agent, run) in removed.Distinct())
                DeleteUnusedTrace(db, agent, run);
        }
        var body = item.Body.Trim();
        var quiet = item.SourceType == "heartbeat" && item.Status == "success" &&
            body is "" or "HEARTBEAT_OK" or "Heartbeat task finished successfully.";
        if (!quiet && item.SourceType is "cron" or "heartbeat" or "mail" or "task" or "approval" or "memory")
            Notify(db, item.SourceType, item.AgentId, item.Title, body, item.SessionId, item.Id);
        return item;
    }

    private const string Matches = """
        FROM inbox WHERE agent = $1 AND ($2 IS NULL OR source IN (SELECT value FROM json_each($2)))
          AND ($3 IS NULL OR status = $3) AND ($4 IS NULL OR id = $4)
          AND ($5 = 0 OR json_extract(data, '$.Payload.acl_status') IS NOT 'pending')
        """;

    public InboxPage Query(string agentId, bool unreadOnly = false, int limit = 50, int offset = 0,
        IReadOnlyList<string>? sourceTypes = null, string? status = null, string? eventId = null,
        bool excludeAclPending = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        if (offset < 0 || limit is < 0 or > 500)
            throw new ArgumentOutOfRangeException(nameof(limit));
        var sources = sourceTypes is { Count: > 0 } ? Encode(sourceTypes) : null;
        return Read(db =>
        {
            var counts = db.Query("SELECT COUNT(*), COUNT(*) FILTER (WHERE seen = 0) " + Matches,
                row => (Total: row.GetInt32(0), Unread: row.GetInt32(1)),
                agentId, sources, status, eventId, excludeAclPending).Single();
            var events = db.Query("SELECT data " + Matches + " AND ($6 = 0 OR seen = 0) ORDER BY seq DESC LIMIT $7 OFFSET $8",
                row => Decode<InboxMessage>(row.GetString(0)), agentId, sources, status, eventId, excludeAclPending,
                unreadOnly, limit, offset).ToArray();
            return new InboxPage(events, unreadOnly ? counts.Unread : counts.Total, counts.Unread);
        });
    }

    public int MarkRead(string agentId, IReadOnlyList<string> eventIds) => Write(db => db.Execute("""
        UPDATE inbox SET data = json_set(data, '$.Read', json('true'))
        WHERE agent = $1 AND seen = 0 AND id IN (SELECT value FROM json_each($2))
        """, agentId, Encode(eventIds)));

    public int MarkAllRead(string agentId, IReadOnlyList<string>? sourceTypes = null) => Write(db => db.Execute("""
        UPDATE inbox SET data = json_set(data, '$.Read', json('true')) WHERE agent = $1
          AND seen = 0 AND ($2 IS NULL OR source IN (SELECT value FROM json_each($2)))
        """, agentId, sourceTypes is { Count: > 0 } ? Encode(sourceTypes) : null));

    public int MarkSenderRead(string agentId, string senderAddress)
    {
        if (string.IsNullOrWhiteSpace(senderAddress)) return 0;
        return Write(db => db.Execute("""
            UPDATE inbox SET data = json_set(data, '$.Read', json('true'))
            WHERE agent = $1 AND seen = 0 AND json_extract(data, '$.Payload.acl_status') = 'pending'
              AND trim(json_extract(data, '$.Payload.acl_sender_address')) = $2 COLLATE NOCASE
            """, agentId, senderAddress.Trim()));
    }

    public InboxDeletion Delete(string agentId, string eventId) => Write(db =>
    {
        var item = db.Query("SELECT data FROM inbox WHERE agent = $1 AND id = $2",
            row => Decode<InboxMessage>(row.GetString(0)), agentId, eventId).SingleOrDefault();
        if (item is null) return new InboxDeletion(false, null, false);
        if (item.Decision?.State == DecisionState.Pending)
            throw new InvalidOperationException("Resolve or dismiss the pending request before deleting it.");
        db.Execute("DELETE FROM inbox WHERE id = $1", eventId);
        db.Execute("DELETE FROM notifications WHERE json_extract(data,'$.InboxEventId') = $1", eventId);
        return new InboxDeletion(true, item.RunId, DeleteUnusedTrace(db, agentId, item.RunId));
    });

    private static bool DeleteUnusedTrace(Database db, string agentId, string? runId) =>
        runId is not null && db.Execute("""
            DELETE FROM traces WHERE agent = $1 AND run_id = $2
              AND NOT EXISTS(SELECT 1 FROM inbox WHERE agent = $1 AND run_id = $2)
            """, agentId, runId) > 0;

    public Notification Notify(string category, string agentId, string title, string body, string? sessionId = null) =>
        Write(db => Notify(db, category, agentId, title, body, sessionId, null));

    private Notification Notify(Database db, string category, string agentId, string title, string body,
        string? sessionId, string? eventId)
    {
        var now = Clock.GetUtcNow();
        var notification = new Notification(eventId ?? Guid.NewGuid().ToString("N"), category, agentId,
            title, Clip(body, 500), now, sessionId, eventId);
        db.Execute("INSERT INTO notifications(agent, created, data) VALUES($1, $2, $3)",
            agentId, now.UtcTicks, Encode(notification));
        db.Execute("""
            DELETE FROM notifications WHERE created < $1
                OR seq IN (SELECT seq FROM notifications ORDER BY seq DESC LIMIT -1 OFFSET 500)
            """, now.AddMinutes(-5).UtcTicks);
        return notification;
    }

    public IReadOnlyList<Notification> Notifications(string agentId) => Read(db => db.Query("""
        SELECT data FROM notifications WHERE agent = $1 AND created >= $2 ORDER BY seq
        """, row => Decode<Notification>(row.GetString(0)), agentId, Clock.GetUtcNow().AddMinutes(-5).UtcTicks).ToArray());
}
