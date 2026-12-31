namespace QwenPaw.Storage;

public sealed record MemorySelection(bool PowerContext, string Settings, string? Revision);

public sealed partial class PawStore
{
    // One connection at a time. In-flight approvals must expire even if the same connection is later restored.
    public void SaveMemoryConnection(string agentId, bool powerContext, string? settings) => Write(db =>
    {
        if (db.Scalar("SELECT 1 FROM agents WHERE id = $1", agentId) == null)
            throw new InvalidOperationException("Unknown agent.");
        var name = (powerContext ? "powercontext:" : "remote-memory:") + agentId;
        if (settings == null && db.Scalar("SELECT 1 FROM settings WHERE key = $1", name) == null) return;
        db.Execute("""
            DELETE FROM settings WHERE key IN ('powercontext:' || $1, 'powercontext-error:' || $1,
                'remote-memory:' || $1, 'remote-memory-error:' || $1, 'memory-revision:' || $1)
            """, agentId);
        if (settings == null) return;
        db.Execute("INSERT INTO settings(key, value) VALUES ($1, $2), ($3, $4)", name, settings,
            "memory-revision:" + agentId, Guid.NewGuid().ToString("N"));
    });

    public MemorySelection? MemoryConnection(string agentId) => Read(db => Selection(db, agentId));

    private static MemorySelection? Selection(Database db, string agentId) => db.Query("""
        SELECT key, value, (SELECT value FROM settings WHERE key = 'memory-revision:' || $1)
        FROM settings WHERE key IN ('powercontext:' || $1, 'remote-memory:' || $1)
        """, reader => new MemorySelection(reader.GetString(0) == "powercontext:" + agentId, reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2)), agentId).SingleOrDefault();

    public void ReportMemoryError(string agentId, MemorySelection connection, string? message) => Write(db =>
    {
        if (Selection(db, agentId) != connection) return;
        var key = (connection.PowerContext ? "powercontext-error:" : "remote-memory-error:") + agentId;
        if (message == null) db.Execute("DELETE FROM settings WHERE key = $1", key);
        else db.Execute("INSERT OR REPLACE INTO settings(key, value) VALUES ($1, $2)", key, message);
    });
}
