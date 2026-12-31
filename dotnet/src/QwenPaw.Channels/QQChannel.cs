using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;

namespace QwenPaw.Channels;

/// <summary>QQ Open Platform text adapter. Allowlist complete qq:c2c:, qq:group:, qq:guild: or qq:dm: session IDs.</summary>
public sealed class QQChannel : ITextChannel
{
    private static readonly Uri Api = new("https://api.bot.qq.com/");
    private readonly ChannelAccess _access;
    private readonly bool _requireMention;
    private readonly string _appId;
    private readonly string _clientSecret;
    private readonly ChannelTransport _transport;
    private readonly ChannelToken _token = new();
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Dictionary<string, Reply> _replies = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    private sealed class Reply(string conversation, string sender)
    {
        public string Conversation { get; } = conversation;
        public string Sender { get; } = sender;
        public int Sequence;
        public bool Accepted;
    }

    public QQChannel(ChannelAccess access, bool requireMention = false,
        string appIdVariable = "QQ_APP_ID", string clientSecretVariable = "QQ_CLIENT_SECRET")
        : this(access, requireMention, appIdVariable, clientSecretVariable, null, ChannelTransport.ConnectAsync,
            Task.Delay) { }

    internal QQChannel(ChannelAccess access, bool requireMention, string appIdVariable, string clientSecretVariable,
        HttpMessageHandler? http, Func<Uri, CancellationToken, Task<WebSocket>> connect,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        ArgumentNullException.ThrowIfNull(access);
        _access = access;
        _requireMention = requireMention;
        _appId = ChannelTransport.Credential(appIdVariable);
        _clientSecret = ChannelTransport.Credential(clientSecretVariable);
        _transport = new ChannelTransport(http);
        _connect = connect;
        _delay = delay;
    }

    public string Name => "qq";

    private async Task<(string Token, int ExpiresInSeconds)> AcquireAsync(CancellationToken cancellationToken)
    {
        var credentials = new { appId = _appId, clientSecret = _clientSecret };
        var result = await _transport.SendJsonAsync(HttpMethod.Post, new Uri(Api, "app/getAppAccessToken"),
            credentials, cancellationToken);
        CheckResult(result);
        var token = result.Text("access_token");
        int expires = 7200;
        if (string.IsNullOrEmpty(token) || token.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            result.Field("expires_in") is { ValueKind: not JsonValueKind.Undefined } ttl &&
                (!int.TryParse(ttl.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out expires) || expires <= 0))
            throw new InvalidDataException("QQ returned an invalid access token or lifetime.");
        return (token, expires);
    }

    private static void CheckResult(JsonElement result)
    {
        // QQ can return an HTTP success with a platform error in the payload.
        foreach (string field in new[] { "code", "err_code" })
        {
            if (result.Field(field) is { ValueKind: not JsonValueKind.Undefined } code && code.ToString() != "0")
                throw new HttpRequestException("QQ rejected the request.");
        }
    }

