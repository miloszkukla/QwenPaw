using Microsoft.Data.Sqlite;
using QwenPaw.Core;
using SQLitePCL;

namespace QwenPaw.Storage;

/// <summary>Stable identity of a neighboring message in the same chat and SQLite snapshot.</summary>
public sealed record HistoryPointer(long Seq, string MessageId);

/// <summary>A chronological slice of one chat. AnchorIndex is zero-based in Messages.</summary>
public sealed record HistoryWindow(ChatSpec Chat, IReadOnlyList<StoredMessage> Messages, int AnchorIndex,
    bool HasPrevious, bool HasNext)
{
    /// <summary>The closest older message outside this window.</summary>
    public HistoryPointer? Previous { get; init; }

    /// <summary>The closest newer message outside this window.</summary>
    public HistoryPointer? Next { get; init; }
}

public sealed partial class PawStore
{
    private const int PageBytes = 8 * 1024 * 1024;
    private const int SingleMessageBytes = 64 * 1024 * 1024;
    private readonly record struct Candidate(long Seq, long Bytes);

    /// <summary>
    /// Looks up a message inside one agent, chat and exact archive state. The anchor and nearest
    /// neighbors are complete records. A missing, moved or inaccessible message yields null.
    /// </summary>
    public Task<HistoryWindow?> HistoryAroundAsync(string agentId, string chatId, string messageId,
        bool archived = false, int before = 25, int after = 25, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(chatId);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentOutOfRangeException.ThrowIfNegative(before);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(before, 100);
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(after, 100);
        return ReadMessageSnapshot<HistoryWindow?>(db =>
        {
            var anchor = db.Query("""
                SELECT c.payload, m.seq, octet_length(m.payload)
                FROM messages m JOIN chats c ON c.id = m.chat_id
                WHERE c.agent_id = $1 AND c.archived = $2 AND m.chat_id = $3 AND m.message_id = $4
                """, row => new
            {
                Chat = Decode<ChatSpec>(row.GetString(0)),
                Seq = row.GetInt64(1),
                Bytes = row.GetInt64(2)
            }, agentId, archived, chatId, messageId).SingleOrDefault();
            if (anchor == null) return null;
            if (anchor.Bytes > SingleMessageBytes)
                throw new InvalidDataException("The selected message exceeds the 64 MiB history display limit.");

            Candidate[] Neighbors(bool previous, int count) => db.Query($"""
                SELECT seq, octet_length(payload) FROM messages
                WHERE chat_id = $1 AND seq {(previous ? "<" : ">")} $2
                ORDER BY seq {(previous ? "DESC" : "ASC")} LIMIT $3
                """, SizeOfMessage, chatId, anchor.Seq, count + 1).ToArray();

            var older = Neighbors(true, before);
            var newer = Neighbors(false, after);
            long remaining = PageBytes - anchor.Bytes;
            int left = 0, right = 0;
            // Expand from the anchor. Never skip a large neighbor to reach a cheaper, more distant one.
            for (int i = 0; i < Math.Max(before, after); i++)
            {
                if (left == i && i < before && i < older.Length && older[i].Bytes <= remaining)
                    remaining -= older[left++].Bytes;
                if (right == i && i < after && i < newer.Length && newer[i].Bytes <= remaining)
                    remaining -= newer[right++].Bytes;
            }

            var messages = db.Query("""
                SELECT seq, run_id, payload FROM messages
                WHERE chat_id = $1 AND seq BETWEEN $2 AND $3 ORDER BY seq
                """, row =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Stored(row);
            }, chatId, left == 0 ? anchor.Seq : older[left - 1].Seq,
                right == 0 ? anchor.Seq : newer[right - 1].Seq).ToArray();
            // The neighboring anchor can occupy the entire next window if the two messages
            // cannot fit on a single page. Resolve both identities within this read transaction.
            HistoryPointer? Pointer(Candidate[] side, int included)
            {
                if (included == side.Length) return null;
                long seq = side[included].Seq;
                var id = db.Scalar("SELECT message_id FROM messages WHERE chat_id = $1 AND seq = $2", chatId, seq);
                return new(seq, (string)id!);
            }

            var previous = Pointer(older, left);
            var next = Pointer(newer, right);
            return new(anchor.Chat, messages, left, previous != null, next != null)
            {
                Previous = previous,
                Next = next
            };
        }, cancellationToken);
    }

    private static Candidate SizeOfMessage(SqliteDataReader row) => new(row.GetInt64(0), row.GetInt64(1));

    // Microsoft.Data.Sqlite executes synchronously. Keep work off the UI thread and give each read
    // its own WAL snapshot so cancellation cannot interrupt a concurrent write on the main connection.
    private Task<T> ReadMessageSnapshot<T>(Func<Database, T> operation, CancellationToken token) =>
        ReadMessageSnapshot((db, _) => operation(db), token);

    private Task<T> ReadMessageSnapshot<T>(Func<Database, SqliteConnection, T> operation, CancellationToken token) => Task.Run(() =>
    {
        string path;
        while (!_gate.TryEnter(25)) token.ThrowIfCancellationRequested();
        try
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            path = _connection.DataSource;
        }
        finally { _gate.Exit(); }

        RejectDatabaseLinks(path);
        using var snapshot = Database.Open(path, SqliteOpenMode.ReadOnly);
        snapshot.DefaultTimeout = 1;
        if (token.CanBeCanceled)
            raw.sqlite3_progress_handler(snapshot.Handle!, 512, static state =>
                ((CancellationToken)state).IsCancellationRequested ? 1 : 0, token);
        try
        {
            token.ThrowIfCancellationRequested();
            using var transaction = snapshot.BeginTransaction(deferred: true);
            var result = operation(new Database(snapshot, transaction), snapshot);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (SqliteException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }, token);
}
