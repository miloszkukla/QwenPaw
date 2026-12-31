using Microsoft.Data.Sqlite;

namespace QwenPaw.Hub;

public sealed partial class HubBudgets
{
    // One active row reserves capacity against both scopes. Observed usage is diagnostic until settlement.
    private const string Totals = """
        COALESCE(SUM(r.charged), 0),
        COALESCE(SUM(r.actual), 0),
        COALESCE(SUM(CASE WHEN r.status IN ('reserved','dispatched') THEN MAX(r.reserved,r.actual) ELSE 0 END), 0),
        COALESCE(SUM(CASE WHEN r.status='conservative' THEN r.charged ELSE 0 END), 0),
        COUNT(r.id)
        """;

    public HubBudgetSummary Summary(string userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        using var db = _db.Open();
        using var tx = db.BeginTransaction(deferred: true);
        var result = ReadSummary(tx, userId, Today()[..7]);
        tx.Commit();
        return result;
    }

    private HubBudgetSummary ReadSummary(SqliteTransaction tx, string userId, string period)
    {
        var member = ReadMembers(tx, userId, period, Limit(tx, DefaultMember)).SingleOrDefault()
            ?? throw new HubException(404, "hub_user_not_found");
        return new(member, ReadOrganization(tx, period), _zone.Id);
    }

    public HubBudgetReport Report()
    {
        using var db = _db.Open();
        using var tx = db.BeginTransaction(deferred: true);
        string period = Today()[..7];
        var memberLimit = Limit(tx, DefaultMember);
        var organization = ReadOrganization(tx, period);
        var members = ReadMembers(tx, null, period, memberLimit);
        var daily = new List<HubBudgetDay>();
        var models = new List<HubBudgetModel>();
        using (var command = Sql(tx, """
            SELECT day, SUM(charged) FROM hub_model_requests WHERE period=$period GROUP BY day ORDER BY day
            """, ("$period", period)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                daily.Add(new(reader.GetString(0), reader.GetInt64(1)));
        }
        using (var command = Sql(tx, """
            SELECT m.provider_id, m.model, SUM(m.input), SUM(m.output), SUM(m.cached)
            FROM hub_model_usage m JOIN hub_model_requests r ON m.request_id=r.id
            WHERE r.period=$period GROUP BY m.provider_id, m.model ORDER BY m.provider_id, m.model
            """, ("$period", period)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                models.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
                    reader.GetInt64(3), reader.GetInt64(4)));
        }
        tx.Commit();
        return new(organization, memberLimit, members, _zone.Id, daily, models);
    }

    private static long? EffectiveMemberLimit(SqliteTransaction tx, string userId)
    {
        using var query = Sql(tx, "SELECT token_limit FROM hub_token_budgets WHERE subject=$subject",
            ("$subject", userId));
        var configured = query.ExecuteScalar();
        return configured is null ? Limit(tx, DefaultMember) : configured as long?;
    }

    private static long? Limit(SqliteTransaction tx, string subject)
    {
        using var query = Sql(tx, "SELECT token_limit FROM hub_token_budgets WHERE subject=$subject",
            ("$subject", subject));
        return query.ExecuteScalar() as long?;
    }

    private static HubBudgetUsage ReadOrganization(SqliteTransaction tx, string period)
    {
        var limit = Limit(tx, Organization);
        using var query = Sql(tx, $"SELECT {Totals} FROM hub_model_requests r WHERE r.period=$period",
            ("$period", period));
        using var reader = query.ExecuteReader();
        reader.Read();
        return ReadUsage(reader, Organization, period, limit, false);
    }

    private static List<HubBudgetUsage> ReadMembers(SqliteTransaction tx, string? userId, string period, long? memberLimit)
    {
        using var query = Sql(tx, $"""
            SELECT {Totals}, u.user_id, b.subject, b.token_limit
            FROM hub_users u
            LEFT JOIN hub_model_requests r ON r.user_id=u.user_id AND r.period=$period
            LEFT JOIN hub_token_budgets b ON b.subject=u.user_id
            WHERE ($user IS NULL OR u.user_id=$user)
            GROUP BY u.user_id ORDER BY u.user_id
            """, ("$period", period), ("$user", userId));
        using var reader = query.ExecuteReader();
        var result = new List<HubBudgetUsage>();
        while (reader.Read())
        {
            bool inherits = reader.IsDBNull(6);
            long? limit = inherits ? memberLimit : reader.IsDBNull(7) ? null : reader.GetInt64(7);
            result.Add(ReadUsage(reader, reader.GetString(5), period, limit, inherits));
        }
        return result;
    }

    private static HubBudgetUsage ReadUsage(SqliteDataReader reader, string subject, string period,
        long? limit, bool inherits) => new(subject, period, limit, inherits, reader.GetInt64(0),
            reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
}
