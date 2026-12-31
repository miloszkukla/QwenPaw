using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace QwenPaw.Channels;

/// <summary>Discord bot with one Gateway shard. Enable the Message Content intent in the bot settings.</summary>
public sealed class DiscordChannel : ITextChannel
{
    private static readonly Uri Api = new("https://discord.com/api/v10/");
    // GUILDS, GUILD_MESSAGES, DIRECT_MESSAGES, MESSAGE_CONTENT.
    private const int Intents = 1 | (1 << 9) | (1 << 12) | (1 << 15);
    private readonly ChannelAccess _access;
    private readonly ChannelTransport _transport;
    private readonly string _token;
    private readonly bool _requireMention;
    private readonly bool _acceptBotMessages;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;
    private readonly Func<TimeSpan, CancellationToken, Task> _reconnectDelay;
    private readonly HashSet<string> _accepted = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public DiscordChannel(ChannelAccess access, bool requireMention = false, bool acceptBotMessages = false,
        string botTokenVariable = "DISCORD_TOKEN")
        : this(access, requireMention, acceptBotMessages, botTokenVariable, null, ChannelTransport.ConnectAsync,
            Task.Delay) { }

    internal DiscordChannel(ChannelAccess access, bool requireMention, bool acceptBotMessages, string botTokenVariable,
        HttpMessageHandler? http, Func<Uri, CancellationToken, Task<WebSocket>> connect,
        Func<TimeSpan, CancellationToken, Task> reconnectDelay)
    {
        ArgumentNullException.ThrowIfNull(access);
        _access = access;
        _requireMention = requireMention;
        _acceptBotMessages = acceptBotMessages;
        _token = ChannelTransport.Credential(botTokenVariable);
        _transport = new ChannelTransport(http);
        _connect = connect;
        _reconnectDelay = reconnectDelay;
    }

    public string Name => "discord";

