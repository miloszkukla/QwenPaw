using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace QwenPaw.Hub;

/// <summary>Local account store. The host checks control scope and admin privileges before management calls.</summary>
public sealed partial class HubAccounts
{
    private readonly HubDatabase _db;

    public HubAccounts(HubDatabase db)
    {
        _db = db;
        using var connection = db.Open();
        using var create = Sql(connection, null, """
            CREATE TABLE IF NOT EXISTS hub_users (
                user_id TEXT PRIMARY KEY NOT NULL,
                username TEXT NOT NULL UNIQUE COLLATE NOCASE,
                password_hash BLOB NOT NULL,
                password_salt BLOB NOT NULL,
                is_admin INTEGER NOT NULL CHECK (is_admin IN (0, 1)),
                disabled INTEGER NOT NULL DEFAULT 0 CHECK (disabled IN (0, 1)),
                revision INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS hub_sessions (
                token_hash TEXT PRIMARY KEY NOT NULL,
                user_id TEXT NOT NULL REFERENCES hub_users(user_id),
                scope INTEGER NOT NULL CHECK (scope BETWEEN 1 AND 3),
                expires_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS hub_sessions_user ON hub_sessions(user_id);
            CREATE INDEX IF NOT EXISTS hub_sessions_expiry ON hub_sessions(expires_at);
            CREATE TABLE IF NOT EXISTS hub_invitations (
                invitation_id TEXT PRIMARY KEY NOT NULL,
                batch_id TEXT NOT NULL,
                code_hash TEXT NOT NULL UNIQUE,
                expires_at INTEGER NOT NULL,
                revoked INTEGER NOT NULL DEFAULT 0,
                used_by TEXT REFERENCES hub_users(user_id)
            );
            CREATE INDEX IF NOT EXISTS hub_invitations_batch ON hub_invitations(batch_id);
            """);
        create.ExecuteNonQuery();
    }

    private static SqliteCommand Sql(SqliteConnection db, SqliteTransaction? tx, string text,
        params (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = text;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static byte[] Derive(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 32);

    private static (byte[] Hash, byte[] Salt) Prepare(string password)
    {
        if (password is not { Length: >= 8 and <= 1024 })
            throw new HubException(400, "invalid_password");
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        return (Derive(password, salt), salt);
    }

    private static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static HubUser ReadUser(SqliteDataReader row) =>
        new(row.GetString(0), row.GetString(1), row.GetBoolean(2), row.GetBoolean(3));

    private static HubUser Fetch(SqliteConnection db, SqliteTransaction? tx, string userId)
    {
        using var command = Sql(db, tx, """
            SELECT user_id, username, is_admin, disabled FROM hub_users WHERE user_id = $id
            """, ("$id", userId));
        using var row = command.ExecuteReader();
        return row.Read() ? ReadUser(row) : throw new HubException(404, "user_not_found");
    }

    public HubUser GetUser(string userId)
    {
        using var db = _db.Open();
        return Fetch(db, null, userId);
    }

    public IReadOnlyList<HubUser> ListUsers()
    {
        using var db = _db.Open();
        using var command = Sql(db, null, "SELECT user_id, username, is_admin, disabled FROM hub_users ORDER BY username");
        using var rows = command.ExecuteReader();
        var users = new List<HubUser>();
        while (rows.Read())
            users.Add(ReadUser(rows));
        return users;
    }

    private static bool AnyUsers(SqliteConnection db, SqliteTransaction? tx)
    {
        using var command = Sql(db, tx, "SELECT 1 FROM hub_users LIMIT 1");
        return command.ExecuteScalar() != null;
    }

    public bool HasUsers()
    {
        using var db = _db.Open();
        return AnyUsers(db, null);
    }

    public HubUser InitializeAdmin(string username, string password) =>
        Insert(username, password, isAdmin: true, bootstrap: true);

    public HubUser CreateUser(string username, string password, bool isAdmin = false) =>
        Insert(username, password, isAdmin, bootstrap: false);

    private HubUser Insert(string username, string password, bool isAdmin, bool bootstrap, string? codeHash = null)
    {
        username = username?.Trim() ?? "";
        if (username.Length is < 1 or > 64 || username.Any(char.IsControl))
            throw new HubException(400, "invalid_username");

        // Expensive password work precedes the write lock. All admission decisions run inside it.
        var (hash, salt) = Prepare(password);
        var user = new HubUser(Guid.NewGuid().ToString("N"), username, isAdmin, false);
        using var db = _db.Open();
        using var tx = db.BeginTransaction(deferred: false);
        if (AnyUsers(db, tx) == bootstrap)
            throw new HubException(409, bootstrap ? "already_initialized" : "bootstrap_required");

        if (codeHash != null)
            CheckInvitation(db, tx, codeHash);

        using var insert = Sql(db, tx, """
            INSERT INTO hub_users (user_id, username, password_hash, password_salt, is_admin)
            VALUES ($id, $username, $hash, $salt, $admin) ON CONFLICT(username) DO NOTHING
            """, ("$id", user.UserId), ("$username", username), ("$hash", hash), ("$salt", salt), ("$admin", isAdmin));
        if (insert.ExecuteNonQuery() != 1)
            throw new HubException(409, "username_taken");

        if (codeHash != null)
        {
            using var consume = Sql(db, tx, """
                UPDATE hub_invitations SET used_by = $user
                WHERE code_hash = $hash AND used_by IS NULL AND revoked = 0 AND expires_at > $now
                """, ("$user", user.UserId), ("$hash", codeHash), ("$now", _db.Clock.GetUtcNow().UtcTicks));
            if (consume.ExecuteNonQuery() != 1)
                throw new HubException(410, "invitation_expired");
        }
        tx.Commit();
        return user;
    }

    public HubUser UpdateUser(string userId, bool? isAdmin = null, bool? disabled = null)
    {
        using var db = _db.Open();
        using var tx = db.BeginTransaction(deferred: false);
        var current = Fetch(db, tx, userId);
        var next = current with { IsAdmin = isAdmin ?? current.IsAdmin, Disabled = disabled ?? current.Disabled };
        if (current == next)
            return current;
        if (current.IsAdmin && !current.Disabled && (!next.IsAdmin || next.Disabled))
        {
            using var another = Sql(db, tx, """
                SELECT 1 FROM hub_users WHERE is_admin = 1 AND disabled = 0 AND user_id <> $id LIMIT 1
                """, ("$id", userId));
            if (another.ExecuteScalar() == null)
                throw new HubException(409, "last_admin");
        }
        using var update = Sql(db, tx, """
            UPDATE hub_users SET is_admin = $admin, disabled = $disabled, revision = revision + 1 WHERE user_id = $id
            """, ("$admin", next.IsAdmin), ("$disabled", next.Disabled), ("$id", userId));
        update.ExecuteNonQuery();
        CommitRevocation(db, tx, userId);
        return next;
    }

    public void ResetPassword(string userId, string password)
    {
        var (hash, salt) = Prepare(password);
        using var db = _db.Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var update = Sql(db, tx, """
            UPDATE hub_users SET password_hash = $hash, password_salt = $salt, revision = revision + 1 WHERE user_id = $id
            """, ("$hash", hash), ("$salt", salt), ("$id", userId));
        if (update.ExecuteNonQuery() != 1)
            throw new HubException(404, "user_not_found");
        CommitRevocation(db, tx, userId);
    }
}
