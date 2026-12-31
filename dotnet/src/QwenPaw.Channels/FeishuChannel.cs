using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;

namespace QwenPaw.Channels;

/// <summary>Feishu or Lark self-built app, using long-connection delivery and the IM v1 API.</summary>
public sealed class FeishuChannel : ITextChannel
{
    private readonly ChannelAccess _access;
    private readonly bool _requireMention;
    private readonly bool _ignoreMentionAll;
    private readonly string _appId;
    private readonly string _secret;
    private readonly Uri _server;
    private readonly ChannelTransport _transport;
    private readonly ChannelToken _token = new();
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;
    private readonly HashSet<string> _accepted = new(StringComparer.Ordinal);
    private readonly Queue<(string Id, ChannelTarget Target)> _order = new();
    private readonly HashSet<ChannelTarget> _threads = new();

    public FeishuChannel(ChannelAccess access, bool requireMention = false, bool ignoreMentionAll = false,
        bool useLark = false, string appIdVariable = "FEISHU_APP_ID", string appSecretVariable = "FEISHU_APP_SECRET")
        : this(access, requireMention, ignoreMentionAll, useLark, appIdVariable, appSecretVariable, null,
            ChannelTransport.ConnectAsync) { }

    internal FeishuChannel(ChannelAccess access, bool requireMention, bool ignoreMentionAll, bool useLark,
        string appIdVariable, string appSecretVariable, HttpMessageHandler? http,
        Func<Uri, CancellationToken, Task<WebSocket>> connect)
    {
        ArgumentNullException.ThrowIfNull(access);
        _access = access;
        _requireMention = requireMention;
        _ignoreMentionAll = ignoreMentionAll;
        _appId = ChannelTransport.Credential(appIdVariable);
        _secret = ChannelTransport.Credential(appSecretVariable);
        _server = new Uri(useLark ? "https://open.larksuite.com/" : "https://open.feishu.cn/");
        _transport = new ChannelTransport(http);
        _connect = connect;
    }

    public string Name => "feishu";

