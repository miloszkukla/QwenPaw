using System.Net.WebSockets;
using System.Text.Json;

namespace QwenPaw.Channels;

/// <summary>Mattermost API v4 text posts. Supply the server base URL, including any deployment subpath.</summary>
public sealed class MattermostChannel : ITextChannel
{
    private readonly ChannelAccess _access;
    private readonly ChannelTransport _transport;
    private readonly Uri _api;
    private readonly string _token;
    private readonly bool _follow;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;
    private readonly HashSet<string> _accepted = new(StringComparer.Ordinal);
    private readonly Queue<(string Id, ChannelTarget Target)> _order = new();
    private readonly Dictionary<ChannelTarget, string> _participated = new();

    public MattermostChannel(ChannelAccess access, Uri endpoint, bool threadFollowWithoutMention = false,
        string botTokenVariable = "MATTERMOST_BOT_TOKEN")
        : this(access, endpoint, threadFollowWithoutMention, botTokenVariable, null, ChannelTransport.ConnectAsync) { }

    internal MattermostChannel(ChannelAccess access, Uri endpoint, bool threadFollowWithoutMention,
        string botTokenVariable, HttpMessageHandler? http, Func<Uri, CancellationToken, Task<WebSocket>> connect)
    {
        ArgumentNullException.ThrowIfNull(access);
        _access = access;
        _api = new Uri(ChannelTransport.ValidateBaseUri(endpoint), "api/v4/");
        _token = ChannelTransport.Credential(botTokenVariable);
        _follow = threadFollowWithoutMention;
        _transport = new ChannelTransport(http);
        _connect = connect;
    }

    public string Name => "mattermost";

    public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) =>
        _transport.RunAsync(handler, cancellationToken, ReceiveAsync);

    private async Task ReceiveAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        var identity = await _transport.RequestAsync(HttpMethod.Get, new Uri(_api, "users/me"),
            "Bearer", _token, null, cancellationToken);
        if (identity.Text("id") is not string botId || !IsId(botId))
            throw new InvalidDataException("Mattermost did not return a bot identity.");

        string? mention = identity.Text("username") is { Length: > 0 } user ? "@" + user : null;
        var endpoint = new UriBuilder(new Uri(_api, "websocket"))
        {
            Scheme = _api.Scheme == "https" ? "wss" : "ws"
        }.Uri;

        while (true)
        {
            using (var socket = await _connect(endpoint, cancellationToken))
            {
                await AuthenticateAsync(socket, cancellationToken);
                while (await ChannelTransport.ReadAsync(socket, cancellationToken) is { } frame)
                {
                    if (ReadMessage(frame, botId, mention) is not { } message || _accepted.Contains(message.EventId))
                        continue;

                    await handler.HandleAsync(message, cancellationToken);
                    // A failed handoff must neither suppress the next delivery nor enable thread following.
                    _accepted.Add(message.EventId);
                    _order.Enqueue((message.EventId, message.Target));
                    if (_follow && message.IsGroup)
                        _participated[message.Target] = message.EventId;
                    if (_order.Count > 10_000)
                    {
                        var oldest = _order.Dequeue();
                        _accepted.Remove(oldest.Id);
                        if (_participated.GetValueOrDefault(oldest.Target) == oldest.Id)
                            _participated.Remove(oldest.Target);
                    }
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }

    private async Task AuthenticateAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var challenge = new { seq = 1, action = "authentication_challenge", data = new { token = _token } };
        await ChannelTransport.SendAsync(socket, challenge, timeout.Token);
        while (await ChannelTransport.ReadAsync(socket, timeout.Token) is { } reply)
        {
            if (reply.Number("seq_reply") != 1)
                continue;
            if (reply.Text("status") != "OK")
                throw new UnauthorizedAccessException("Mattermost WebSocket authentication failed.");
            return;
        }
        throw new WebSocketException("Mattermost closed the socket before authentication.");
    }

    private IncomingMessage? ReadMessage(JsonElement frame, string botId, string? mention)
    {
        var data = frame.Field("data");
        if (frame.Text("event") != "posted" || data.Text("post") is not string encoded ||
            data.Text("channel_type") is not ("D" or "O" or "P" or "G"))
            return null;

        JsonElement post;
        try
        {
            post = JsonSerializer.Deserialize<JsonElement>(encoded);
        }
        catch (JsonException)
        {
            return null;
        }

        if (post.Text("id") is not string id || !IsId(id) ||
            post.Text("user_id") is not string sender || sender == botId ||
            post.Text("channel_id") is not string channel || !IsId(channel) || !_access.Accepts(sender, channel) ||
            post.Text("message") is not string text)
            return null;

        bool group = data.Text("channel_type") != "D";
        string? root = post.Text("root_id");
        if (string.IsNullOrEmpty(root))
            root = group ? id : null;
        else if (!IsId(root))
            return null;

        var target = new ChannelTarget(channel, root);
        bool mentioned = false;
        if (mention != null)
        {
            // A longer username or the domain of an email is not a bot mention.
            int start = 0;
            while ((start = text.IndexOf(mention, start, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int end = start + mention.Length;
                if ((start == 0 || !IsNameCharacter(text[start - 1])) &&
                    (end == text.Length || !IsNameCharacter(text[end])))
                {
                    mentioned = true;
                    text = text.Remove(start, mention.Length);
                }
                else
                {
                    start = end;
                }
            }
        }
        static bool IsNameCharacter(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '.';
        if (group && !mentioned && !(_follow && _participated.ContainsKey(target)))
            return null;

        text = text.Trim();
        if (text.Length == 0)
            return null;
        string session = group ? $"mattermost_thread:{root}" : $"mattermost_dm:{channel}";
        return new(Name, id, sender, session, target, text, group);
    }

    public async Task<IReadOnlyList<string>> SendAsync(
        ChannelTarget target, string text, CancellationToken cancellationToken = default)
    {
        _access.Authorize(target);
        if (!IsId(target.ConversationId) || target.ThreadId is { } root && !IsId(root))
            throw new ArgumentException("Expected a Mattermost channel ID and optional root post ID.", nameof(target));

        var receipts = new List<string>();
        foreach (var part in ChannelTransport.Chunks(text, 4000))
        {
            var post = new { channel_id = target.ConversationId, message = part, root_id = target.ThreadId ?? "" };
            var result = await _transport.RequestAsync(HttpMethod.Post, new Uri(_api, "posts"),
                "Bearer", _token, post, cancellationToken);
            if (result.Text("id") is not string id || !IsId(id))
                throw new InvalidDataException("Mattermost did not return a post ID.");
            receipts.Add(id);
        }
        return receipts;
    }

    private static bool IsId(string id) =>
        id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public void Dispose() => _transport.Dispose();
}
