using System.Net.WebSockets;
using System.Text.Json;

namespace QwenPaw.Channels;

/// <summary>Single-workspace Slack Socket Mode receiver with Web API delivery.</summary>
public sealed class SlackChannel : ITextChannel
{
    private const string Api = "https://slack.com/api/";
    private readonly ChannelAccess _access;
    private readonly ChannelTransport _transport;
    private readonly string _botToken;
    private readonly string _appTokenVariable;
    private readonly bool _requireMention;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;
    private readonly HashSet<string> _accepted = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public SlackChannel(ChannelAccess access, bool requireMention = true,
        string botTokenVariable = "SLACK_BOT_TOKEN", string appTokenVariable = "SLACK_APP_TOKEN")
        : this(access, requireMention, botTokenVariable, appTokenVariable, null, ConnectAsync) { }

    internal SlackChannel(ChannelAccess access, bool requireMention, string botTokenVariable,
        string appTokenVariable, HttpMessageHandler? http, Func<Uri, CancellationToken, Task<WebSocket>> connect)
    {
        ArgumentNullException.ThrowIfNull(access);
        _access = access;
        _requireMention = requireMention;
        _botToken = ChannelTransport.Credential(botTokenVariable);
        _appTokenVariable = appTokenVariable;
        _transport = new ChannelTransport(http);
        _connect = connect;
    }

    public string Name => "slack";

    public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) =>
        _transport.RunAsync(handler, cancellationToken, ReceiveAsync);

    private async Task ReceiveAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        string appToken = ChannelTransport.Credential(_appTokenVariable);
        var identity = await _transport.PostAsync(Api + "auth.test", _botToken, null, cancellationToken);
        string? team = identity.Text("team_id");
        string? user = identity.Text("user_id");
        if (string.IsNullOrWhiteSpace(team) || string.IsNullOrWhiteSpace(user))
            throw new InvalidDataException("Slack did not identify a bot workspace.");

        while (true)
        {
            var result = await _transport.PostAsync(Api + "apps.connections.open", appToken, null, cancellationToken);
            if (!Uri.TryCreate(result.Text("url"), UriKind.Absolute, out var url) || url.Scheme != "wss" ||
                !url.IdnHost.EndsWith(".slack.com", StringComparison.OrdinalIgnoreCase) ||
                !url.IsDefaultPort || url.UserInfo.Length > 0)
                throw new InvalidDataException("Invalid Slack Socket Mode endpoint.");

            using (var socket = await _connect(url, cancellationToken))
            {
                await ListenAsync(socket, team, user, handler, cancellationToken);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }

    private static async Task<WebSocket> ConnectAsync(Uri url, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(url, cancellationToken);
            return socket;
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException)
        {
            socket.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            // The one-use Slack ticket is part of the URL.
            throw new WebSocketException("Slack Socket Mode connection failed.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task ListenAsync(WebSocket socket, string team, string user,
        IChannelHandler handler, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var frame = new MemoryStream();
        while (true)
        {
            frame.SetLength(0);
            WebSocketReceiveResult part;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
                if (part.MessageType == WebSocketMessageType.Close)
                    return;
                if (part.MessageType != WebSocketMessageType.Text || frame.Length + part.Count > 1024 * 1024)
                    throw new InvalidDataException("Invalid Slack Socket Mode frame.");
                frame.Write(buffer, 0, part.Count);
            } while (!part.EndOfMessage);

            using var document = JsonDocument.Parse(frame.GetBuffer().AsMemory(0, (int)frame.Length));
            var envelope = document.RootElement;
            if (envelope.Text("type") == "disconnect")
            {
                if (envelope.Text("reason") == "link_disabled")
                    throw new InvalidOperationException("Slack Socket Mode is disabled.");
                return;
            }
            if (envelope.Text("envelope_id") is not string id)
                continue;

            if (ReadMessage(envelope, team, user) is { } message && !_accepted.Contains(message.EventId))
            {
                await handler.HandleAsync(message, cancellationToken);
                // Deduplicate paired message/app_mention events, including across socket refreshes.
                _accepted.Add(message.EventId);
                _order.Enqueue(message.EventId);
                if (_order.Count > 1024)
                    _accepted.Remove(_order.Dequeue());
            }
            var ack = JsonSerializer.SerializeToUtf8Bytes(new { envelope_id = id });
            await socket.SendAsync(new ArraySegment<byte>(ack), WebSocketMessageType.Text, true, cancellationToken);
        }
    }

    private IncomingMessage? ReadMessage(JsonElement envelope, string team, string user)
    {
        var payload = envelope.Field("payload");
        var item = payload.Field("event");
        string? type = item.Text("type");
        if (envelope.Text("type") != "events_api" || payload.Text("team_id") != team ||
            type is not ("message" or "app_mention") || item.Text("bot_id") != null ||
            item.Text("subtype") is not (null or "" or "file_share" or "thread_broadcast") ||
            item.Text("channel") is not string channel || !IsConversation(channel) ||
            item.Text("user") is not string sender || sender == user || !_access.Accepts(sender, channel) ||
            item.Text("ts") is not string ts || !IsTimestamp(ts) || item.Text("text") is not string text)
            return null;

        bool group = channel[0] != 'D';
        string? thread = item.Text("thread_ts");
        if (thread != null && !IsTimestamp(thread))
            return null;

        string mention = $"<@{user}>";
        if (group && (_requireMention || thread != null) &&
            type != "app_mention" && !text.Contains(mention, StringComparison.Ordinal))
            return null;

        text = text.Trim();
        if (text.StartsWith(mention, StringComparison.Ordinal) && text[mention.Length..].TrimStart().StartsWith('/'))
            text = text[mention.Length..].TrimStart();
        if (text.Length == 0)
            return null;

        string session = thread != null ? $"slack:thread:{channel}:{thread}" :
            group ? $"slack:ch:{channel}" : $"slack:dm:{sender}";
        return new(Name, $"msg:{channel}:{ts}", sender, session, new(channel, thread), text, group);
    }

    private static bool IsConversation(string id) =>
        id.Length > 1 && id[0] is 'C' or 'D' or 'G' && id.All(char.IsAsciiLetterOrDigit);

    private static bool IsTimestamp(string value)
    {
        int dot = value.IndexOf('.');
        return dot > 0 && dot < value.Length - 1 &&
            value[..dot].All(char.IsAsciiDigit) && value[(dot + 1)..].All(char.IsAsciiDigit);
    }

    public async Task<IReadOnlyList<string>> SendAsync(
        ChannelTarget target, string text, CancellationToken cancellationToken = default)
    {
        _access.Authorize(target);
        if (!IsConversation(target.ConversationId) || target.ThreadId is { } thread && !IsTimestamp(thread))
            throw new ArgumentException("Expected a Slack conversation ID and optional parent timestamp.", nameof(target));

        var receipts = new List<string>();
        foreach (string part in ChannelTransport.Chunks(text, 30000))
        {
            var request = new
            {
                channel = target.ConversationId,
                thread_ts = target.ThreadId,
                text = part,
                mrkdwn = false,
                unfurl_links = false,
                unfurl_media = false
            };
            var response = await _transport.PostAsync(Api + "chat.postMessage", _botToken, request, cancellationToken);
            if (response.Text("ts") is not string ts || !IsTimestamp(ts))
                throw new InvalidDataException("Slack did not return a delivery receipt.");
            receipts.Add(ts);
        }
        return receipts;
    }

    public void Dispose() => _transport.Dispose();
}
