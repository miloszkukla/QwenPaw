using System.Text.Json;

namespace QwenPaw.Channels;

/// <summary>Matrix Client-Server v3 text adapter for joined, unencrypted rooms.</summary>
public sealed class MatrixChannel : ITextChannel
{
    private readonly ChannelAccess _access;
    private readonly ChannelTransport _transport;
    private readonly Uri _endpoint;
    private readonly string _userId;
    private readonly string _token;
    private readonly bool _requireMention;
    private volatile string? _nextBatch;

    public MatrixChannel(ChannelAccess access, Uri homeserver, string userId, bool requireMention = true,
        string accessTokenVariable = "MATRIX_ACCESS_TOKEN", string? since = null)
        : this(access, homeserver, userId, requireMention, accessTokenVariable, since, null) { }

    internal MatrixChannel(ChannelAccess access, Uri homeserver, string userId, bool requireMention,
        string accessTokenVariable, string? since, HttpMessageHandler? http)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        if (!userId.StartsWith('@') || userId.IndexOf(':') < 2 || userId.EndsWith(':'))
            throw new ArgumentException("Expected a complete Matrix bot user ID.", nameof(userId));
        if (since != null)
            ArgumentException.ThrowIfNullOrWhiteSpace(since);
        _endpoint = new Uri(ChannelTransport.ValidateBaseUri(homeserver), "_matrix/client/v3/");
        _token = ChannelTransport.Credential(accessTokenVariable);
        _userId = userId;
        _access = access;
        _requireMention = requireMention;
        _nextBatch = since;
        _transport = new ChannelTransport(http);
    }

    public string Name => "matrix";

    /// <summary>Persist this cursor for this homeserver, account and device after successful batches.</summary>
    public string? NextBatch => _nextBatch;

    public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) =>
        _transport.RunAsync(handler, cancellationToken, ReceiveAsync);

    private Task<JsonElement> GetAsync(string path, CancellationToken cancellationToken) =>
        _transport.RequestAsync(HttpMethod.Get, new Uri(_endpoint, path), "Bearer", _token, null, cancellationToken);

    private async Task VerifyIdentityAsync(CancellationToken cancellationToken)
    {
        var me = await GetAsync("account/whoami", cancellationToken);
        if (me.Text("user_id") != _userId)
            throw new UnauthorizedAccessException("The Matrix token does not match the configured bot.");
    }

    private async Task ReceiveAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        await VerifyIdentityAsync(cancellationToken);
        bool first = true;
        while (true)
        {
            string? since = _nextBatch;
            string query = first ? "sync?timeout=0&full_state=true" : "sync?timeout=30000";
            if (since != null)
                query += "&since=" + Uri.EscapeDataString(since);

            var batch = await GetAsync(query, cancellationToken);
            string? next = batch.Text("next_batch");
            if (string.IsNullOrWhiteSpace(next))
                throw new InvalidDataException("Missing Matrix sync cursor.");

            // On a fresh connection the first batch is historical catch-up.
            // A saved cursor resumes delivery of events received while offline.
            var joined = batch.Field("rooms").Field("join");
            if (since != null && joined.ValueKind != JsonValueKind.Undefined)
            {
                foreach (var room in joined.EnumerateObject())
                    await ReceiveRoomAsync(room.Name, room.Value, handler, cancellationToken);
            }
            _nextBatch = next;
            first = false;
        }
    }

    private async Task ReceiveRoomAsync(string roomId, JsonElement room, IChannelHandler handler,
        CancellationToken cancellationToken)
    {
        var events = room.Field("timeline").Field("events");
        if (events.ValueKind == JsonValueKind.Undefined || !roomId.StartsWith('!'))
            return;
        JsonElement joined = default;
        foreach (var item in events.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = item.Field("content");
            if (item.Text("type") != "m.room.message" || content.Text("msgtype") != "m.text" ||
                item.Text("sender") is not string sender || sender == _userId || !_access.Accepts(sender, roomId) ||
                item.Text("event_id") is not string eventId || string.IsNullOrWhiteSpace(eventId) ||
                content.Text("body") is not string body || string.IsNullOrWhiteSpace(body))
                continue;

            if (joined.ValueKind == JsonValueKind.Undefined)
            {
                var members = await GetAsync($"rooms/{Uri.EscapeDataString(roomId)}/joined_members", cancellationToken);
                joined = members.Field("joined");
                if (joined.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Missing Matrix room membership.");
            }
            bool group = joined.EnumerateObject().Count() != 2 || !joined.TryGetProperty(_userId, out _)
                || !joined.TryGetProperty(sender, out _);
            string text = body.Trim();
            bool prefix = text.StartsWith(_userId, StringComparison.Ordinal)
                && (text.Length == _userId.Length || text[_userId.Length] is ':' or ',' || char.IsWhiteSpace(text[_userId.Length]));
            var mentions = content.Field("m.mentions");
            var users = mentions.Field("user_ids");
            if (group && _requireMention && !prefix && mentions.Field("room").ValueKind != JsonValueKind.True &&
                !(users.ValueKind == JsonValueKind.Array && users.EnumerateArray().Any(id =>
                    id.ValueKind == JsonValueKind.String && id.GetString() == _userId)))
                continue;

            if (prefix)
                text = text[_userId.Length..].TrimStart(':', ',').Trim();
            if (text is "" or "NO_REPLY")
                continue;
            if (text == "/reset" || text.StartsWith("/reset ", StringComparison.Ordinal))
                text = "/clear" + text[6..];

            await handler.HandleAsync(new IncomingMessage(Name, eventId, sender, $"matrix:{roomId}",
                new ChannelTarget(roomId), text, group), cancellationToken);
        }
    }

    public async Task<IReadOnlyList<string>> SendAsync(
        ChannelTarget target, string text, CancellationToken cancellationToken = default)
    {
        _access.Authorize(target);
        if (!target.ConversationId.StartsWith('!') || target.ThreadId != null)
            throw new ArgumentException("Expected a Matrix room ID without a thread.", nameof(target));
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        cancellationToken.ThrowIfCancellationRequested();
        if (text.Trim() == "NO_REPLY")
            return [];

        await VerifyIdentityAsync(cancellationToken);
        string room = "rooms/" + Uri.EscapeDataString(target.ConversationId);
        var receipts = new List<string>();
        foreach (string part in ChannelTransport.Chunks(text, 8000))
        {
            // Room encryption can be enabled between sends. Never cache a negative result
            // or treat a failed or incomplete state lookup as permission to send plaintext.
            var state = await GetAsync(room + "/state", cancellationToken);
            bool created = false;
            if (state.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Invalid Matrix room state.");
            foreach (var item in state.EnumerateArray())
            {
                string type = item.Text("type") ?? throw new InvalidDataException("Invalid Matrix state event.");
                if (type == "m.room.encryption")
                    throw new NotSupportedException("Plaintext delivery to an encrypted Matrix room is disabled.");
                if (type == "m.room.create")
                    created = true;
            }
            if (!created)
                throw new InvalidDataException("Incomplete Matrix room state.");

            var uri = new Uri(_endpoint, $"{room}/send/m.room.message/{Guid.NewGuid():N}");
            var result = await _transport.RequestAsync(HttpMethod.Put, uri, "Bearer", _token,
                new { msgtype = "m.text", body = part }, cancellationToken);
            string? id = result.Text("event_id");
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidDataException("Matrix did not return a delivery receipt.");
            receipts.Add(id);
        }
        return receipts;
    }

    public void Dispose() => _transport.Dispose();
}
