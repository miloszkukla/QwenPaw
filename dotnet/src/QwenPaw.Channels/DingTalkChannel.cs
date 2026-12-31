using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Channels;

/// <summary>Enterprise DingTalk robot using Stream callbacks and OpenAPI text delivery.</summary>
public sealed class DingTalkChannel : ITextChannel
{
    private static readonly Uri Api = new("https://api.dingtalk.com/v1.0/");
    private const string Topic = "/v1.0/im/bot/messages/get";
    private readonly ChannelAccess _access;
    private readonly ChannelTransport _transport;
    private readonly ChannelToken _token = new();
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;
    private readonly string _clientId;
    private readonly string _clientSecret;
    private readonly string _robotCode;
    private readonly bool _requireMention;
    private readonly bool _shareSessionInGroup;
    private readonly HashSet<string> _accepted = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public DingTalkChannel(ChannelAccess access, bool requireMention = false, bool shareSessionInGroup = false,
        string clientIdVariable = "DINGTALK_CLIENT_ID", string clientSecretVariable = "DINGTALK_CLIENT_SECRET",
        string robotCodeVariable = "DINGTALK_ROBOT_CODE")
        : this(access, requireMention, shareSessionInGroup, clientIdVariable, clientSecretVariable,
            robotCodeVariable, null, ChannelTransport.ConnectAsync) { }

    internal DingTalkChannel(ChannelAccess access, bool requireMention, bool shareSessionInGroup,
        string clientIdVariable, string clientSecretVariable, string robotCodeVariable,
        HttpMessageHandler? http, Func<Uri, CancellationToken, Task<WebSocket>> connect)
    {
        ArgumentNullException.ThrowIfNull(access);
        _access = access;
        _requireMention = requireMention;
        _shareSessionInGroup = shareSessionInGroup;
        _clientId = ChannelTransport.Credential(clientIdVariable);
        _clientSecret = ChannelTransport.Credential(clientSecretVariable);
        _robotCode = string.IsNullOrEmpty(Environment.GetEnvironmentVariable(robotCodeVariable))
            ? _clientId : ChannelTransport.Credential(robotCodeVariable);
        _transport = new ChannelTransport(http);
        _connect = connect;
    }

    public string Name => "dingtalk";

