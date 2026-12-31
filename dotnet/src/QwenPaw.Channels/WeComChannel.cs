using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace QwenPaw.Channels;

/// <summary>WeCom AI Bot long connection. Return the complete incoming target for a native reply.</summary>
public sealed class WeComChannel : ITextChannel
{
    private sealed record Callback(string EventId, string RequestId, string Sender, string Chat, string Text, bool Group);

    private readonly ChannelAccess _access;
    private readonly string _botId;
    private readonly string _secret;
    private readonly Uri _endpoint;
    private readonly TimeSpan _heartbeat;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _timeout;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<string> _accepted = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private WeComConnection? _connection;
    private int _running;
    private int _disposed;

    public WeComChannel(ChannelAccess access, string botIdVariable = "WECOM_BOT_ID",
        string secretVariable = "WECOM_SECRET", Uri? endpoint = null)
        : this(access, botIdVariable, secretVariable, endpoint, ChannelTransport.ConnectAsync,
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5)) { }

    internal WeComChannel(ChannelAccess access, string botIdVariable, string secretVariable,
        Uri? endpoint, Func<Uri, CancellationToken, Task<WebSocket>> connect, TimeSpan heartbeat, TimeSpan timeout,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(access);
        _endpoint = endpoint ?? new Uri("wss://openws.work.weixin.qq.com");
        if (!_endpoint.IsAbsoluteUri || _endpoint.Scheme != "wss" || _endpoint.UserInfo.Length != 0 ||
            _endpoint.Fragment.Length != 0 || _endpoint.Query.Length != 0)
            throw new ArgumentException("Expected a secure WeCom WebSocket endpoint.", nameof(endpoint));

        _access = access;
        _botId = ChannelTransport.Credential(botIdVariable);
        _secret = ChannelTransport.Credential(secretVariable);
        _connect = connect;
        _heartbeat = heartbeat;
        _clock = clock ?? TimeProvider.System;
        _timeout = timeout;
    }

    public string Name => "wecom";
    public bool IsConnected => Volatile.Read(ref _connection) != null;

    public async Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        var token = lifetime.Token;
        token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("The WeCom listener is already running.");

        try
        {
            while (true)
            {
                using (var socket = await _connect(_endpoint, token))
                {
                    await RunSocketAsync(socket, handler, token);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task RunSocketAsync(WebSocket socket, IChannelHandler handler, CancellationToken token)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        var connection = new WeComConnection(socket, _timeout, session.Token);
        await connection.SubscribeAsync(_botId, _secret);
        Volatile.Write(ref _connection, connection);

        // A handler may await a native reply. Keep the sole reader free to complete its acknowledgement.
        var inbox = Channel.CreateBounded<Callback>(50);
        var dispatch = DispatchAsync(connection, inbox.Reader, handler, session.Token);
        var heartbeat = connection.HeartbeatAsync(_heartbeat, _clock);
        var reader = ReadAsync(socket, connection, inbox.Writer, session.Token);
        try
        {
            var completed = await Task.WhenAny(reader, dispatch, heartbeat);
            await completed;
        }
        finally
        {
            Volatile.Write(ref _connection, null);
            await session.CancelAsync();
            await Task.WhenAll(reader, dispatch, heartbeat).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task ReadAsync(WebSocket socket, WeComConnection connection, ChannelWriter<Callback> inbox,
        CancellationToken token)
    {
        while (await ChannelTransport.ReadAsync(socket, token) is { } frame)
        {
            switch (frame.Text("cmd"))
            {
                case "aibot_msg_callback":
                    if (ParseCallback(frame) is { } callback && !inbox.TryWrite(callback))
                        throw new IOException("The WeCom callback queue is full.");
                    break;
                case null or "ping" or "aibot_respond_msg" or "aibot_send_msg":
                    connection.Complete(frame);
                    break;
            }
        }
    }

    private async Task DispatchAsync(WeComConnection connection, ChannelReader<Callback> inbox,
        IChannelHandler handler, CancellationToken token)
    {
        await foreach (var item in inbox.ReadAllAsync(token))
        {
            token.ThrowIfCancellationRequested();
            if (_accepted.Contains(item.EventId))
                continue;
            var target = connection.Bind(item.Chat, item.RequestId);
            string session = item.Group ? $"wecom:group:{item.Chat}" : $"wecom:{item.Sender}";
            var message = new IncomingMessage(Name, item.EventId, item.Sender, session, target, item.Text, item.Group);
            await handler.HandleAsync(message, token);
            _accepted.Add(item.EventId);
            _order.Enqueue(item.EventId);
            if (_order.Count > 2000)
                _accepted.Remove(_order.Dequeue());
        }
    }

    private Callback? ParseCallback(JsonElement frame)
    {
        var body = frame.Field("body");
        if (body.Field("aibotid").ValueKind != JsonValueKind.Undefined && body.Text("aibotid") != _botId ||
            frame.Field("headers").Text("req_id") is not { Length: > 0 } request ||
            body.Field("from").Text("userid") is not { Length: > 0 } sender || sender == _botId ||
            body.Text("chattype") is not (null or "single" or "group"))
            return null;

        bool group = body.Text("chattype") == "group";
        string? chat = body.Text("chatid");
        if (!group && string.IsNullOrEmpty(chat))
            chat = sender;
        if (string.IsNullOrWhiteSpace(chat) || !_access.Accepts(sender, chat))
            return null;

        var kind = body.Text("msgtype");
        if (kind is not ("text" or "voice") || body.Field(kind).Text("content") is not { } content)
            return null;

        string text = content.Trim();
        if (group && kind == "text")
        {
            // WeCom already targets this bot. Only strip mentions around slash commands.
            text = Regex.Replace(text, @"^@\S+\s+(?=/)", "");
            if (text.StartsWith('/'))
                text = Regex.Replace(text, @"@\S+$", "", RegexOptions.NonBacktracking).Trim();
        }
        if (text.Length == 0)
            return null;
        string id = body.Text("msgid") is { Length: > 0 } msgId ? msgId : request;
        return new($"wecom:{id}", request, sender, chat, text, group);
    }

    /// <summary>Use a bare user or group chat ID for proactive delivery. A callback target expires at disconnect.</summary>
    public Task<IReadOnlyList<string>> SendAsync(
        ChannelTarget target, string text, CancellationToken cancellationToken = default)
    {
        _access.Authorize(target);
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Volatile.Read(ref _connection) ??
            throw new InvalidOperationException("WeCom has no authenticated connection.");
        return connection.SendAsync(target, text, cancellationToken);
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
