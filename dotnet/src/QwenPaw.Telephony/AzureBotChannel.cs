using System.Text.Json;
using Microsoft.AspNetCore.Http;
using QwenPaw.Channels;
using static QwenPaw.Telephony.AzureJson;

namespace QwenPaw.Telephony;

/// <summary>Azure Bot Connector text activities. Pass the entire received target back to SendAsync.</summary>
public sealed class AzureBotChannel : LoopbackChannel
{
    private sealed record Route(string Conversation, Uri Endpoint, string Recipient);

    private readonly TelephonyAccess _access;
    private readonly bool _requireMention;
    private readonly string _appId;
    private readonly HttpClient _http;
    private readonly AzureConnector _connector;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Route> _routes = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private CancellationTokenSource? _generation;

    public AzureBotChannel(TelephonyAccess access, int port = 3978, bool requireMention = false,
        string? tenantId = null, string appIdVariable = "AZURE_BOT_APP_ID",
        string appPasswordVariable = "AZURE_BOT_APP_PASSWORD")
        : this(access, port, requireMention, tenantId, appIdVariable, appPasswordVariable, null, TimeProvider.System)
    {
    }

    internal AzureBotChannel(TelephonyAccess access, int port, bool requireMention, string? tenantId,
        string appIdVariable, string appPasswordVariable, HttpMessageHandler? transport, TimeProvider clock)
        : base(port)
    {
        ArgumentNullException.ThrowIfNull(access);
        _access = access;
        _requireMention = requireMention;
        string tenant = ValidateTenant(tenantId);
        _appId = TelephonySecrets.Get(appIdVariable);
        string password = TelephonySecrets.Get(appPasswordVariable);
        _http = new HttpClient(transport ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ActivityHeadersPropagator = null
        }) { MaxResponseContentBufferSize = 1024 * 1024, Timeout = TimeSpan.FromSeconds(15) };
        _connector = new(_appId, password, tenant, _http, clock);
    }

    public override string Name => "azure_bot";

    public static string ValidateTenant(string? tenantId)
    {
        string tenant = string.IsNullOrEmpty(tenantId) ? "botframework.com" : tenantId;
        if (tenant.Length > 253 || tenant.Split('.').Any(part => part.Length is 0 or > 63 ||
            !char.IsAsciiLetterOrDigit(part[0]) || !char.IsAsciiLetterOrDigit(part[^1]) ||
            part.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
            throw new ArgumentException("Expected a tenant ID or domain.", nameof(tenantId));
        return tenant;
    }

    private protected override Task HandleAsync(HttpContext context, IChannelHandler handler, CancellationToken ct) =>
        ProcessAsync(context, handler, ct);

    internal async Task ProcessAsync(HttpContext context, IChannelHandler handler, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var request = context.Request;
        var response = context.Response;
        if (!string.Equals(request.Path.Value, "/api/messages", StringComparison.Ordinal))
        {
            response.StatusCode = 404;
            return;
        }
        if (!HttpMethods.IsPost(request.Method))
        {
            response.StatusCode = 405;
            return;
        }

        // Validate the caller before consuming any activity body.
        var header = request.Headers.Authorization;
        var identity = await _connector.AuthenticateAsync(header.Count == 1 ? header[0] : null, ct);
        if (identity == null)
        {
            response.StatusCode = 401;
            return;
        }
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(request.Body, Options, ct);
        }
        catch (JsonException)
        {
            response.StatusCode = 400;
            return;
        }

        using (document)
        {
            var activity = document.RootElement;
            if (activity.ValueKind != JsonValueKind.Object)
            {
                response.StatusCode = 400;
                return;
            }
            string? channel = Text(activity, "channelId");
            string? service = Text(activity, "serviceUrl");
            if (string.IsNullOrWhiteSpace(channel) || channel.Contains(':') || string.IsNullOrWhiteSpace(service) ||
                !identity.Matches(service, channel) || !Uri.TryCreate(service, UriKind.Absolute, out var url) ||
                !url.IsWellFormedOriginalString() || url.Scheme != "https" || url.IsLoopback ||
                url.Host.Length == 0 || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
            {
                response.StatusCode = 403;
                return;
            }
            switch (Text(activity, "type"))
            {
                case "message":
                    await AdmitAsync(activity, channel, url, handler, response, ct);
                    break;
                case "invoke":
                    response.ContentType = "application/json";
                    await response.WriteAsync("""{"status":200}""", ct);
                    break;
            }
        }
    }

    private async Task AdmitAsync(JsonElement activity, string channel, Uri service, IChannelHandler handler,
        HttpResponse response, CancellationToken ct)
    {
        var from = Field(activity, "from");
        if (Field(from, "aadObjectId").ValueKind is not
            (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String)) return;
        string? sender = Text(from, "aadObjectId");
        if (string.IsNullOrEmpty(sender)) sender = Text(from, "id");
        var conversation = Field(activity, "conversation");
        string? id = Text(conversation, "id");
        if (string.IsNullOrWhiteSpace(sender) || string.IsNullOrWhiteSpace(id) || id is "." or "..") return;
        string key = $"{channel}:{id}";
        if (!_access.Accepts(sender, key)) return;

        string? recipient = Text(Field(activity, "recipient"), "id");
        if (string.IsNullOrWhiteSpace(recipient)) recipient = _appId;
        var slack = Field(Field(Field(activity, "channelData"), "SlackMessage"), "event");
        bool group = Field(conversation, "isGroup").ValueKind == JsonValueKind.True ||
            Text(conversation, "conversationType") is "groupChat" or "channel" ||
            Text(slack, "channel_type") is "group" or "channel";
        string text = Text(activity, "text") ?? "";
        bool mentioned = false;
        if (Field(activity, "entities") is { ValueKind: JsonValueKind.Array } entities)
        {
            foreach (var entity in entities.EnumerateArray())
            {
                string? bot = Text(Field(entity, "mentioned"), "id");
                if (Text(entity, "type") != "mention" || bot != recipient && bot != _appId) continue;
                mentioned = true;
                if (Text(entity, "text") is { Length: > 0 } mention)
                    text = text.Replace(mention, "", StringComparison.Ordinal);
            }
        }
        if (group && _requireMention && !mentioned || string.IsNullOrWhiteSpace(text)) return;

        string eventId = Text(activity, "id") is { Length: > 0 } value ? value : Guid.NewGuid().ToString("N");
        string handle = Guid.NewGuid().ToString("N");
        var endpoint = new Uri(service.AbsoluteUri.TrimEnd('/') + "/v3/conversations/" +
            Uri.EscapeDataString(id) + "/activities");
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            _generation ??= new();
            _routes.Add(handle, new(key, endpoint, recipient));
            _order.Enqueue(handle);
            if (_order.Count > 4096) _routes.Remove(_order.Dequeue());
        }
        try
        {
            await handler.HandleAsync(new(Name, $"{key}:{eventId}", sender, $"{Name}:{key}",
                new ChannelTarget(key, handle), text.Trim(), group), ct);
        }
        catch
        {
            lock (_gate) _routes.Remove(handle);
            ct.ThrowIfCancellationRequested();
            response.StatusCode = 503;
        }
    }

    public override async Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text,
        CancellationToken cancellationToken = default)
    {
        _access.Authorize(target);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        Route route;
        CancellationTokenSource sending;
        lock (_gate)
        {
            if (_generation == null || target.ThreadId == null ||
                !_routes.TryGetValue(target.ThreadId, out var saved) || saved.Conversation != target.ConversationId)
                throw new UnauthorizedAccessException("Expected an active Azure Bot reply target.");
            route = saved;
            sending = CancellationTokenSource.CreateLinkedTokenSource(_generation.Token, cancellationToken);
        }
        using (sending)
        {
            string receipt = await _connector.ReplyAsync(route.Endpoint, route.Recipient, text, sending.Token);
            return receipt.Length == 0 ? [] : [receipt];
        }
    }

    private protected override void Stopped()
    {
        CancellationTokenSource? lifetime;
        lock (_gate)
        {
            _routes.Clear();
            _order.Clear();
            lifetime = _generation;
            _generation = null;
        }
        if (lifetime == null) return;
        try { lifetime.Cancel(); }
        finally { lifetime.Dispose(); }
    }

    protected override void DisposeResources()
    {
        try { Stopped(); }
        finally { _http.Dispose(); }
    }
}