    public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) =>
        _transport.RunAsync(handler, cancellationToken, ReceiveAsync);

    private async Task ReceiveAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        var request = new
        {
            clientId = _clientId,
            clientSecret = _clientSecret,
            subscriptions = new[] { new { type = "CALLBACK", topic = Topic } },
            ua = "QwenPaw/.NET"
        };
        while (true)
        {
            var connection = await _transport.SendJsonAsync(HttpMethod.Post, new Uri(Api, "gateway/connections/open"),
                request, cancellationToken);
            string? ticket = connection.Text("ticket");
            if (string.IsNullOrWhiteSpace(ticket) ||
                !Uri.TryCreate(connection.Text("endpoint"), UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme != "wss" || !endpoint.IsDefaultPort || endpoint.UserInfo.Length != 0 ||
                endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
                !endpoint.IdnHost.EndsWith(".dingtalk.com", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid DingTalk stream endpoint or ticket.");

            var uri = new Uri(endpoint, "?ticket=" + Uri.EscapeDataString(ticket));
            using (var socket = await _connect(uri, cancellationToken))
            {
                while (await ChannelTransport.ReadAsync(socket, cancellationToken) is { } frame)
                {
                    if (!await ProcessFrameAsync(frame, socket, handler, cancellationToken))
                        break;
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }

    private async Task<bool> ProcessFrameAsync(JsonElement frame, WebSocket socket,
        IChannelHandler handler, CancellationToken cancellationToken)
    {
        var headers = frame.Field("headers");
        string? messageId = headers.Text("messageId");
        string? topic = headers.Text("topic");
        string? type = frame.Text("type");
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(topic))
            throw new InvalidDataException("Missing DingTalk frame headers.");

        string data = frame.Text("data") ?? "{}";
        int code = 200;
        if (type == "CALLBACK" && topic == Topic)
        {
            using var payload = JsonDocument.Parse(data);
            if (ReadMessage(payload.RootElement) is { } message && !_accepted.Contains(message.EventId))
            {
                await handler.HandleAsync(message, cancellationToken);
                // Deduplicate accepted robot messages across stream reconnects.
                _accepted.Add(message.EventId);
                _order.Enqueue(message.EventId);
                if (_order.Count > 1024)
                    _accepted.Remove(_order.Dequeue());
            }
            data = JsonSerializer.Serialize(new { response = "ok" });
        }
        else if (type != "SYSTEM")
        {
            code = 404;
            data = "{}";
        }

        // SYSTEM ping and disconnect echo the data string. Callback frame IDs
        // correlate ACKs, while the nested msgId identifies the actual message.
        await ChannelTransport.SendAsync(socket, new
        {
            code,
            headers = new { messageId, contentType = "application/json" },
            message = code == 200 ? "OK" : "Unsupported topic",
            data
        }, cancellationToken);
        return type != "SYSTEM" || topic != "disconnect";
    }

    private IncomingMessage? ReadMessage(JsonElement payload)
    {
        if (payload.Text("msgtype") != "text" || payload.Field("isBot").ValueKind == JsonValueKind.True ||
            payload.Text("robotCode") is string robotCode && robotCode != _robotCode ||
            payload.Text("senderId") is not string sender || sender == payload.Text("chatbotUserId") ||
            payload.Text("conversationId") is not string conversation || string.IsNullOrWhiteSpace(conversation) ||
            payload.Text("msgId") is not string id || string.IsNullOrWhiteSpace(id) ||
            payload.Field("text").Text("content") is not string text || string.IsNullOrWhiteSpace(text))
            return null;

        string? kind = payload.Text("conversationType") ?? payload.Number("conversationType")?.ToString();
        bool group = kind == "2";
        if (kind is not ("1" or "2") ||
            group && _requireMention && payload.Field("isInAtList").ValueKind != JsonValueKind.True)
            return null;

        string? staff = payload.Text("senderStaffId");
        if (!group && string.IsNullOrWhiteSpace(staff))
            return null;
        string destination = group ? "group:" + conversation : "dm:" + staff;
        if (!_access.Accepts(sender, destination))
            return null;

        string session = group && _shareSessionInGroup
            ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(conversation)).AsSpan(0, 8))
            : conversation.Length > 8 ? conversation[^8..] : conversation;
        return new(Name, id, sender, session, new ChannelTarget(destination), text.Trim(), group);
    }

    private async Task<(string Token, int ExpiresInSeconds)> AcquireAsync(CancellationToken cancellationToken)
    {
        var result = await _transport.SendJsonAsync(HttpMethod.Post, new Uri(Api, "oauth2/accessToken"),
            new { appKey = _clientId, appSecret = _clientSecret }, cancellationToken);
        string? token = result.Text("accessToken");
        if (string.IsNullOrWhiteSpace(token) || token.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            result.Number("expireIn") is not long seconds || seconds is <= 0 or > int.MaxValue)
            throw new InvalidDataException("Invalid DingTalk access token response.");
        return (token, (int)seconds);
    }

    public async Task<IReadOnlyList<string>> SendAsync(
        ChannelTarget target, string text, CancellationToken cancellationToken = default)
    {
        _access.Authorize(target);
        string destination = target.ConversationId;
        bool group = destination.StartsWith("group:", StringComparison.Ordinal);
        if (target.ThreadId != null || !group && !destination.StartsWith("dm:", StringComparison.Ordinal))
            throw new ArgumentException("Expected a DingTalk dm:<staffId> or group:<conversationId> target.", nameof(target));
        string id = destination[(group ? 6 : 3)..];
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var url = new Uri(Api, group ? "robot/groupMessages/send" : "robot/oToMessages/batchSend");

        var receipts = new List<string>();
        foreach (string part in ChannelTransport.Chunks(text, 1800))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string token = await _token.GetAsync(AcquireAsync, cancellationToken);
            var headers = new Dictionary<string, string> { ["x-acs-dingtalk-access-token"] = token };
            var body = new
            {
                robotCode = _robotCode,
                msgKey = "sampleText",
                msgParam = JsonSerializer.Serialize(new { content = part }),
                openConversationId = group ? id : null,
                userIds = group ? null : new[] { id }
            };
            JsonElement result;
            try
            {
                result = await _transport.SendJsonAsync(HttpMethod.Post, url, body, cancellationToken, headers);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                _token.Invalidate();
                throw;
            }

            if (result.Field("invalidStaffIdList") is { ValueKind: JsonValueKind.Array } invalid && invalid.GetArrayLength() > 0 ||
                result.Field("flowControlledStaffIdList") is { ValueKind: JsonValueKind.Array } limited && limited.GetArrayLength() > 0)
                throw new HttpRequestException("DingTalk rejected or rate-limited the destination.");
            string? receipt = result.Text("processQueryKey");
            if (string.IsNullOrWhiteSpace(receipt))
                throw new InvalidDataException("DingTalk did not return a delivery receipt.");
            receipts.Add(receipt);
        }
        return receipts;
    }

    public void Dispose() => _transport.Dispose();
}
