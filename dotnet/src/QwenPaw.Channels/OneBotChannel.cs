using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace QwenPaw.Channels;

/// <summary>OneBot v11 reverse WebSocket listener for a single authenticated QQ bot.</summary>
public sealed class OneBotChannel : ITextChannel
{
    private readonly ChannelAccess _access;
    private readonly string _self;
    private readonly int _port;
    private readonly bool _requireMention;
    private readonly bool _shareSessionInGroup;
    private readonly TimeSpan _timeout;
    private readonly byte[] _tokenHash;
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<string> _accepted = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private OneBotConnection? _connection;
    private int _running;
    private int _disposed;

    public OneBotChannel(ChannelAccess access, long selfId, int port = 6199, bool requireMention = false,
        bool shareSessionInGroup = false, string accessTokenVariable = "ONEBOT_ACCESS_TOKEN", TimeSpan? apiTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(selfId);
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        _timeout = apiTimeout ?? TimeSpan.FromSeconds(30);
        if (_timeout <= TimeSpan.Zero || _timeout > TimeSpan.FromMilliseconds(int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(apiTimeout));
        _self = selfId.ToString(CultureInfo.InvariantCulture);
        _access = access;
        _port = port;
        _requireMention = requireMention;
        _shareSessionInGroup = shareSessionInGroup;
        _tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(ChannelTransport.Credential(accessTokenVariable)));
    }

    public string Name => "onebot";

