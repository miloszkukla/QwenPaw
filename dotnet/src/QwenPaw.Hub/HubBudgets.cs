using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Hub;

/// <summary>Admission and accounting for one Hub. A reservation belongs to its admission month.</summary>
public sealed partial class HubBudgets
{
    public const string Organization = "organization";
    public const string DefaultMember = "default";

    private readonly HubDatabase _db;
    private readonly TimeZoneInfo _zone;
    private static readonly ConditionalWeakTable<HubDatabase, Lazy<bool>> Initialized = new();

    public HubBudgets(HubDatabase db, TimeZoneInfo? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        _db = db;
        _zone = timeZone ?? TimeZoneInfo.Utc;
        // The database holds an exclusive owner lease. Recover once per lease, never on a second facade.
        _ = Initialized.GetValue(db, static database => new(() => Initialize(database))).Value;
    }

    private static bool Initialize(HubDatabase database)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var schema = Sql(tx, """
            CREATE TABLE IF NOT EXISTS hub_token_budgets (
                subject TEXT PRIMARY KEY NOT NULL,
                token_limit INTEGER CHECK(token_limit >= 0)
            );
            CREATE TABLE IF NOT EXISTS hub_model_requests (
                id TEXT PRIMARY KEY NOT NULL,
                user_id TEXT NOT NULL REFERENCES hub_users(user_id),
                provider_id TEXT NOT NULL,
                model TEXT NOT NULL,
                period TEXT NOT NULL,
                day TEXT NOT NULL,
                reserved INTEGER NOT NULL CHECK(reserved > 0),
                verified INTEGER NOT NULL,
                actual INTEGER NOT NULL DEFAULT 0 CHECK(actual >= 0),
                charged INTEGER NOT NULL DEFAULT 0 CHECK(charged >= 0),
                status TEXT NOT NULL CHECK(status IN ('reserved','dispatched','released','settled','conservative'))
            );
            CREATE INDEX IF NOT EXISTS hub_requests_period ON hub_model_requests(period, user_id);
            CREATE INDEX IF NOT EXISTS hub_requests_active ON hub_model_requests(status)
                WHERE status IN ('reserved','dispatched');
            CREATE TABLE IF NOT EXISTS hub_model_usage (
                request_id TEXT NOT NULL REFERENCES hub_model_requests(id),
                provider_id TEXT NOT NULL,
                model TEXT NOT NULL,
                input INTEGER NOT NULL,
                output INTEGER NOT NULL,
                cached INTEGER NOT NULL,
                PRIMARY KEY(request_id, provider_id, model)
            );
            """);
        schema.ExecuteNonQuery();
        Finish(tx, null, exact: false);
        tx.Commit();
        return true;
    }

    public IAgentLoop Wrap(string userId, IAgentLoop inner, HubBudgetPolicy? policy = null,
        CancellationToken stopping = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(inner);
        if (policy is { MaxTokensPerTurn: <= 0 })
            throw new ArgumentOutOfRangeException(nameof(policy));
        return new BudgetedLoop(this, userId, inner, policy, stopping);
    }

    /// <summary>Null is explicitly unlimited. Removing a member override restores inheritance.</summary>
    public void SetLimit(string subject, long? tokenLimit, bool inherit = false)
    {
        if (string.IsNullOrWhiteSpace(subject) || tokenLimit < 0 ||
            inherit && (tokenLimit != null || subject is Organization or DefaultMember))
            throw new HubException(400, "hub_invalid_budget");

        using var db = _db.Open();
        using var tx = db.BeginTransaction(deferred: false);
        if (subject is not (Organization or DefaultMember))
            RequireMember(tx, subject, active: false);
        using var command = inherit
            ? Sql(tx, "DELETE FROM hub_token_budgets WHERE subject=$subject", ("$subject", subject))
            : Sql(tx, """
                INSERT INTO hub_token_budgets(subject, token_limit) VALUES ($subject, $limit)
                ON CONFLICT(subject) DO UPDATE SET token_limit=excluded.token_limit
                """, ("$subject", subject), ("$limit", tokenLimit));
        command.ExecuteNonQuery();
        tx.Commit();
    }

    internal HubBudgetReservation Reserve(string userId, TurnRequest request, HubBudgetPolicy? policy)
    {
        if (policy?.Covers?.Invoke(request) == false)
            throw new HubException(403, "hub_budget_policy_mismatch");
        if (request.MaxSteps < 1 || policy is { MaxTokensPerTurn: <= 0 })
            throw new HubException(400, "hub_invalid_budget");
        long tokens = policy?.MaxTokensPerTurn ?? Estimate(request);
        bool verified = policy?.Verified == true;

        using var db = _db.Open();
        using var tx = db.BeginTransaction(deferred: false);
        RequireMember(tx, userId, active: true);
        string day = Today();
        var summary = ReadSummary(tx, userId, day[..7]);
        if (summary.Member.TokenLimit != null || summary.Organization.TokenLimit != null)
        {
            if (!verified || BoundFailed(tx, request.Provider, tokens))
                throw new HubException(409, "hub_budget_unverified");
            if (summary.Member.Remaining < tokens || summary.Organization.Remaining < tokens)
                throw new HubException(429, "hub_budget_exceeded");
        }

        // Even an unlimited account must fit the exact signed integer ledger.
        if (long.MaxValue - summary.Organization.Charged - summary.Organization.Reserved < tokens)
            throw new HubException(409, "hub_budget_overflow");
        string id = Guid.NewGuid().ToString("N");
        using var command = Sql(tx, """
            INSERT INTO hub_model_requests(id, user_id, provider_id, model, period, day, reserved, verified, status)
            VALUES ($id, $user, $provider, $model, $period, $day, $tokens, $verified, 'reserved')
            """, ("$id", id), ("$user", userId), ("$provider", request.Provider.Id), ("$model", request.Provider.Model),
            ("$period", day[..7]), ("$day", day), ("$tokens", tokens), ("$verified", verified));
        command.ExecuteNonQuery();
        tx.Commit();
        return new(id, tokens, verified);
    }

    private static bool BoundFailed(SqliteTransaction tx, ProviderProfile provider, long tokens)
    {
        // A provider that exceeded this bound requires a larger host reservation before reuse.
        using var query = Sql(tx, """
            SELECT 1 FROM hub_model_requests
            WHERE provider_id=$provider AND model=$model AND verified=1 AND actual>reserved AND actual>$tokens LIMIT 1
            """, ("$provider", provider.Id), ("$model", provider.Model), ("$tokens", tokens));
        return query.ExecuteScalar() != null;
    }

    private static long Estimate(TurnRequest request)
    {
        // Only used when both budgets are unlimited. Profile hints are not enforceable bounds.
        static long Size(ProviderProfile provider) =>
            Math.Max(1L, provider.ContextSize) + Math.Max(0L, provider.MaxTokens);
        long step = Size(request.Provider) + (request.Fallback == null ? 0 : Size(request.Fallback));
        return step > long.MaxValue / request.MaxSteps ? long.MaxValue : step * request.MaxSteps;
    }

    internal void Dispatch(HubBudgetReservation reservation)
    {
        using var db = _db.Open();
        using var tx = db.BeginTransaction(deferred: false);
        // A limit may have become finite after an unbounded turn was admitted.
        if (!reservation.Verified)
        {
            using var owner = Sql(tx, "SELECT user_id FROM hub_model_requests WHERE id=$id", ("$id", reservation.Id));
            if (owner.ExecuteScalar() is not string userId)
                throw new HubException(409, "hub_budget_closed");
            if (Limit(tx, Organization) != null || EffectiveMemberLimit(tx, userId) != null)
                throw new HubException(409, "hub_budget_unverified");
        }
        using var command = Sql(tx, """
            UPDATE hub_model_requests SET status='dispatched'
            WHERE id=$id AND status='reserved'
              AND EXISTS(SELECT 1 FROM hub_users WHERE user_id=hub_model_requests.user_id AND disabled=0)
            """, ("$id", reservation.Id));
        if (command.ExecuteNonQuery() != 1)
            throw new HubException(403, "hub_budget_dispatch_denied");
        tx.Commit();
    }

    internal void Record(HubBudgetReservation reservation, ProviderProfile provider, TokenUsage usage)
    {
        using var db = _db.Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var update = Sql(tx, """
            UPDATE hub_model_requests SET actual=actual+$tokens
            WHERE id=$id AND status='dispatched' RETURNING actual
            """, ("$id", reservation.Id), ("$tokens", (long)usage.InputTokens + usage.OutputTokens));
        if (update.ExecuteScalar() is not long actual)
            throw new HubException(409, "hub_budget_closed");
        using var breakdown = Sql(tx, """
            INSERT INTO hub_model_usage(request_id, provider_id, model, input, output, cached)
            VALUES ($id, $provider, $model, $input, $output, $cached)
            ON CONFLICT(request_id, provider_id, model) DO UPDATE SET
                input=input+excluded.input, output=output+excluded.output, cached=cached+excluded.cached
            """, ("$id", reservation.Id), ("$provider", provider.Id), ("$model", provider.Model),
            ("$input", usage.InputTokens), ("$output", usage.OutputTokens), ("$cached", usage.CachedTokens));
        breakdown.ExecuteNonQuery();
        tx.Commit();
        if (reservation.Verified && actual > reservation.Reserved)
            throw new HubException(409, "hub_budget_bound_exceeded");
    }

    internal void Settle(HubBudgetReservation reservation, bool exact)
    {
        using var db = _db.Open();
        using var tx = db.BeginTransaction(deferred: false);
        Finish(tx, reservation.Id, exact);
        tx.Commit();
    }

    private static void Finish(SqliteTransaction tx, string? id, bool exact)
    {
        using var command = Sql(tx, """
            UPDATE hub_model_requests SET
                charged=CASE WHEN status='reserved' THEN 0 WHEN $exact THEN actual ELSE MAX(reserved,actual) END,
                status=CASE WHEN status='reserved' THEN 'released' WHEN $exact THEN 'settled' ELSE 'conservative' END
            WHERE ($id IS NULL OR id=$id) AND status IN ('reserved','dispatched')
            """, ("$id", id), ("$exact", exact));
        command.ExecuteNonQuery();
    }

    private static void RequireMember(SqliteTransaction tx, string userId, bool active)
    {
        using var query = Sql(tx, "SELECT disabled FROM hub_users WHERE user_id=$user", ("$user", userId));
        if (query.ExecuteScalar() is not long disabled)
            throw new HubException(404, "hub_user_not_found");
        if (active && disabled != 0)
            throw new HubException(403, "hub_account_disabled");
    }

    private string Today() =>
        TimeZoneInfo.ConvertTime(_db.Clock.GetUtcNow(), _zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static SqliteCommand Sql(SqliteTransaction tx, string text, params (string Name, object? Value)[] parameters)
    {
        var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = text;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}
