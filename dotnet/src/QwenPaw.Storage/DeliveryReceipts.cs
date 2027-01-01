using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Core;

[assembly: InternalsVisibleTo("QwenPaw.Host")]

namespace QwenPaw.Storage;

public enum DeliveryState { Sending, Confirmed, Uncertain, NoReply }

/// <summary>Local evidence of a single channel reply attempt. A resolution annotates the original outcome.</summary>
public sealed record DeliveryReceipt(string Id, string AgentId, string Channel, string ChatId, string RunId,
    DeliveryState State, DateTimeOffset ClaimedAt, DateTimeOffset? FinishedAt = null, int AcknowledgementCount = 0,
    string? Reason = null, string? ResolutionNote = null, DateTimeOffset? ResolvedAt = null)
{
    public const int MaxNoteLength = 8192;

    [JsonIgnore]
    public bool NeedsReview => State == DeliveryState.Uncertain && ResolvedAt == null;
}

public sealed partial class PawStore
{
    private static string DeliveryPrefix(string agentId, string scope) =>
        $"delivery:channel:v1:{agentId}:{scope}:";

    private static string? DeliveryScope(Database db, string agentId)
    {
        if (db.Scalar("SELECT value FROM settings WHERE key = $1", "variable-scope:" + agentId) is not string scope)
            return null;
        return Guid.TryParseExact(scope, "N", out _) ? scope : throw new InvalidDataException("Invalid agent scope.");
    }

    private static bool Received(Database db, string agentId, string scope, string key)
    {
        if (DeliveryScope(db, agentId) != scope)
            throw new InvalidOperationException("The listener belongs to a removed agent. Restart the listener.");
        return db.Scalar("SELECT 1 FROM settings WHERE key = $1", key) != null;
    }

    internal bool Received(string agentId, string scope, string key) =>
        Read(db => Received(db, agentId, scope, key));

    internal bool TryClaimDelivery(string scope, string key, DeliveryReceipt claim) => Write(db =>
    {
        if (Received(db, claim.AgentId, scope, key)) return false;
        if (db.Scalar("""
            SELECT 1 FROM runs JOIN chats ON runs.chat_id = chats.id
            WHERE runs.id = $1 AND chats.id = $2 AND chats.agent_id = $3 AND chats.channel = $4
                AND runs.state = 'Completed'
            """, claim.RunId, claim.ChatId, claim.AgentId, claim.Channel) == null)
            throw new InvalidOperationException("The channel run is no longer available.");

        // Keep the original received: digest and value for compatibility with older profiles and hosts.
        db.Execute("INSERT INTO settings(key, value) VALUES ($1, $2)", key, claim.RunId);
        db.Execute("INSERT INTO settings(key, value) VALUES ($1, $2)",
            DeliveryPrefix(claim.AgentId, scope) + claim.Id, JsonSerializer.Serialize(claim, Json));
        return true;
    });

    internal void FinishDelivery(string scope, DeliveryReceipt claim, int count, string? reason) => Write(db =>
    {
        if (DeliveryScope(db, claim.AgentId) != scope)
            throw new InvalidOperationException("The channel agent was removed during delivery.");
        var key = DeliveryPrefix(claim.AgentId, scope) + claim.Id;
        if (db.Scalar("SELECT value FROM settings WHERE key = $1", key) is not string value ||
            Decode<DeliveryReceipt>(value) != claim || claim.State != DeliveryState.Sending)
            throw new InvalidOperationException("The original delivery claim is no longer available.");
        UpdateDelivery(db, key, claim with
        {
            State = reason == null ? DeliveryState.Confirmed : DeliveryState.Uncertain,
            FinishedAt = DateTimeOffset.UtcNow,
            AcknowledgementCount = count,
            Reason = reason
        });
    });

    private static void UpdateDelivery(Database db, string key, DeliveryReceipt receipt) =>
        db.Execute("UPDATE settings SET value = $2 WHERE key = $1", key, JsonSerializer.Serialize(receipt, Json));

