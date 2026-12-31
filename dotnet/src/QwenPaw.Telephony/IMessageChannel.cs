using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Mail;
using System.Text;
using Microsoft.Data.Sqlite;
using QwenPaw.Channels;

namespace QwenPaw.Telephony;

/// <summary>Poll new direct iMessages from a read-only chat.db and send text using a trusted imsg.</summary>
public sealed class IMessageChannel : ITextChannel
{
    private const string Prefix = "imessage:";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly TelephonyAccess _access;
    private readonly IMessageFile _database;
    private readonly IMessageFile _executable;
    private readonly string _botPrefix;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _commandTimeout;
    private readonly CancellationTokenSource _stop = new();
    private long? _cursor;
    private Row? _pending;
    private int _running;
    private int _disposed;

    public IMessageChannel(TelephonyAccess access, string databasePath, string executablePath,
        TimeSpan? pollInterval = null, string botPrefix = "")
        : this(access, databasePath, executablePath, OperatingSystem.IsMacOS(), pollInterval, botPrefix) { }

    internal IMessageChannel(TelephonyAccess access, string databasePath, string executablePath, bool isMacOS,
        TimeSpan? pollInterval = null, string botPrefix = "", TimeSpan? commandTimeout = null)
    {
        if (!isMacOS) throw new PlatformNotSupportedException("iMessage requires macOS and an installed imsg.");
        _access = access ?? throw new ArgumentNullException(nameof(access));
        _botPrefix = botPrefix ?? throw new ArgumentNullException(nameof(botPrefix));
        _interval = pollInterval ?? TimeSpan.FromSeconds(1);
        if (_interval < TimeSpan.FromMilliseconds(1) || _interval.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(pollInterval));
        _commandTimeout = commandTimeout ?? TimeSpan.FromSeconds(30);
        _database = new IMessageFile(databasePath, executable: false);
        _executable = new IMessageFile(executablePath, executable: true);
    }

    public string Name => "imessage";

    private sealed record Row(long Id, IncomingMessage? Message);

    // Advance past rejected rows too. A direct chat (style 45) must have exactly one
    // participant matching the message handle and no second conversation binding.
    private const string Query = """
        SELECT m.ROWID, c.ROWID, h.id,
            CASE WHEN m.is_from_me = 0 AND m.service COLLATE BINARY = 'iMessage'
                AND h.service COLLATE BINARY = 'iMessage'
                AND c.service_name COLLATE BINARY = 'iMessage' AND c.style = 45
                AND c.chat_identifier COLLATE BINARY = h.id
                AND typeof(m.text) = 'text' AND length(CAST(m.text AS BLOB)) BETWEEN 1 AND 65536
                AND (SELECT COUNT(*) FROM chat_handle_join WHERE chat_id = c.ROWID) = 1
                AND EXISTS (SELECT 1 FROM chat_handle_join
                            WHERE chat_id = c.ROWID AND handle_id = h.ROWID)
            THEN m.text END
        FROM message m
        LEFT JOIN chat_message_join j ON j.message_id = m.ROWID
            AND (SELECT COUNT(*) FROM chat_message_join WHERE message_id = m.ROWID) = 1
        LEFT JOIN chat c ON c.ROWID = j.chat_id
        LEFT JOIN handle h ON h.ROWID = m.handle_id
            AND typeof(h.id) = 'text' AND length(CAST(h.id AS BLOB)) BETWEEN 1 AND 254
        WHERE m.ROWID > $cursor ORDER BY m.ROWID LIMIT 64
        """;