    public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) =>
        _transport.RunAsync(handler, cancellationToken, ReceiveAsync);

    private sealed class Session
    {
        public string? Id;
        public string? User;
        public Uri? ResumeUrl;
        public long? Sequence;
        public readonly Dictionary<string, HashSet<string>> Roles = new(StringComparer.Ordinal);
    }

    private static Uri GatewayUrl(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != "wss" ||
            !url.IsDefaultPort || url.UserInfo.Length != 0 ||
            !(url.IdnHost == "gateway.discord.gg" || url.IdnHost.StartsWith("gateway-", StringComparison.Ordinal) &&
                url.IdnHost.EndsWith(".discord.gg", StringComparison.Ordinal)))
            throw new InvalidDataException("Invalid Discord Gateway endpoint.");
        return new Uri(url, "/?v=10&encoding=json");
    }

    private async Task ReceiveAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        var info = await _transport.RequestAsync(HttpMethod.Get, new Uri(Api, "gateway/bot"), "Bot", _token,
            null, cancellationToken);
        if (info.Field("session_start_limit").Number("remaining") == 0)
            throw new InvalidOperationException("Discord Gateway session start limit reached.");
        var gateway = GatewayUrl(info.Text("url"));
        var session = new Session();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // Keep heartbeat traffic independent of the host queue. On overflow, resume at the last accepted event.
            var queue = Channel.CreateBounded<JsonElement>(64);
            Task delivery = DispatchAsync(session, queue.Reader, handler, stop, cancellationToken);
            bool reset = false;
            try
            {
                using var socket = await _connect(session.ResumeUrl ?? gateway, stop.Token);
                reset = await PumpAsync(socket, session, queue.Writer, stop.Token);
            }
            catch (WebSocketException) when (!cancellationToken.IsCancellationRequested)
            {
                // Transport disconnects can resume. Host errors propagate from delivery below.
            }
            finally
            {
                queue.Writer.TryComplete();
                await delivery;
            }

            if (reset)
                session = new Session();
            await _reconnectDelay(TimeSpan.FromSeconds(session.Id == null ? 5 : 1), cancellationToken);
        }
    }

    private static bool ResetAfterClose(WebSocket socket) => (int?)socket.CloseStatus switch
    {
        4004 or 4010 or 4011 or 4012 or 4013 or 4014 =>
            throw new InvalidOperationException($"Discord Gateway rejected the bot or its intents ({(int?)socket.CloseStatus})."),
        4007 or 4009 => true,
        _ => false
    };

    private async Task<bool> PumpAsync(WebSocket socket, Session session, ChannelWriter<JsonElement> writer,
        CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = lifetime.Token;
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        var hello = await ChannelTransport.ReadAsync(socket, token);
        lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
        if (hello is null)
            return ResetAfterClose(socket);
        if (hello.Value.Number("op") != 10 ||
            hello.Value.Field("d").Number("heartbeat_interval") is not long interval || interval is <= 0 or > int.MaxValue)
            throw new InvalidDataException("Discord Gateway did not supply a valid heartbeat interval.");

        long? sequence = session.Sequence;
        if (session.Id is { } sessionId)
        {
            var resume = new { op = 6, d = new { token = _token, session_id = sessionId, seq = sequence } };
            await ChannelTransport.SendAsync(socket, resume, token);
        }
        else
        {
            var properties = new { os = Environment.OSVersion.Platform.ToString(), browser = "QwenPaw", device = "QwenPaw" };
            var identify = new { op = 2, d = new { token = _token, intents = Intents, properties } };
            await ChannelTransport.SendAsync(socket, identify, token);
        }

        bool awaitingAck = false;
        Task heartbeat = Task.Delay(Random.Shared.Next((int)interval), token);
        var read = ChannelTransport.ReadAsync(socket, token);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (await Task.WhenAny(heartbeat, read) == heartbeat)
                {
                    if (awaitingAck)
                        return false;
                    await ChannelTransport.SendAsync(socket, new { op = 1, d = sequence }, token);
                    awaitingAck = true;
                    heartbeat = Task.Delay((int)interval, token);
                    continue;
                }

                if (await read is not { } packet)
                    return ResetAfterClose(socket);
                switch (packet.Number("op"))
                {
                    case 0:
                        if (!writer.TryWrite(packet))
                            return false;
                        sequence = packet.Number("s") ?? throw new InvalidDataException("Discord sequence missing.");
                        break;
                    case 1:
                        await ChannelTransport.SendAsync(socket, new { op = 1, d = sequence }, token);
                        break;
                    case 7:
                        return false;
                    case 9:
                        return packet.Field("d").ValueKind != JsonValueKind.True;
                    case 11:
                        awaitingAck = false;
                        break;
                }
                read = ChannelTransport.ReadAsync(socket, token);
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            await ((Task)read).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task DispatchAsync(Session session, ChannelReader<JsonElement> reader, IChannelHandler handler,
        CancellationTokenSource stop, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var packet in reader.ReadAllAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var data = packet.Field("d");
                switch (packet.Text("t"))
                {
                    case "READY":
                        session.Id = data.Text("session_id") ?? throw new InvalidDataException("Discord session missing.");
                        session.User = data.Field("user").Text("id") ?? throw new InvalidDataException("Discord user missing.");
                        session.ResumeUrl = GatewayUrl(data.Text("resume_gateway_url"));
                        break;
                    case "GUILD_CREATE" when data.Text("id") is string guild:
                        if (data.Field("members") is { ValueKind: JsonValueKind.Array } members)
                            foreach (var member in members.EnumerateArray())
                                UpdateRoles(session, guild, member);
                        break;
                    case "GUILD_MEMBER_UPDATE" when data.Text("guild_id") is string guild:
                        UpdateRoles(session, guild, data);
                        break;
                    case "GUILD_DELETE" when data.Text("id") is string guild:
                        session.Roles.Remove(guild);
                        break;
                    case "MESSAGE_CREATE" when session.User != null:
                        var message = ReadMessage(data, session);
                        if (message is null || _accepted.Contains(message.EventId))
                            break;
                        await handler.HandleAsync(message, cancellationToken);
                        _accepted.Add(message.EventId);
                        _order.Enqueue(message.EventId);
                        if (_order.Count > 500)
                            _accepted.Remove(_order.Dequeue());
                        break;
                }
                session.Sequence = packet.Number("s");
            }
        }
        catch
        {
            await stop.CancelAsync();
            throw;
        }
    }

    private static void UpdateRoles(Session session, string guild, JsonElement member)
    {
        if (member.Field("user").Text("id") != session.User || member.Field("roles").ValueKind != JsonValueKind.Array)
            return;
        session.Roles[guild] = member.Field("roles").EnumerateArray()
            .Where(role => role.ValueKind == JsonValueKind.String).Select(role => role.GetString()!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static bool IsId(string id) =>
        id.Length > 0 && id[0] != '0' && ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private IncomingMessage? ReadMessage(JsonElement data, Session session)
    {
        var author = data.Field("author");
        if (author.Text("id") is not string sender || !IsId(sender) || sender == session.User ||
            !_acceptBotMessages && author.Field("bot").ValueKind == JsonValueKind.True ||
            data.Text("id") is not string id || !IsId(id) ||
            data.Text("channel_id") is not string channel || data.Text("content") is not string content)
            return null;

        string? guild = data.Text("guild_id");
        if (guild != null)
        {
            // Discord uses the starter message ID as the thread ID when HAS_THREAD is set.
            channel = data.Field("thread").Text("id") ?? ((data.Number("flags") & 32) == 32 ? id : channel);
        }
        if (!IsId(channel) || !_access.Accepts(sender, channel))
            return null;

        bool mentioned = data.Field("mention_everyone").ValueKind == JsonValueKind.True;
        if (data.Field("mentions") is { ValueKind: JsonValueKind.Array } mentions &&
            mentions.EnumerateArray().Any(user => user.Text("id") == session.User))
        {
            mentioned = true;
            content = content.Replace($"<@{session.User}>", "").Replace($"<@!{session.User}>", "");
        }
        if (guild != null && !mentioned && session.Roles.TryGetValue(guild, out var roles) &&
            data.Field("mention_roles") is { ValueKind: JsonValueKind.Array } roleMentions)
        {
            foreach (var role in roleMentions.EnumerateArray())
            {
                if (role.ValueKind == JsonValueKind.String && role.GetString() is string roleId && roles.Contains(roleId))
                {
                    mentioned = true;
                    content = content.Replace($"<@&{roleId}>", "");
                }
            }
        }
        if ((guild != null && _requireMention && !mentioned) || string.IsNullOrWhiteSpace(content))
            return null;

        string sessionId = guild == null ? $"discord:dm:{sender}" : $"discord:ch:{channel}";
        return new(Name, id, sender, sessionId, new(channel), content.Trim(), guild != null);
    }

    private static IEnumerable<string> Parts(string text)
    {
        if (text.Length <= 2000 || !(text.Contains("```") || text.Contains("~~~")))
        {
            foreach (var part in ChannelTransport.Chunks(text, 2000))
                yield return part;
            yield break;
        }

        // Reserve room to close and reopen a fenced code block between native messages.
        string? fence = null;
        int remaining = text.Length;
        foreach (string part in ChannelTransport.Chunks(text, 1850))
        {
            string prefix = fence == null ? "" : fence + "\n";
            remaining -= part.Length;
            foreach (string line in part.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
                    fence = fence != null ? null : trimmed.Length <= 128 ? trimmed : trimmed[..3];
            }
            string suffix = fence == null || remaining == 0 ? "" : "\n" + fence[..3];
            yield return prefix + part + suffix;
        }
    }

    public async Task<IReadOnlyList<string>> SendAsync(
        ChannelTarget target, string text, CancellationToken cancellationToken = default)
    {
        _access.Authorize(target);
        if (!IsId(target.ConversationId) || target.ThreadId != null)
            throw new ArgumentException("Supply the Discord channel or thread ID as ConversationId.", nameof(target));
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var url = new Uri(Api, $"channels/{target.ConversationId}/messages");
        var receipts = new List<string>();
        foreach (string part in Parts(text))
        {
            var body = new { content = part, allowed_mentions = new { parse = Array.Empty<string>() } };
            var result = await _transport.RequestAsync(HttpMethod.Post, url, "Bot", _token, body, cancellationToken);
            if (result.Text("id") is not string id || !IsId(id))
                throw new InvalidDataException("Discord did not return a message ID.");
            receipts.Add(id);
        }
        return receipts;
    }

    public void Dispose() => _transport.Dispose();
}