    private async Task<JsonElement> RequestAsync(HttpMethod method, string path, string token, object? body,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _transport.RequestAsync(method, new Uri(Api, path), "QQBot", token, body, cancellationToken);
            CheckResult(result);
            return result;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            _token.Invalidate();
            throw;
        }
    }

    public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) =>
        _transport.RunAsync(handler, cancellationToken, ReceiveAsync);

    private async Task ReceiveAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        var gateway = new QQGateway();
        int retries = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string token = await _token.GetAsync(AcquireAsync, cancellationToken);
            var info = await RequestAsync(HttpMethod.Get, "gateway", token, null, cancellationToken);
            if (!Uri.TryCreate(info.Text("url"), UriKind.Absolute, out var url) || url.Scheme != "wss" ||
                !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                url.IdnHost is not ("api.bot.qq.com" or "api.sgroup.qq.com" or "wss.sgroup.qq.com"))
                throw new InvalidDataException("Invalid QQ Gateway endpoint.");

            long? previous = gateway.Sequence;
            WebSocket? socket = null;
            try
            {
                socket = await _connect(url, cancellationToken);
            }
            catch (WebSocketException) when (!cancellationToken.IsCancellationRequested)
            {
                // Retry a failed handshake with a freshly discovered endpoint.
            }
            using (socket)
            {
                if (socket != null && await gateway.ListenAsync(socket, token,
                    (packet, ct) => DispatchAsync(packet, handler, ct), cancellationToken))
                {
                    _token.Invalidate();
                    gateway = new QQGateway();
                }
            }

            if (gateway.Sequence != null && gateway.Sequence != previous)
                retries = 0;
            int seconds = retries switch { 0 => 1, 1 => 2, 2 => 5, 3 => 10, 4 => 30, _ => 60 };
            retries++;
            await _delay(TimeSpan.FromSeconds(seconds), cancellationToken);
        }
    }

    private static bool IsId(string? value) =>
        !string.IsNullOrEmpty(value) && value != "unknown" &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private IncomingMessage? Parse(JsonElement packet)
    {
        var data = packet.Field("d");
        var author = data.Field("author");
        if (author.Field("bot").ValueKind == JsonValueKind.True || data.Text("id") is not string id ||
            string.IsNullOrWhiteSpace(id) || data.Text("content") is not string content)
            return null;

        var type = packet.Text("t");
        string? sender = author.Text("id");
        string kind;
        string? destination;
        switch (type)
        {
            case "C2C_MESSAGE_CREATE":
                kind = "c2c";
                destination = sender = author.Text("user_openid") ?? sender;
                break;
            case "GROUP_AT_MESSAGE_CREATE":
            case "GROUP_MESSAGE_CREATE":
                kind = "group";
                sender = author.Text("member_openid") ?? sender;
                destination = data.Text("group_openid");
                break;
            case "AT_MESSAGE_CREATE":
                kind = "guild";
                destination = data.Text("channel_id");
                break;
            case "DIRECT_MESSAGE_CREATE":
                kind = "dm";
                destination = data.Text("guild_id");
                break;
            default:
                return null;
        }

        string session = $"qq:{kind}:{destination}";
        if (string.IsNullOrWhiteSpace(sender) || !IsId(destination) || !_access.Accepts(sender, session))
            return null;
        if (type == "GROUP_MESSAGE_CREATE")
        {
            bool mentioned = false;
            if (data.Field("mentions") is { ValueKind: JsonValueKind.Array } mentions)
            {
                foreach (var mention in mentions.EnumerateArray())
                {
                    if (mention.Field("is_you").ValueKind != JsonValueKind.True)
                        continue;
                    mentioned = true;
                    if ((mention.Text("member_openid") ?? mention.Text("id")) is string bot)
                        content = content.Replace($"<@{bot}>", "");
                }
            }
            if (_requireMention && !mentioned)
                return null;
        }
        if (string.IsNullOrWhiteSpace(content))
            return null;
        return new(Name, $"message:{id}", sender, session, new(session, id), content.Trim(), kind is "group" or "guild");
    }

    private async Task DispatchAsync(JsonElement packet, IChannelHandler handler, CancellationToken cancellationToken)
    {
        if (Parse(packet) is not { } message)
            return;
        string id = message.Target.ThreadId!;
        Reply reply;
        lock (_replies)
        {
            if (!_replies.TryGetValue(id, out var prior))
            {
                reply = new Reply(message.SessionId, message.SenderId);
                _replies.Add(id, reply);
                _order.Enqueue(id);
                if (_order.Count > 1000)
                    _replies.Remove(_order.Dequeue());
            }
            else
            {
                if (prior.Accepted || prior.Conversation != message.SessionId || prior.Sender != message.SenderId)
                    return;
                reply = prior;
            }
        }
        await handler.HandleAsync(message, cancellationToken);
        reply.Accepted = true;
    }

    /// <summary>Use an incoming Target for a passive reply. Omitting ThreadId requests proactive delivery.</summary>
    public async Task<IReadOnlyList<string>> SendAsync(
        ChannelTarget target, string text, CancellationToken cancellationToken = default)
    {
        _access.Authorize(target);
        cancellationToken.ThrowIfCancellationRequested();
        string[] parts = target.ConversationId.Split(':');
        if (parts.Length != 3 || parts[0] != "qq" || !IsId(parts[2]))
            throw new ArgumentException("Expected a complete QQ conversation ID.", nameof(target));
        string path = parts[1] switch
        {
            "c2c" => $"v2/users/{parts[2]}/messages",
            "group" => $"v2/groups/{parts[2]}/messages",
            "guild" => $"channels/{parts[2]}/messages",
            "dm" => $"dms/{parts[2]}/messages",
            _ => throw new ArgumentException("Unknown QQ conversation type.", nameof(target))
        };

        Reply? reply = null;
        if (target.ThreadId is { } sourceId)
        {
            lock (_replies)
            {
                if (!_replies.TryGetValue(sourceId, out reply) || reply.Conversation != target.ConversationId)
                    throw new UnauthorizedAccessException("Unknown QQ reply source for this conversation.");
            }
        }

        var receipts = new List<string>();
        foreach (string chunk in ChannelTransport.Chunks(text, 3000))
        {
            string token = await _token.GetAsync(AcquireAsync, cancellationToken);
            bool sequenced = parts[1] is "c2c" or "group";
            // Reserve the sequence before I/O, even if a transport failure makes delivery uncertain.
            int? sequence = sequenced ? reply == null ? receipts.Count + 1 : Interlocked.Increment(ref reply.Sequence) : null;
            var body = new { content = chunk, msg_id = target.ThreadId, msg_type = sequenced ? 0 : (int?)null,
                msg_seq = sequence };
            var result = await RequestAsync(HttpMethod.Post, path, token, body, cancellationToken);
            string? id = result.Text("id");
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidDataException("QQ did not return a message ID.");
            receipts.Add(id);
        }
        return receipts;
    }

    public void Dispose() => _transport.Dispose();
}
