using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Channels;

/// <summary>WeChat Personal iLink long polling and replies bound to an admitted message.</summary>
public sealed class WeChatChannel : ITextChannel
{
    private static readonly Uri Api = new("https://ilinkai.weixin.qq.com/ilink/bot/");
    private static readonly object BaseInfo = new { channel_version = "2.0.1" };
    private const int HistoryLimit = 2000;
    private readonly ChannelAccess _access;
    private readonly ChannelTransport _transport;
    private readonly string _token;
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Dictionary<ChannelTarget, Reply> _replies = [];
    private readonly HashSet<string> _accepted = [];
    private readonly Dictionary<string, (string EventId, long At)> _recent = [];
    private readonly Queue<(string EventId, string TextKey, ChannelTarget Target)> _history = new();
    private string _cursor = "";

    private sealed class Reply(string sender, string context)
    {
        public string Sender { get; } = sender;
        public string Context { get; } = context;
    }

    public WeChatChannel(ChannelAccess access, string botTokenVariable = "WECHAT_BOT_TOKEN")
        : this(access, botTokenVariable, null) { }

    internal WeChatChannel(ChannelAccess access, string botTokenVariable, HttpMessageHandler? handler,
        TimeProvider? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _access = access ?? throw new ArgumentNullException(nameof(access));
        _token = ChannelTransport.Credential(botTokenVariable);
        _transport = new ChannelTransport(handler);
        _clock = clock ?? TimeProvider.System;
        _delay = delay ?? Task.Delay;
    }

    public string Name => "wechat";