    public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) =>
        _transport.RunAsync(handler, cancellationToken, ReceiveAsync);

    private async Task<(string, int)> AcquireAsync(CancellationToken token)
    {
        var url = new Uri(_server, "open-apis/auth/v3/tenant_access_token/internal");
        var body = new { app_id = _appId, app_secret = _secret };
        var result = await _transport.SendJsonAsync(HttpMethod.Post, url, body, token);
        if (result.Number("code") != 0 || result.Text("tenant_access_token") is not { } value ||
            result.Number("expire") is not long seconds || seconds is <= 0 or > int.MaxValue)
            throw new UnauthorizedAccessException("Feishu did not provide an app token.");
        return (value, (int)seconds);
    }

    private async Task<JsonElement> ApiAsync(string path, object? body, CancellationToken token)
    {
        var access = await _token.GetAsync(AcquireAsync, token);
        var url = new Uri(_server, "open-apis/" + path);
        JsonElement result;
        try
        {
            result = await _transport.RequestAsync(body == null ? HttpMethod.Get : HttpMethod.Post,
                url, "Bearer", access, body, token);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            _token.Invalidate();
            throw;
        }
        if (result.Number("code") != 0)
        {
            _token.Invalidate();
            throw new HttpRequestException("Feishu rejected the request.");
        }
        return result;
    }

    private async Task ReceiveAsync(IChannelHandler handler, CancellationToken token)
    {
        var identity = await ApiAsync("bot/v3/info", null, token);
        if (identity.Field("bot").Text("open_id") is not string bot || !HasId(bot, "ou_"))
            throw new InvalidDataException("Feishu bot identity missing.");

        while (true)
        {
            var discovery = await _transport.SendJsonAsync(HttpMethod.Post, new Uri(_server, "callback/ws/endpoint"),
                new { AppID = _appId, AppSecret = _secret }, token, new Dictionary<string, string> { ["locale"] = "zh" });
            var data = discovery.Field("data");
            if (discovery.Number("code") != 0 || !Uri.TryCreate(data.Text("URL"), UriKind.Absolute, out var url) ||
                url.Scheme != "wss" || !url.IsDefaultPort || url.UserInfo.Length != 0 || url.Fragment.Length != 0 ||
                !(url.IdnHost.EndsWith(".feishu.cn", StringComparison.OrdinalIgnoreCase) ||
                  url.IdnHost.EndsWith(".larksuite.com", StringComparison.OrdinalIgnoreCase) ||
                  url.IdnHost.EndsWith(".larkoffice.com", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Invalid Feishu WebSocket endpoint.");

            var services = url.Query.TrimStart('?').Split('&')
                .Where(s => s.StartsWith("service_id=", StringComparison.Ordinal)).ToArray();
            if (services.Length != 1 || !int.TryParse(services[0][11..], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var service))
                throw new InvalidDataException("Invalid Feishu service identifier.");

            var config = data.Field("ClientConfig");
            using (var socket = await _connect(url, token))
            {
                var link = new Link(socket, service, config.Number("PingInterval") ?? 120);
                await link.PumpAsync((payload, ct) => DeliverAsync(payload, bot, handler, ct), token);
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(config.Number("ReconnectInterval") ?? 5, 1, 120)), token);
        }
    }

    private sealed class Link(WebSocket socket, int service, long initialInterval)
    {
        private readonly SemaphoreSlim _writing = new(1, 1);
        private int _seconds = (int)Math.Clamp(initialInterval, 1, 3600);

        internal async Task PumpAsync(Func<byte[], CancellationToken, Task> deliver, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var heartbeat = PingAsync(stop.Token);
            var read = ReadAsync(deliver, stop.Token);
            try
            {
                var first = await Task.WhenAny(read, heartbeat);
                await first;
            }
            finally
            {
                await stop.CancelAsync();
                await Task.WhenAll(read, heartbeat).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        private async Task WriteAsync(byte[] frame, CancellationToken token)
        {
            await _writing.WaitAsync(token);
            try
            {
                await socket.SendAsync(new ArraySegment<byte>(frame), WebSocketMessageType.Binary, true, token);
            }
            finally
            {
                _writing.Release();
            }
        }

        private async Task PingAsync(CancellationToken token)
        {
            var ping = FeishuFrame.Ping(service);
            while (true)
            {
                await WriteAsync(ping, token);
                await Task.Delay(TimeSpan.FromSeconds(Volatile.Read(ref _seconds)), token);
            }
        }

        private async Task ReadAsync(Func<byte[], CancellationToken, Task> deliver, CancellationToken token)
        {
            var fragments = new FeishuFragments();
            var buffer = new byte[8192];
            using var data = new MemoryStream();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                if (part.MessageType == WebSocketMessageType.Close)
                    return;
                if (part.MessageType != WebSocketMessageType.Binary || data.Length + part.Count > FeishuFrame.Limit)
                    throw new InvalidDataException("Invalid Feishu binary frame.");
                data.Write(buffer, 0, part.Count);
                if (!part.EndOfMessage)
                    continue;

                var frame = FeishuFrame.Decode(data.ToArray());
                data.SetLength(0);
                var type = frame.Headers.GetValueOrDefault("type");
                if (frame.Method == 0)
                {
                    if (type == "pong" && frame.Payload.Length > 0 &&
                        JsonSerializer.Deserialize<JsonElement>(frame.Payload).Number("PingInterval") is long seconds)
                        Volatile.Write(ref _seconds, (int)Math.Clamp(seconds, 1, 3600));
                    continue;
                }
                if (type != "event" || !fragments.Complete(frame))
                    continue;

                var start = Stopwatch.GetTimestamp();
                try
                {
                    await deliver(frame.Payload, token);
                }
                catch when (!token.IsCancellationRequested)
                {
                    await WriteAsync(frame.Acknowledge(500, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds), token);
                    throw;
                }
                await WriteAsync(frame.Acknowledge(200, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds), token);
            }
        }
    }

    private async Task DeliverAsync(byte[] payload, string bot, IChannelHandler handler, CancellationToken token)
    {
        var envelope = JsonSerializer.Deserialize<JsonElement>(payload);
        var header = envelope.Field("header");
        var data = envelope.Field("event");
        var sender = data.Field("sender");
        var message = data.Field("message");
        if (header.Text("app_id") != _appId || header.Text("event_type") != "im.message.receive_v1" ||
            sender.Text("sender_type") != "user" || sender.Field("sender_id").Text("open_id") is not string actor ||
            actor == bot || !HasId(actor, "ou_") || message.Text("message_type") != "text" ||
            message.Text("chat_type") is not ("p2p" or "group") || message.Text("chat_id") is not string chat ||
            !HasId(chat, "oc_") || message.Text("message_id") is not string id || !HasId(id, "om_") ||
            _accepted.Contains(id) || message.Text("content") is not string content)
            return;

        bool group = message.Text("chat_type") == "group";
        var conversation = group ? chat : actor;
        if (!_access.Accepts(actor, conversation))
            return;

        var text = JsonSerializer.Deserialize<JsonElement>(content).Text("text");
        if (string.IsNullOrWhiteSpace(text))
            return;
        bool direct = false;
        bool broadcast = text.Contains("@_all", StringComparison.Ordinal);
        if (message.Field("mentions") is { ValueKind: JsonValueKind.Array } mentions)
        {
            foreach (var mention in mentions.EnumerateArray())
            {
                var user = mention.Field("id");
                if (user.Text("open_id") == "all" || user.Text("user_id") == "all")
                    broadcast = true;
                if (user.Text("open_id") == bot)
                {
                    direct = true;
                    if (mention.Text("key") is { Length: > 0 } key)
                        text = text.Replace(key, "", StringComparison.Ordinal);
                }
            }
        }
        if (string.IsNullOrWhiteSpace(text) || group && !direct &&
            (broadcast ? _ignoreMentionAll : _requireMention))
            return;

        var thread = message.Text("thread_id");
        var threaded = !string.IsNullOrWhiteSpace(thread);
        var target = new ChannelTarget(conversation, threaded ? id : null);
        var session = threaded ? $"feishu:{conversation}:thread:{thread}" : $"feishu:{conversation}";
        var incoming = new IncomingMessage(Name, header.Text("event_id") ?? id, actor, session, target, text.Trim(), group);
        if (threaded)
            lock (_threads) _threads.Add(target);
        try
        {
            await handler.HandleAsync(incoming, token);
        }
        catch
        {
            lock (_threads) _threads.Remove(target);
            throw;
        }

        _accepted.Add(id);
        _order.Enqueue((id, target));
        if (_order.Count > 4096)
        {
            var expired = _order.Dequeue();
            _accepted.Remove(expired.Id);
            lock (_threads) _threads.Remove(expired.Target);
        }
    }

    private static bool HasId(string value, string prefix) =>
        value.Length > prefix.Length && value.StartsWith(prefix, StringComparison.Ordinal) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    public async Task<IReadOnlyList<string>> SendAsync(
        ChannelTarget target, string text, CancellationToken cancellationToken = default)
    {
        _access.Authorize(target);
        cancellationToken.ThrowIfCancellationRequested();
        var id = target.ConversationId;
        var kind = HasId(id, "oc_") ? "chat_id" : HasId(id, "ou_") ? "open_id" :
            throw new ArgumentException("Expected a Feishu chat ID or user open ID.", nameof(target));
        bool threaded = target.ThreadId != null;
        if (threaded)
        {
            lock (_threads)
                if (!_threads.Contains(target))
                    throw new UnauthorizedAccessException("No matching Feishu thread in this channel.");
        }
        var path = threaded ? $"im/v1/messages/{target.ThreadId}/reply" : $"im/v1/messages?receive_id_type={kind}";
        var receipts = new List<string>();
        foreach (var part in ChannelTransport.Chunks(text, 3000))
        {
            var content = JsonSerializer.Serialize(new { text = part });
            object body = threaded ? new { msg_type = "text", content, reply_in_thread = true }
                : new { msg_type = "text", content, receive_id = id };
            var result = await ApiAsync(path, body, cancellationToken);
            if (result.Field("data").Text("message_id") is not string receipt || string.IsNullOrWhiteSpace(receipt))
                throw new InvalidDataException("Feishu did not return a delivery receipt.");
            receipts.Add(receipt);
        }
        return receipts;
    }

    public void Dispose() => _transport.Dispose();
}
