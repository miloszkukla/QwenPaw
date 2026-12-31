using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;

namespace QwenPaw.RemoteAccess;

internal sealed record AccountSession(string Access, string Refresh, DateTimeOffset Expires)
{
    public override string ToString() => "Platform session";
}

internal sealed record Binding(Guid LocalId, string Name, byte[] Seed, string AccountId, AccountSession? Session,
    Guid? NodeId = null, string? Credential = null, string? Nonce = null, int Generation = 0, bool Recovery = false)
{
    public override string ToString() => "Platform binding";
}

internal sealed record ConnectTicket(Uri Endpoint, string Token, string Proof, DateTimeOffset Expires)
{
    public override string ToString() => "One-time relay ticket";
}

internal sealed class RemotePlatform : IDisposable
{
    internal const string ClientId = "qwenpaw-console";
    internal const string Mobile = "/api/v1/qwenpaw-web/login-requests";
    internal const string Nodes = "/api/v1/qwenpaw-relay/nodes";
    internal const string Enrollments = "/api/v1/qwenpaw-relay/oauth-enrollments";
    internal const string Tickets = "/api/v1/qwenpaw-relay/node/connect-tickets";
    private readonly HttpClient _http;
    private readonly Uri _origin;
    private readonly TimeProvider _clock;

    private static SocketsHttpHandler Transport() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ActivityHeadersPropagator = null
    };

    internal RemotePlatform(Uri origin, TimeProvider clock, HttpMessageHandler? transport)
    {
        _origin = origin;
        _clock = clock;
        _http = new HttpClient(transport ?? Transport())
        {
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 256 * 1024
        };
    }

    internal static Uri Origin(Uri origin, string scheme)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (!origin.IsAbsoluteUri || !origin.IsWellFormedOriginalString() || origin.Scheme != scheme ||
            origin.Port == 0 || origin.Host.Length == 0 || origin.UserInfo.Length != 0 ||
            origin.AbsolutePath != "/" || origin.OriginalString.IndexOfAny(['?', '#', '@', '%']) >= 0 ||
            origin.OriginalString.TrimEnd('/').Count(c => c == '/') != 2)
            throw new ArgumentException("Expected a trusted origin without a path, user info, query or fragment.");
        return new Uri(origin.GetLeftPart(UriPartial.Authority));
    }

    internal static string Text(JsonElement item, string field, int limit = 8192)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(field, out var value) ||
            value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text ||
            text.Length > limit || text.Any(c => c <= 32 || c >= 127))
            throw Invalid();
        return text;
    }

    internal static Guid Id(JsonElement item, string field) =>
        Guid.TryParseExact(Text(item, field, 36), "D", out var id) && id != Guid.Empty ? id : throw Invalid();

    internal static int Positive(JsonElement item, string field)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(field, out var value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int n) || n <= 0) throw Invalid();
        return n;
    }

    internal static JsonElement Object(JsonElement item, string field) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.Object ? value : throw Invalid();

    internal static InvalidDataException Invalid() => new("Unexpected Platform response.");

    internal async Task<(string Account, AccountSession Session)> ExchangeAsync(string code, string verifier,
        string redirect, CancellationToken ct)
    {
        var result = await RequestAsync(HttpMethod.Post, "/api/cli/v1/oauth/token",
            new { grant_type = "authorization_code", client_id = ClientId, code, redirect_uri = redirect,
                code_verifier = verifier }, ct);
        return (Text(Object(result, "user"), "id", 256), Session(result));
    }

    private AccountSession Session(JsonElement result) =>
        new(Text(result, "access_token"), Text(result, "refresh_token"),
            _clock.GetUtcNow().AddSeconds(Positive(result, "expires_in")));

    internal async Task<AccountSession> RefreshAsync(string account, AccountSession session, CancellationToken ct)
    {
        var result = await RequestAsync(HttpMethod.Post, "/api/cli/v1/oauth/refresh",
            new { refresh_token = session.Refresh }, ct);
        if (result.ValueKind != JsonValueKind.Object) throw Invalid();
        if (result.TryGetProperty("user", out var user) && Text(user, "id", 256) != account) throw Invalid();
        return Session(result);
    }

    internal async Task<JsonElement> AccountAsync(HttpMethod method, string path, string access, object? body,
        CancellationToken ct)
    {
        var result = await RequestAsync(method, path, body, ct, "Bearer", access);
        if (result.ValueKind == JsonValueKind.Undefined || !result.TryGetProperty("data", out var data))
            return default;
        return data;
    }

    internal async Task<JsonElement> ProofPostAsync(string path, string scheme, byte[] seed, string credential,
        string nonce, object body, CancellationToken ct)
    {
        string proof = PlatformProof.Create(seed, "POST", new Uri(_origin, path), credential, nonce, _clock.GetUtcNow());
        return Object(await RequestAsync(HttpMethod.Post, path, body, ct, scheme, credential, proof), "data");
    }

    internal async Task<bool> LogoutAsync(AccountSession session, CancellationToken ct)
    {
        bool confirmed = true;
        try
        {
            await RequestAsync(HttpMethod.Post, "/api/cli/v1/oauth/revoke",
                new { token = session.Refresh, token_type_hint = "refresh_token" }, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException) { confirmed = false; }
        try { await AccountAsync(HttpMethod.Post, "/api/v1/auth/logout", session.Access, new { }, ct); }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException) { confirmed = false; }
        return confirmed;
    }

    private async Task<JsonElement> RequestAsync(HttpMethod method, string path, object? body,
        CancellationToken ct, string? scheme = null, string? token = null, string? proof = null)
    {
        ct.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(method, new Uri(_origin, path));
        if (body != null) request.Content = JsonContent.Create(body);
        if (scheme != null) request.Headers.Authorization = new AuthenticationHeaderValue(scheme, token);
        if (proof != null) request.Headers.Add("DPoP", proof);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("Platform request rejected.", null, response.StatusCode);
            if (response.StatusCode == HttpStatusCode.NoContent) return default;
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 16
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw Invalid();
            return doc.RootElement.Clone();
        }
        catch (JsonException) { throw Invalid(); }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            throw new HttpRequestException("Platform communication failed.", null, (ex as HttpRequestException)?.StatusCode);
        }
    }

    private static readonly HttpMessageInvoker Handshake = new(Transport());

    internal static async Task<WebSocket> ConnectAsync(ConnectTicket ticket, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader("Authorization", "RelayTicket " + ticket.Token);
            socket.Options.SetRequestHeader("DPoP", ticket.Proof);
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
            await socket.ConnectAsync(ticket.Endpoint, Handshake, ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            ct.ThrowIfCancellationRequested();
            throw new WebSocketException("Relay handshake failed.");
        }
    }

    public void Dispose() => _http.Dispose();
}