    public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) =>
        _transport.RunAsync(handler, cancellationToken, ReceiveAsync);

    private async Task<JsonElement> PostAsync(string action, object body, int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var uin = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)).ToString(CultureInfo.InvariantCulture);
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = $"Bearer {_token}",
            ["AuthorizationType"] = "ilink_bot_token",
            ["X-WECHAT-UIN"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(uin))
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            var result = await _transport.SendJsonAsync(HttpMethod.Post, new Uri(Api, action), body,
                timeout.Token, headers);
            if (result.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Invalid WeChat response.");
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("WeChat request timed out.");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Invalid WeChat response.");
        }
    }

    private static bool Failed(JsonElement result) =>
        (result.TryGetProperty("ret", out _) && result.Number("ret") != 0) ||
        (result.TryGetProperty("errcode", out _) && result.Number("errcode") != 0);

    private static bool HasCode(JsonElement result, int code) =>
        result.Number("ret") == code || result.Number("errcode") == code;

    private async Task ReceiveAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        int networkFailures = 0, apiFailures = 0, staleFailures = 0;
        bool disconnected = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement result;
            try
            {
                result = await PostAsync("getupdates", new { get_updates_buf = _cursor, base_info = BaseInfo },
                    45, cancellationToken);
                if (result.Field("msgs").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Array)
                    && !Failed(result))
                    throw new InvalidDataException("Invalid WeChat message list.");
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException)
            {
                apiFailures = staleFailures = 0;
                var seconds = Math.Min(5 << Math.Min(networkFailures++, 5), 120);
                await _delay(TimeSpan.FromSeconds(seconds), cancellationToken);
                continue;
            }

            networkFailures = 0;
            if (Failed(result))
            {
                var stale = HasCode(result, -14);
                staleFailures = stale ? staleFailures + 1 : 0;
                if (staleFailures >= 2)
                {
                    disconnected = true;
                    lock (_replies) _replies.Clear();
                }
                if (stale) apiFailures = 0;
                int seconds = stale ? 10 : Math.Min(3 << Math.Min(apiFailures++, 5), 90);
                if (disconnected && (stale || result.Number("ret") == -1))
                    seconds = 3600;
                await _delay(TimeSpan.FromSeconds(seconds), cancellationToken);
                continue;
            }

            disconnected = false;
            apiFailures = staleFailures = 0;
            // Host failures must escape the retry loop. Keep the old cursor for unaccepted events.
            if (result.Field("msgs") is { ValueKind: JsonValueKind.Array } messages)
            {
                foreach (var message in messages.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await AdmitAsync(message, handler, cancellationToken);
                }
            }
            if (result.Text("get_updates_buf") is { Length: > 0 } next)
                _cursor = next;
        }
    }

    private static string Digest(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool ValidId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Any(c => c == ':' || char.IsControl(c) || char.IsWhiteSpace(c));

    private static string? MessageId(JsonElement value, string name) =>
        value.Field(name) switch
        {
            { ValueKind: JsonValueKind.String } id when !string.IsNullOrWhiteSpace(id.GetString()) => id.GetString(),
            { ValueKind: JsonValueKind.Number } id when id.TryGetUInt64(out var number) && number > 0 => id.GetRawText(),
            _ => null
        };

    private async Task AdmitAsync(JsonElement message, IChannelHandler handler, CancellationToken cancellationToken)
    {
        if (message.Number("message_type") != 1 || message.Text("from_user_id") is not { } sender ||
            !ValidId(sender) || message.Field("group_id").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String))
            return;

        string? group = message.Text("group_id");
        bool isGroup = !string.IsNullOrEmpty(group);
        if (isGroup && !ValidId(group)) return;
        string session = isGroup ? $"wechat:group:{group}" : $"wechat:{sender}";
        if (!_access.Accepts(sender, session)) return;

        string? context = message.Text("context_token");
        if (string.IsNullOrWhiteSpace(context)) context = null;
        string? id = MessageId(message, "msg_id") ?? MessageId(message, "message_id");
        if (context == null && id == null) return;
        string eventId = Digest(context ?? $"{sender}_{id}");
        if (_accepted.Contains(eventId)) return;
        string text = ReadText(message.Field("item_list"));
        if (text.Length == 0) return;
        string textKey = Digest($"{session}\n{sender}\n{text}");
        if (_recent.TryGetValue(textKey, out var prior) &&
            _clock.GetElapsedTime(prior.At) < TimeSpan.FromSeconds(30)) return;

        // A callback may reply immediately. Revoke its handle if admission fails.
        var target = new ChannelTarget(session, context == null ? null : Guid.NewGuid().ToString("N"));
        if (context != null)
            lock (_replies) _replies.Add(target, new Reply(sender, context));
        try
        {
            await handler.HandleAsync(new IncomingMessage(Name, eventId, sender, session, target, text, isGroup),
                cancellationToken);
        }
        catch
        {
            lock (_replies) _replies.Remove(target);
            throw;
        }

        _accepted.Add(eventId);
        _recent[textKey] = (eventId, _clock.GetTimestamp());
        _history.Enqueue((eventId, textKey, target));
        if (_history.Count > HistoryLimit)
        {
            var oldest = _history.Dequeue();
            _accepted.Remove(oldest.EventId);
            if (_recent[oldest.TextKey].EventId == oldest.EventId) _recent.Remove(oldest.TextKey);
            lock (_replies) _replies.Remove(oldest.Target);
        }
    }

    private static string ReadText(JsonElement items)
    {
        if (items.ValueKind != JsonValueKind.Array) return "";
        List<string> quotes = [], parts = [];
        foreach (var item in items.EnumerateArray())
        {
            var quoted = item.Field("ref_msg").Field("message_item");
            if (TextPart(quoted) is { Length: > 0 } quote)
                quotes.Add(quoted.Number("type") == 3 ? $"[quoted voice: {quote}]" : $"[quoted message: {quote}]");
            if (TextPart(item) is { Length: > 0 } text)
                parts.Add(text);
        }
        return string.Join("\n", quotes.Concat(parts));

        static string? TextPart(JsonElement item) => item.Number("type") switch
        {
            1 => item.Field("text_item").Text("text")?.Trim(),
            3 => (item.Field("voice_item").Field("text_item").Text("text") ??
                item.Field("voice_item").Text("text"))?.Trim(),
            _ => null
        };
    }

    /// <summary>Use the exact incoming target. A receipt without a server ID returns the client ID.</summary>
    public async Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _access.Authorize(target);
        List<string> receipts = [];
        foreach (string chunk in ChannelTransport.Chunks(text, 3000))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reply reply;
            lock (_replies)
                reply = _replies.GetValueOrDefault(target) ??
                    throw new UnauthorizedAccessException("WeChat requires an active reply target.");
            string clientId = Guid.NewGuid().ToString();
            var msg = new
            {
                from_user_id = "",
                to_user_id = reply.Sender,
                client_id = clientId,
                message_type = 2,
                message_state = 2,
                context_token = reply.Context,
                item_list = new[] { new { type = 1, text_item = new { text = chunk } } }
            };
            var result = await PostAsync("sendmessage", new { msg, base_info = BaseInfo }, 15, cancellationToken);
            if (Failed(result))
            {
                lock (_replies)
                {
                    if (HasCode(result, -14)) _replies.Clear();
                    else if (HasCode(result, -2)) _replies.Remove(target);
                }
                throw new InvalidOperationException("WeChat rejected the reply.");
            }

            string? id = MessageId(result, "message_id");
            if (id == null && !result.TryGetProperty("ret", out _) && !result.TryGetProperty("errcode", out _))
                throw new InvalidDataException("Missing WeChat delivery receipt.");
            receipts.Add(id == null || id == reply.Context || id == _token ? clientId : id);
        }
        return receipts;
    }

    public void Dispose()
    {
        _transport.Dispose();
        lock (_replies) _replies.Clear();
    }
}