    internal bool Authorize(string? authorization, string? self, string? role)
    {
        if (self != _self || authorization == null ||
            role != null && !role.Equals("Universal", StringComparison.OrdinalIgnoreCase))
            return false;

        var parts = authorization.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !(parts[0].Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                                   parts[0].Equals("Token", StringComparison.OrdinalIgnoreCase)))
            return false;
        var provided = SHA256.HashData(Encoding.UTF8.GetBytes(parts[1]));
        return CryptographicOperations.FixedTimeEquals(provided, _tokenHash);
    }

    public async Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        var token = lifetime.Token;
        token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("The OneBot listener is already running.");

        try
        {
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            listener.Start();
            using var registration = token.Register(listener.Close);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var context = await listener.GetContextAsync();
                var request = context.Request;
                if (request.RemoteEndPoint == null || !IPAddress.IsLoopback(request.RemoteEndPoint.Address) ||
                    request.RawUrl is not ("/ws" or "/ws/") || !request.IsWebSocketRequest)
                {
                    context.Response.StatusCode = 400;
                    context.Response.Close();
                    continue;
                }
                if (!Authorize(request.Headers["Authorization"], request.Headers["X-Self-ID"],
                    request.Headers["X-Client-Role"]))
                {
                    context.Response.StatusCode = 401;
                    context.Response.Close();
                    continue;
                }

                var accepted = await context.AcceptWebSocketAsync(null);
                using var socket = accepted.WebSocket;
                await RunSocketAsync(socket, handler, token);
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    internal async Task RunSocketAsync(WebSocket socket, IChannelHandler handler, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        var link = new OneBotConnection(socket, _timeout, lifetime.Token);
        if (Interlocked.CompareExchange(ref _connection, link, null) != null)
            throw new InvalidOperationException("OneBot already has an active connection.");

        // Handle echoes independently. The host can await a reply inside HandleAsync.
        var inbox = Channel.CreateBounded<IncomingMessage>(50);
        var delivery = DispatchAsync(inbox.Reader, handler, lifetime.Token);
        var reader = ReadAsync(socket, link, inbox.Writer, lifetime.Token);
        try
        {
            var completed = await Task.WhenAny(reader, delivery);
            await completed;
        }
        finally
        {
            Interlocked.CompareExchange(ref _connection, null, link);
            await lifetime.CancelAsync();
            await Task.WhenAll(reader, delivery).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task ReadAsync(WebSocket socket, OneBotConnection link,
        ChannelWriter<IncomingMessage> writer, CancellationToken token)
    {
        while (await ChannelTransport.ReadAsync(socket, token) is { } frame)
        {
            if (frame.Field("echo").ValueKind != JsonValueKind.Undefined)
            {
                link.Complete(frame);
                continue;
            }

            // Waiting for queue space would also prevent receipt processing.
            if (ParseMessage(frame) is { } message && !writer.TryWrite(message))
                throw new IOException("OneBot message queue is full.");
        }
    }

    private async Task DispatchAsync(ChannelReader<IncomingMessage> reader, IChannelHandler handler,
        CancellationToken token)
    {
        await foreach (var message in reader.ReadAllAsync(token))
        {
            token.ThrowIfCancellationRequested();
            if (_accepted.Contains(message.EventId))
                continue;
            await handler.HandleAsync(message, token);
            _accepted.Add(message.EventId);
            _order.Enqueue(message.EventId);
            if (_order.Count > 4096)
                _accepted.Remove(_order.Dequeue());
        }
    }

    private static string? Id(JsonElement item, string field) =>
        item.Number(field)?.ToString(CultureInfo.InvariantCulture) ?? item.Text(field);

    private static bool PositiveId(string? value, out long id) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id) &&
        id > 0 && value == id.ToString(CultureInfo.InvariantCulture);

    private IncomingMessage? ParseMessage(JsonElement frame)
    {
        if (frame.Text("post_type") != "message" || Id(frame, "self_id") != _self ||
            frame.Text("message_type") is not ("group" or "private") ||
            Id(frame, "user_id") is not { } sender || !PositiveId(sender, out _) || sender == _self)
            return null;

        var group = frame.Text("message_type") == "group";
        var groupId = Id(frame, "group_id");
        if (group && !PositiveId(groupId, out _))
            return null;
        var conversation = group ? $"group:{groupId}" : sender;
        if (!_access.Accepts(sender, conversation))
            return null;

        var (text, mentioned) = Extract(frame.Field("message"));
        if (text.Length == 0 || group && _requireMention && !mentioned)
            return null;

        var session = !group ? $"onebot:{sender}" : _shareSessionInGroup
            ? $"onebot:g:{groupId}" : $"onebot:{groupId}:{sender}";
        var nativeId = Id(frame, "message_id");
        if (string.IsNullOrWhiteSpace(nativeId))
            nativeId = Guid.NewGuid().ToString("N");
        return new(Name, $"onebot:message:{nativeId}", sender, session, new(conversation), text, group);
    }

    private static readonly Regex Cq = new(@"\[CQ:(\w+)(?:,([^\]]*))?\]", RegexOptions.NonBacktracking);

    private (string Text, bool Mentioned) Extract(JsonElement message)
    {
        bool mentioned = false;
        var parts = new List<string>();
        if (message.ValueKind == JsonValueKind.Array)
        {
            foreach (var segment in message.EnumerateArray())
            {
                var data = segment.Field("data");
                if (segment.Text("type") == "at" && Id(data, "qq") == _self)
                    mentioned = true;
                if (segment.Text("type") == "text" && data.Text("text") is { } text)
                    parts.Add(text);
            }
        }
        else if (message.ValueKind == JsonValueKind.String)
        {
            var text = Cq.Replace(message.GetString()!, match =>
            {
                if (match.Groups[1].Value == "at" && match.Groups[2].Value.Split(',').Contains("qq=" + _self))
                    mentioned = true;
                return "";
            });
            parts.Add(text.Replace("&#91;", "[").Replace("&#93;", "]").Replace("&#44;", ",")
                .Replace("&#38;", "&").Replace("&amp;", "&"));
        }
        return (string.Join("\n", parts).Trim(), mentioned);
    }

    public Task<IReadOnlyList<string>> SendAsync(
        ChannelTarget target, string text, CancellationToken cancellationToken = default)
    {
        _access.Authorize(target);
        cancellationToken.ThrowIfCancellationRequested();
        var id = target.ConversationId;
        var group = id.StartsWith("group:", StringComparison.Ordinal);
        if (target.ThreadId != null || !PositiveId(group ? id[6..] : id, out var number))
            throw new ArgumentException("Expected a QQ user ID or group:<ID>.", nameof(target));

        var connection = Volatile.Read(ref _connection) ??
            throw new InvalidOperationException("OneBot has no connected peer.");
        return connection.SendAsync(group, number, text, cancellationToken);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            _stop.Cancel();
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
