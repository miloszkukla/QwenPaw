using System.Globalization;
using System.Text.Json;

namespace QwenPaw.Channels;

/// <summary>Telegram Bot API long polling. Configure a single poller and disable webhooks for this bot.</summary>
public sealed class TelegramChannel : ITextChannel
{
    private readonly ChannelAccess _access;
    private readonly ChannelTransport _transport;
    private readonly string _endpoint;
    private readonly bool _requireMention;
    private long? _offset;

    public TelegramChannel(ChannelAccess access, bool requireMention = false,
        string botTokenVariable = "TELEGRAM_BOT_TOKEN")
        : this(access, requireMention, botTokenVariable, null) { }

    internal TelegramChannel(ChannelAccess access, bool requireMention, string botTokenVariable,
        HttpMessageHandler? http)
    {
        ArgumentNullException.ThrowIfNull(access);
        string token = ChannelTransport.Credential(botTokenVariable);
        if (!token.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_'))
            throw new InvalidOperationException("Invalid Telegram bot credential.");
        _endpoint = $"https://api.telegram.org/bot{token}/";
        _access = access;
        _requireMention = requireMention;
        _transport = new ChannelTransport(http);
    }

    public string Name => "telegram";

    public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) =>
        _transport.RunAsync(handler, cancellationToken, ReceiveAsync);

    private async Task ReceiveAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        var me = await _transport.PostAsync(_endpoint + "getMe", null, new { }, cancellationToken);
        var bot = me.Field("result");
        if (bot.Number("id") is not long botId || bot.Text("username") is not string username)
            throw new InvalidDataException("Telegram returned an invalid bot identity.");

        while (true)
        {
            var request = new { offset = _offset, timeout = 30, allowed_updates = new[] { "message", "edited_message" } };
            var response = await _transport.PostAsync(_endpoint + "getUpdates", null, request, cancellationToken);
            foreach (var update in response.Field("result").EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                long id = update.Number("update_id") ?? throw new InvalidDataException("Missing Telegram update ID.");
                if (id < _offset)
                    continue;
                if (ReadMessage(update, id, botId, username) is { } message)
                    await handler.HandleAsync(message, cancellationToken);
                // Only the next poll confirms the processed updates to Telegram.
                _offset = checked(id + 1);
            }
        }
    }

    private IncomingMessage? ReadMessage(JsonElement update, long id, long botId, string username)
    {
        var message = update.Field("message");
        if (message.ValueKind == JsonValueKind.Undefined)
            message = update.Field("edited_message");
        var from = message.Field("from");
        var chat = message.Field("chat");
        if (from.Number("id") is not long userId || userId == botId ||
            from.Field("is_bot").ValueKind != JsonValueKind.False ||
            message.Field("sender_chat").ValueKind == JsonValueKind.Object ||
            chat.Number("id") is not long chatId || chat.Text("type") is not ("private" or "group" or "supergroup"))
            return null;

        string sender = userId.ToString(CultureInfo.InvariantCulture);
        string conversation = chatId.ToString(CultureInfo.InvariantCulture);
        if (!_access.Accepts(sender, conversation))
            return null;

        bool group = chat.Text("type") != "private";
        string? text = ExtractText(message, botId, username, group && _requireMention);
        if (string.IsNullOrWhiteSpace(text))
            return null;

        string? thread = null;
        if (chat.Text("type") == "supergroup" && message.Field("is_topic_message").ValueKind == JsonValueKind.True &&
            message.Number("message_thread_id") is long topic && topic > 1)
            thread = topic.ToString(CultureInfo.InvariantCulture);
        string session = thread is null ? $"telegram:{conversation}" : $"telegram:{conversation}:{thread}";
        return new(Name, $"update:{id}", sender, session, new(conversation, thread), text, group);
    }

    private static string? ExtractText(JsonElement message, long botId, string username, bool mentionRequired)
    {
        string? raw = message.Text("text");
        var entities = message.Field(raw is null ? "caption_entities" : "entities");
        raw ??= message.Text("caption");
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string text = raw;
        bool mentioned = false;
        if (entities.ValueKind == JsonValueKind.Array)
        {
            // Telegram offsets are UTF-16 indices. Work backwards to keep earlier offsets valid.
            foreach (var entity in entities.EnumerateArray().Reverse())
            {
                if (entity.Number("offset") is not long offset || entity.Number("length") is not long length ||
                    offset < 0 || offset >= text.Length || length <= 0 || length > text.Length - offset)
                    continue;
                string token = text.Substring((int)offset, (int)length);
                string? type = entity.Text("type");
                if (type == "mention" && token.Equals("@" + username, StringComparison.OrdinalIgnoreCase))
                {
                    mentioned = true;
                    text = text.Remove((int)offset, (int)length);
                }
                else if (type == "text_mention" && entity.Field("user").Number("id") == botId)
                {
                    mentioned = true;
                }
                else if (type == "bot_command")
                {
                    int at = token.IndexOf('@');
                    if (at >= 0)
                    {
                        if (!token[(at + 1)..].Equals(username, StringComparison.OrdinalIgnoreCase))
                            return null;
                        text = text.Remove((int)offset + at, (int)length - at);
                    }
                    mentioned = true;
                }
            }
        }
        return mentionRequired && !mentioned ? null : text.Trim();
    }

    public async Task<IReadOnlyList<string>> SendAsync(
        ChannelTarget target, string text, CancellationToken cancellationToken = default)
    {
        _access.Authorize(target);
        if (!long.TryParse(target.ConversationId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                out long chat) || chat == 0)
            throw new ArgumentException("Expected a numeric Telegram chat ID.", nameof(target));
        long? topic = null;
        if (target.ThreadId is { } thread)
        {
            if (!long.TryParse(thread, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id < 1)
                throw new ArgumentException("Expected a positive Telegram topic ID.", nameof(target));
            if (id > 1)
                topic = id;
        }

        var receipts = new List<string>();
        foreach (string part in ChannelTransport.Chunks(text, 4000))
        {
            var request = new { chat_id = chat, message_thread_id = topic, text = part };
            var response = await _transport.PostAsync(_endpoint + "sendMessage", null, request, cancellationToken);
            long messageId = response.Field("result").Number("message_id")
                ?? throw new InvalidDataException("Telegram did not return a delivery receipt.");
            receipts.Add(messageId.ToString(CultureInfo.InvariantCulture));
        }
        return receipts;
    }

    public void Dispose() => _transport.Dispose();
}
