using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Channels;

/// <summary>Yuanbao text over a signed, authenticated binary WebSocket connection.</summary>
public sealed class YuanbaoChannel : ITextChannel
{
    private static readonly Uri SignEndpoint = new("https://bot.yuanbao.tencent.com/api/v5/robotLogic/sign-token");
    private static readonly Uri Gateway = new("wss://bot-wss.yuanbao.tencent.com/wss/connection");
    private readonly string _appId;
    private readonly string _secret;
    private readonly ChannelAccess _access;
    private readonly bool _requireMention;
    private readonly ChannelTransport _http;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;
    private readonly CancellationTokenSource _stop = new();
    private readonly Queue<(string Sender, string Conversation, string Id)> _recent = [];
    private readonly HashSet<(string Sender, string Conversation, string Id)> _accepted = [];
    private volatile YuanbaoConnection? _active;
    private int _disposed;

    public YuanbaoChannel(ChannelAccess access, bool requireMention = false,
        string appIdVariable = "YUANBAO_APP_ID", string appSecretVariable = "YUANBAO_APP_SECRET")
        : this(access, requireMention, appIdVariable, appSecretVariable, null, ChannelTransport.ConnectAsync) { }

    internal YuanbaoChannel(ChannelAccess access, bool requireMention, string appIdVariable,
        string appSecretVariable, HttpMessageHandler? http, Func<Uri, CancellationToken, Task<WebSocket>> connect)
    {
        ArgumentNullException.ThrowIfNull(access);
        _access = access;
        _requireMention = requireMention;
        _appId = ChannelTransport.Credential(appIdVariable);
        _secret = ChannelTransport.Credential(appSecretVariable);
        _http = new(http);
        _connect = connect;
    }

    public string Name => "yuanbao";
    public bool IsConnected => _active != null;

    public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) =>
        _http.RunAsync(handler, cancellationToken, ReceiveAsync);

    private async Task<(string Bot, string Source, string Token)> SignAsync(CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            string nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            string timestamp = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8))
                .ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
            byte[] digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_secret),
                Encoding.UTF8.GetBytes(nonce + timestamp + _appId + _secret));
            var body = new { app_key = _appId, nonce, timestamp, signature = Convert.ToHexStringLower(digest) };
            JsonElement result;
            try
            {
                result = await _http.SendJsonAsync(HttpMethod.Post, SignEndpoint, body, ct);
            }
            catch (JsonException)
            {
                throw new HttpRequestException("Invalid Yuanbao sign-token response.");
            }
            long? code = result.Number("code");
            var data = result.Field("data");
            if (code == 0 && data.Text("bot_id") is { Length: > 0 } bot && data.Text("token") is { Length: > 0 } token)
                return (bot, data.Text("source") ?? "bot", token);
            if (code != 10099 || attempt == 3)
                throw new HttpRequestException("Yuanbao token request rejected.");
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private async Task ReceiveAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        var ct = lifetime.Token;
        ct.ThrowIfCancellationRequested();
        var (bot, source, token) = await SignAsync(ct);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(30));
        using var socket = await _connect(Gateway, startup.Token);
        var connection = new YuanbaoConnection(socket, bot, ct);
        await connection.BindAsync(source, token, startup.Token);
        _active = connection;
        try
        {
            await connection.PumpAsync(frame => Parse(frame, bot),
                message => AdmitAsync(handler, message, ct), lifetime);
        }
        finally
        {
            _active = null;
            await lifetime.CancelAsync();
        }
    }

    private async Task AdmitAsync(IChannelHandler handler, IncomingMessage message, CancellationToken ct)
    {
        var key = (message.SenderId, message.Target.ConversationId, message.EventId);
        if (_accepted.Contains(key)) return;
        await handler.HandleAsync(message, ct);
        _accepted.Add(key);
        _recent.Enqueue(key);
        if (_recent.Count > 5000) _accepted.Remove(_recent.Dequeue());
    }

    private IncomingMessage? Parse(byte[] bytes, string bot)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var push = document.RootElement;
            string? command = push.Text("callback_command");
            if (command is not ("Group.AfterSendMsg" or "C2C.AfterSendMsg")) return null;
            bool group = command == "Group.AfterSendMsg";
            string? sender = push.Text("from_account");
            if (string.IsNullOrWhiteSpace(sender) || sender == bot || sender.StartsWith("bot_", StringComparison.Ordinal))
                return null;
            string? groupCode = push.Text("group_code");
            if (group && string.IsNullOrWhiteSpace(groupCode) ||
                !group && (!string.IsNullOrEmpty(groupCode) ||
                    push.Text("to_account") is { Length: > 0 } recipient && recipient != bot))
                return null;

            string conversation = group ? "group:" + groupCode : "dm:" + sender;
            if (!_access.Accepts(sender, conversation)) return null;
            var elements = push.Field("msg_body");
            if (elements.ValueKind != JsonValueKind.Array) return null;
            List<string> parts = [];
            bool mentioned = false;
            foreach (var item in elements.EnumerateArray())
            {
                var raw = item.Field("msg_content");
                var content = Object(raw);
                var metadata = Object(content.Field("data"));
                switch (item.Text("msg_type"))
                {
                    case "TIMCustomElem":
                        mentioned |= metadata.Number("elem_type") == 1002 && metadata.Text("user_id") == bot;
                        break;
                    case "TIMTextElem":
                        if (metadata.Number("elem_type") == 1013) return null;
                        string? text = content.ValueKind == JsonValueKind.Undefined && raw.ValueKind == JsonValueKind.String
                            ? raw.GetString() : content.Text("text");
                        text = text?.Replace("@" + bot, "", StringComparison.Ordinal).Trim();
                        if (!string.IsNullOrWhiteSpace(text)) parts.Add(text);
                        break;
                }
            }
            if (parts.Count == 0 || group && _requireMention && !mentioned) return null;
            var quote = Object(push.Field("cloud_custom_data")).Field("quote");
            if (quote.ValueKind == JsonValueKind.Object)
            {
                string? description = quote.Text("desc")?.Trim();
                string label = quote.Number("type") switch { 2 => "image", 3 => "file", _ => "message" };
                parts.Insert(0, string.IsNullOrEmpty(description)
                    ? $"[quoted {label}]" : $"[quoted {label}: {description}]");
            }
            var eventId = Id(push, "msg_id") ?? Id(push, "msg_key") ?? Guid.NewGuid().ToString("N");
            return new(Name, eventId, sender, $"yuanbao:{conversation}", new(conversation),
                string.Join('\n', parts), group);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Id(JsonElement item, string key) =>
        item.Text(key) is { Length: > 0 } value ? value : item.Number(key)?.ToString(CultureInfo.InvariantCulture);

    private static JsonElement Object(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.String) return item;
        try { return JsonSerializer.Deserialize<JsonElement>(item.GetString()!); }
        catch (JsonException) { return default; }
    }

    public async Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _access.Authorize(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var (group, destination) = YuanbaoConnection.Destination(target.ConversationId);
        var connection = _active ?? throw new InvalidOperationException("Yuanbao is disconnected.");
        connection.ValidateReply(target);
        List<string> receipts = [];
        foreach (var chunk in ChannelTransport.Chunks(text, 2800))
            receipts.Add(await connection.SendAsync(group, destination, chunk, cancellationToken));
        return receipts;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stop.Cancel(); }
        finally
        {
            _stop.Dispose();
            _http.Dispose();
        }
    }
}