    // The owner holds a handle across awaits, never mutex ownership. The OS drops it on process exit.
    private string LeaseName(string id)
    {
        // A restored copy can briefly have the very same receipt ID as its live source.
        var path = Read(_ => _connection.DataSource);
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        return "QwenPaw.Delivery." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path + "\0" + id)));
    }

    internal Mutex BeginChannelEvent(string scope, string digest, out bool first) =>
        new(false, LeaseName(scope + ":" + digest), ProfileSynchronization.Scope, out first);

    internal Mutex DeliveryLease(string id) => new(false, LeaseName(id), ProfileSynchronization.Scope);

    private DeliveryReceipt InspectDelivery(string agentId, string prefix, string key, string value,
        out bool interrupted)
    {
        interrupted = false;
        var row = Decode<DeliveryReceipt>(value);
        if (row.AgentId != agentId || !Guid.TryParseExact(row.Id, "N", out _) || key != prefix + row.Id)
            throw new InvalidDataException("Invalid delivery receipt identity.");
        if (row.State != DeliveryState.Sending) return row;
        if (Mutex.TryOpenExisting(LeaseName(row.Id), ProfileSynchronization.Scope, out var lease))
        {
            lease.Dispose();
            return row;
        }
        interrupted = true;
        return row with { State = DeliveryState.Uncertain, FinishedAt = DateTimeOffset.UtcNow, Reason = "interrupted" };
    }

    internal IReadOnlyList<DeliveryReceipt> DeliveryReceipts(string agentId, string? channel, bool unresolvedOnly,
        int limit, int offset) => Write<IReadOnlyList<DeliveryReceipt>>(db =>
    {
        if (DeliveryScope(db, agentId) is not { } scope) return [];
        var prefix = DeliveryPrefix(agentId, scope);
        var page = new List<DeliveryReceipt>(limit);
        var interrupted = new List<DeliveryReceipt>();
        // Stream newest rowids first instead of sorting every historical note into a temporary table.
        var rows = db.Query("""
            SELECT key, value FROM settings NOT INDEXED
            WHERE key >= $1 AND key < $2 AND ($3 IS NULL OR json_extract(value, '$.Channel') = $3)
                AND ($4 = 0 OR (json_extract(value, '$.ResolvedAt') IS NULL
                    AND json_extract(value, '$.State') IN ('Sending','Uncertain')))
            ORDER BY rowid DESC
            """, r => (Key: r.GetString(0), Value: r.GetString(1)), prefix, prefix[..^1] + ";", channel, unresolvedOnly);
        foreach (var (key, value) in rows)
        {
            var receipt = InspectDelivery(agentId, prefix, key, value, out bool recovered);
            if (unresolvedOnly && !receipt.NeedsReview) continue;
            if (offset > 0) { offset--; continue; }
            if (recovered) interrupted.Add(receipt);
            page.Add(receipt);
            if (page.Count == limit) break;
        }
        foreach (var row in interrupted) UpdateDelivery(db, prefix + row.Id, row);
        return page;
    });

    internal DeliveryReceipt? InspectDelivery(string agentId, string id, string? resolution = null) =>
        Write<DeliveryReceipt?>(db =>
        {
            if (!Guid.TryParseExact(id, "N", out _) || DeliveryScope(db, agentId) is not { } scope) return null;
            var prefix = DeliveryPrefix(agentId, scope);
            var key = prefix + id;
            if (db.Scalar("SELECT value FROM settings WHERE key = $1", key) is not string value) return null;
            var receipt = InspectDelivery(agentId, prefix, key, value, out bool recovered);
            if (resolution != null)
            {
                if (receipt.State != DeliveryState.Uncertain)
                    throw new InvalidOperationException("Only an uncertain delivery can be reconciled.");
                receipt = receipt with { ResolutionNote = resolution, ResolvedAt = DateTimeOffset.UtcNow };
            }
            if (resolution != null || recovered) UpdateDelivery(db, key, receipt);
            return receipt;
        });
}
