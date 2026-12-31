using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace QwenPaw.Hub;

public sealed partial class HubAccounts
{
    private readonly Dictionary<string, HashSet<HubAccountLease>> _leases = new(StringComparer.Ordinal);

    private static void CheckScope(HubScope scope)
    {
        if (scope == 0 || (scope & ~HubScope.All) != 0)
            throw new HubException(400, "invalid_scope");
    }

    public HubSession Login(string username, string password, HubScope scope = HubScope.All)
    {
        CheckScope(scope);
        if (password is not { Length: >= 8 and <= 1024 } || string.IsNullOrWhiteSpace(username))
            throw new HubException(401, "invalid_credentials");

        using var db = _db.Open();
        HubUser? user = null;
        byte[] salt = new byte[16];
        byte[] expected = new byte[32];
        long revision = 0;
        using (var find = Sql(db, null, """
            SELECT user_id, username, is_admin, disabled, password_salt, password_hash, revision
            FROM hub_users WHERE username = $username
            """, ("$username", username.Trim())))
        using (var row = find.ExecuteReader())
        {
            if (row.Read())
            {
                user = ReadUser(row);
                salt = (byte[])row[4];
                expected = (byte[])row[5];
                revision = row.GetInt64(6);
            }
        }

        // Derive once even for absent or disabled users, outside of the write transaction.
        if (!CryptographicOperations.FixedTimeEquals(Derive(password, salt), expected) || user == null || user.Disabled)
            throw new HubException(401, "invalid_credentials");

        string token = NewSecret();
        using var tx = db.BeginTransaction(deferred: false);
        var now = _db.Clock.GetUtcNow();
        var expires = now.AddDays(7);
        using var cleanup = Sql(db, tx, "DELETE FROM hub_sessions WHERE expires_at <= $now", ("$now", now.UtcTicks));
        cleanup.ExecuteNonQuery();

        // A reset or authorization change during password verification invalidates this login attempt.
        using var insert = Sql(db, tx, """
            INSERT INTO hub_sessions (token_hash, user_id, scope, expires_at)
            SELECT $hash, user_id, $scope, $expiry FROM hub_users
            WHERE user_id = $id AND revision = $revision AND disabled = 0
            """, ("$hash", Digest(token)), ("$scope", (int)scope), ("$expiry", expires.UtcTicks),
            ("$id", user.UserId), ("$revision", revision));
        if (insert.ExecuteNonQuery() != 1)
            throw new HubException(401, "invalid_credentials");
        tx.Commit();
        return new(token, user, scope, expires);
    }

    public HubAccountLease Require(string token, HubScope scope)
    {
        CheckScope(scope);
        if (token is not { Length: 64 })
            throw new HubException(401, "invalid_session");
        string hash = Digest(token);
        // Keep the lookup and lease registration indivisible with respect to post-commit cancellation.
        lock (_leases)
        {
            using var db = _db.Open();
            using var find = Sql(db, null, """
                SELECT u.user_id, u.username, u.is_admin, u.disabled, s.scope, s.expires_at
                FROM hub_sessions s JOIN hub_users u ON u.user_id = s.user_id
                WHERE s.token_hash = $hash AND u.disabled = 0
                """, ("$hash", hash));
            using var row = find.ExecuteReader();
            if (!row.Read())
                throw new HubException(401, "invalid_session");
            TimeSpan remaining = new DateTimeOffset(row.GetInt64(5), TimeSpan.Zero) - _db.Clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
                throw new HubException(401, "invalid_session");
            var granted = (HubScope)row.GetInt32(4);
            if ((scope & granted) != scope)
                throw new HubException(403, "insufficient_scope");
            var lease = new HubAccountLease(ReadUser(row), granted, remaining, _db.Clock, item => Release(hash, item));
            if (!_leases.TryGetValue(hash, out var active))
                _leases.Add(hash, active = []);
            active.Add(lease);
            return lease;
        }
    }

    private void Release(string hash, HubAccountLease lease)
    {
        lock (_leases)
        {
            if (_leases.TryGetValue(hash, out var active) && active.Remove(lease) && active.Count == 0)
                _leases.Remove(hash);
        }
    }

    private void Cancel(string hash)
    {
        HashSet<HubAccountLease>? active;
        lock (_leases)
        {
            if (!_leases.Remove(hash, out active))
                return;
        }
        foreach (var lease in active)
            lease.Revoke();
    }

    public void Logout(string token)
    {
        if (token is not { Length: 64 })
            return;
        string hash = Digest(token);
        using var db = _db.Open();
        using var remove = Sql(db, null, "DELETE FROM hub_sessions WHERE token_hash = $hash", ("$hash", hash));
        remove.ExecuteNonQuery();
        Cancel(hash);
    }

    public void RevokeSessions(string userId)
    {
        using var db = _db.Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var update = Sql(db, tx, "UPDATE hub_users SET revision = revision + 1 WHERE user_id = $id", ("$id", userId));
        if (update.ExecuteNonQuery() != 1)
            throw new HubException(404, "user_not_found");
        CommitRevocation(db, tx, userId);
    }

    private void CommitRevocation(SqliteConnection db, SqliteTransaction tx, string userId)
    {
        var hashes = new List<string>();
        using var remove = Sql(db, tx, """
            DELETE FROM hub_sessions WHERE user_id = $user RETURNING token_hash
            """, ("$user", userId));
        using (var rows = remove.ExecuteReader())
        {
            while (rows.Read())
                hashes.Add(rows.GetString(0));
        }
        tx.Commit();
        // Cancel only deleted tokens. A new login after commit must survive this revocation.
        foreach (string hash in hashes)
            Cancel(hash);
    }
}