    public async Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        using var lifetime = Lifetime(cancellationToken);
        var token = lifetime.Token;
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("iMessage is already receiving.");
        try
        {
            _database.Verify();
            var options = new SqliteConnectionStringBuilder
            {
                DataSource = _database.FullPath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 1
            };
            using var db = new SqliteConnection(options.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF;";
            command.ExecuteNonQuery();
            command.CommandText = "SELECT IFNULL(MAX(ROWID), 0) FROM message";
            _cursor ??= (long)command.ExecuteScalar()!;
            command.CommandText = Query;
            var cursor = command.Parameters.Add("$cursor", SqliteType.Integer);

            while (true)
            {
                token.ThrowIfCancellationRequested();
                _database.Verify();
                if (_pending is { } pending)
                    await AcceptAsync(pending, handler, token);

                cursor.Value = _cursor;
                var rows = ReadBatch(command, token);
                _database.Verify();
                foreach (var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    await AcceptAsync(row, handler, token);
                }
                if (rows.Count < 64)
                    await Task.Delay(_interval, token);
            }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private List<Row> ReadBatch(SqliteCommand command, CancellationToken cancellationToken)
    {
        // Release the read transaction before entering host callbacks.
        List<Row> rows = [];
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            long id = reader.GetInt64(0);
            IncomingMessage? message = null;
            if (!reader.IsDBNull(3))
            {
                string sender = reader.GetString(2);
                string session = Prefix + sender;
                string text = reader.GetString(3);
                if (ValidSender(sender) && _access.Accepts(sender, session) &&
                    !string.IsNullOrWhiteSpace(text) && !text.Contains('\0') &&
                    (_botPrefix.Length == 0 || !text.StartsWith(_botPrefix, StringComparison.Ordinal)))
                {
                    var eventId = string.Create(CultureInfo.InvariantCulture, $"imessage:row:{id}:{reader.GetInt64(1)}");
                    message = new IncomingMessage(Name, eventId, sender, session, new ChannelTarget(session), text, false);
                }
            }
            rows.Add(new Row(id, message));
        }
        return rows;
    }

    private async Task AcceptAsync(Row row, IChannelHandler handler, CancellationToken cancellationToken)
    {
        if (row.Message != null)
        {
            _pending = row;
            await handler.HandleAsync(row.Message, cancellationToken);
            _pending = null;
        }
        _cursor = row.Id;
    }

    private static bool ValidSender(string sender)
    {
        if (sender.Length is 0 or > 254 || sender.StartsWith('-') ||
            sender.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) return false;
        if (sender.Contains('@'))
            return MailAddress.TryCreate(sender, out var address) && address.Address == sender &&
                sender.IndexOfAny([',', ';', '"', '\\', ':', '<', '>']) < 0;
        // imsg normalizes national numbers using a default region, which could change the allowed recipient.
        return sender.Length is >= 3 and <= 16 && sender[0] == '+' && sender[1] != '0' &&
            !sender.AsSpan(1).ContainsAnyExceptInRange('0', '9');
    }

    /// <summary>Send one direct message. Success returns a local command receipt, not a delivery confirmation.</summary>
    public async Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text,
        CancellationToken cancellationToken = default)
    {
        using var lifetime = Lifetime(cancellationToken);
        _access.Authorize(target);
        if (target.ThreadId != null || !target.ConversationId.StartsWith(Prefix, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("iMessage requires a direct conversation.");
        string sender = target.ConversationId[Prefix.Length..];
        if (!ValidSender(sender) || !_access.Accepts(sender, target.ConversationId))
            throw new UnauthorizedAccessException("The iMessage recipient is not authorized.");
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (text.Length > 65536 || text.Contains('\0') || StrictUtf8.GetByteCount(text) > 65536)
            throw new ArgumentException("Supply at most 64 KiB of valid iMessage text.", nameof(text));

        var start = new ProcessStartInfo(_executable.FullPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(_executable.FullPath)!
        };
        start.Environment.Clear();
        start.ArgumentList.Add("send");
        start.ArgumentList.Add("--service");
        start.ArgumentList.Add("imessage");
        start.ArgumentList.Add("--to");
        start.ArgumentList.Add(sender);
        if (text.StartsWith('-'))
            start.ArgumentList.Add("--text=" + text);
        else
        {
            start.ArgumentList.Add("--text");
            start.ArgumentList.Add(text);
        }

        _database.Verify();
        _executable.Verify();
        lifetime.Token.ThrowIfCancellationRequested();
        using var child = new Process { StartInfo = start };
        try
        {
            if (!child.Start()) throw new InvalidOperationException("Could not start imsg.");
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException("Could not start imsg.");
        }

        // Do not surface imsg output: either pipe may contain personal data.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(_commandTimeout);
        try
        {
            child.StandardInput.Close();
            var token = deadline.Token;
            await Task.WhenAll(child.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token),
                child.StandardError.BaseStream.CopyToAsync(Stream.Null, token),
                child.WaitForExitAsync(token)).WaitAsync(token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            await TerminateAsync(child);
            lifetime.Token.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested)
                throw new TimeoutException("imsg timed out. Delivery status is unknown.");
            throw new IOException("imsg output failed. Delivery status is unknown.");
        }

        if (child.ExitCode != 0)
            throw new InvalidOperationException("imsg failed. Delivery status is unknown.");
        return [$"imessage:send:{Guid.NewGuid():N}"];
    }

    private static async Task TerminateAsync(Process child)
    {
        try
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (child.HasExited) { }
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
    }

    private CancellationTokenSource Lifetime(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _stop.Dispose();
    }
}
