namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    /// <summary>A private variable file must never be inherited just by reusing a deleted agent's ID.</summary>
    public string VariableScope(string agentId) => Write(db =>
    {
        if (db.Scalar("SELECT 1 FROM agents WHERE id = $1", agentId) == null)
            throw new InvalidOperationException("Unknown agent.");
        var name = "variable-scope:" + agentId;
        if (db.Scalar("SELECT value FROM settings WHERE key = $1", name) is string id)
            return Guid.TryParseExact(id, "N", out _) ? id : throw new InvalidDataException("Invalid variable scope.");
        id = Guid.NewGuid().ToString("N");
        db.Execute("INSERT INTO settings(key, value) VALUES ($1, $2)", name, id);
        return id;
    });
}
