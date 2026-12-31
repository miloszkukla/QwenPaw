using Microsoft.Data.Sqlite;

namespace QwenPaw.Hub;

public sealed partial class HubAccounts
{
    /// <summary>Returns the generated codes once. Listing invitations never discloses usable credentials.</summary>
    public IReadOnlyList<HubInvitation> CreateInvitations(int count, TimeSpan lifetime)
    {
        if (count is < 1 or > 100 || lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromDays(90))
            throw new HubException(400, "invalid_invitation_batch");
        using var db = _db.Open();
        using var tx = db.BeginTransaction(deferred: false);
        if (!AnyUsers(db, tx))
            throw new HubException(409, "bootstrap_required");

        string batchId = Guid.NewGuid().ToString("N");
        var expires = _db.Clock.GetUtcNow() + lifetime;
        var issued = new List<HubInvitation>(count);
        for (int i = 0; i < count; i++)
        {
            var invitation = new HubInvitation(Guid.NewGuid().ToString("N"), NewSecret(), expires) { BatchId = batchId };
            using var insert = Sql(db, tx, """
                INSERT INTO hub_invitations (invitation_id, batch_id, code_hash, expires_at)
                VALUES ($id, $batch, $hash, $expires)
                """, ("$id", invitation.InvitationId), ("$batch", batchId),
                ("$hash", Digest(invitation.Code)), ("$expires", expires.UtcTicks));
            insert.ExecuteNonQuery();
            issued.Add(invitation);
        }
        tx.Commit();
        return issued;
    }

    public IReadOnlyList<HubInvitationInfo> ListInvitations()
    {
        using var db = _db.Open();
        using var select = Sql(db, null, """
            SELECT invitation_id, batch_id, expires_at, revoked, used_by FROM hub_invitations ORDER BY rowid DESC
            """);
        using var rows = select.ExecuteReader();
        var result = new List<HubInvitationInfo>();
        while (rows.Read())
        {
            result.Add(new HubInvitationInfo(rows.GetString(0), new DateTimeOffset(rows.GetInt64(2), TimeSpan.Zero),
                rows.GetBoolean(3), rows.IsDBNull(4) ? null : rows.GetString(4)) { BatchId = rows.GetString(1) });
        }
        return result;
    }

    public void RevokeInvitation(string invitationId)
    {
        using var db = _db.Open();
        using var revoke = Sql(db, null, """
            UPDATE hub_invitations SET revoked = 1 WHERE invitation_id = $id AND used_by IS NULL
            """, ("$id", invitationId));
        revoke.ExecuteNonQuery();
    }

    public void RevokeInvitationBatch(string batchId)
    {
        using var db = _db.Open();
        using var revoke = Sql(db, null, """
            UPDATE hub_invitations SET revoked = 1 WHERE batch_id = $id AND used_by IS NULL
            """, ("$id", batchId));
        revoke.ExecuteNonQuery();
    }

    public HubUser Register(string username, string password, string invitationCode)
    {
        if (invitationCode is not { Length: 64 })
            throw new HubException(404, "invitation_not_found");
        string hash = Digest(invitationCode);
        // Reject unusable codes before deriving a password, then recheck under the account creation lock.
        using (var db = _db.Open())
            CheckInvitation(db, null, hash);
        return Insert(username, password, isAdmin: false, bootstrap: false, codeHash: hash);
    }

    private void CheckInvitation(SqliteConnection db, SqliteTransaction? tx, string hash)
    {
        using var command = Sql(db, tx, """
            SELECT revoked, used_by, expires_at FROM hub_invitations WHERE code_hash = $hash
            """, ("$hash", hash));
        using var row = command.ExecuteReader();
        if (!row.Read())
            throw new HubException(404, "invitation_not_found");
        if (row.GetBoolean(0))
            throw new HubException(410, "invitation_revoked");
        if (!row.IsDBNull(1))
            throw new HubException(409, "invitation_used");
        if (row.GetInt64(2) <= _db.Clock.GetUtcNow().UtcTicks)
            throw new HubException(410, "invitation_expired");
    }
}
