using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    // Review the same durable bytes in every process. A partial response can change in place without
    // changing its message ID, sequence, size, row count or even the chat's current timestamp.
    private static SessionSnapshot SessionRow(Database db, SqliteConnection connection, string payload,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var chat = Decode<ChatSpec>(payload);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Number(long value)
        {
            Span<byte> bytes = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
            hash.AppendData(bytes);
        }

        void Field(string? text)
        {
            if (text == null) { Number(-1); return; }
            var bytes = Encoding.UTF8.GetBytes(text);
            Number(bytes.Length);
            hash.AppendData(bytes);
        }

        Field("QwenPaw.Sessions.v1");
        Field(Path.GetFullPath(connection.DataSource));
        Field(payload);
        Field(SessionDelivery(db, chat.Id));
        int count = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            // SQLite's incremental I/O also supports stored TEXT. Avoid materializing messages,
            // attachments or complete transcripts on both the read and guarded write paths.
            void IncludeMessage(long rowId)
            {
                token.ThrowIfCancellationRequested();
                using var stream = new SqliteBlob(connection, "messages", "payload", rowId, readOnly: true);
                Number(stream.Length);
                int bytes;
                while ((bytes = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, bytes);
                }
            }

            // SQLite cannot open incremental blobs on a table with generated columns.
            foreach (var run in db.Query("SELECT CAST(payload AS BLOB) FROM runs WHERE chat_id = $1 ORDER BY id",
                row => row.GetFieldValue<byte[]>(0), chat.Id))
            {
                token.ThrowIfCancellationRequested();
                Number(run.Length);
                hash.AppendData(run);
            }
            Number(-1);
            foreach (var message in db.Query("""
                SELECT seq, run_id FROM messages WHERE chat_id = $1 ORDER BY seq
                """, row => (Seq: row.GetInt64(0), Run: row.IsDBNull(1) ? null : row.GetString(1)), chat.Id))
            {
                Number(message.Seq);
                Field(message.Run);
                IncludeMessage(message.Seq);
                count = checked(count + 1);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        return new(chat, count, HasActiveRun(db, chat.Id), Convert.ToHexStringLower(hash.GetHashAndReset()));
    }
}
