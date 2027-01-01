using System.Net;
using System.Text.Json.Serialization;

namespace QwenPaw.HubClient;

internal sealed record HubIdentity(string UserId, string Username, bool IsAdmin, DateTimeOffset ExpiresAt);

internal sealed class HubClientException(string message) : Exception(message);

/// <summary>One fixed Hub and one successful login per window. No persisted credentials.</summary>
internal sealed partial class HubConnection : IDisposable
{
    private sealed record User(string UserId, string Username,
        [property: JsonRequired] bool IsAdmin, [property: JsonRequired] bool Disabled);

    private sealed class Grant
    {
        public required string Token { get; init; }
        public required string Scope { get; init; }
        public required User User { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }

    private sealed class Session(HubIdentity identity, string bearer)
    {
        internal HubIdentity Identity { get; } = identity;
        internal string Bearer { get; } = bearer;
    }

    private readonly object _gate = new();
    private readonly CancellationTokenSource _ended = new();
    private readonly CancellationToken _lifetime;
    private readonly HttpClient _client;
    private readonly Uri _origin;
    private Session? _session;
    private bool _authorizing;
    private bool _closed;

    internal HubConnection(string endpoint, HttpMessageHandler? handler = null)
    {
        _origin = Origin(endpoint);
        _lifetime = _ended.Token;
        _client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            DefaultProxyCredentials = null,
            Credentials = null,
            PreAuthenticate = false,
            ActivityHeadersPropagator = null,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            MaxResponseHeadersLength = 32
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal event Action? Expired;

    internal CancellationToken Lifetime => _lifetime;

    internal HubIdentity Identity => Current().Identity;

    internal Task LoginAsync(string username, string password, CancellationToken ct) =>
        AuthorizeAsync(username, password, null, ct);

    internal Task RegisterAsync(string username, string password, string inviteCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(inviteCode))
            throw new HubClientException("Enter an invitation code.");
        return AuthorizeAsync(username, password, inviteCode, ct);
    }

    private async Task AuthorizeAsync(string username, string password, string? inviteCode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_session != null || _closed || _authorizing)
                throw new HubClientException("Use a new connection to sign in again.");
            _authorizing = true;
        }
        try
        {
            if (inviteCode != null)
            {
                var user = await SendAsync(HttpMethod.Post, "/api/auth/register",
                    new { username, password, inviteCode }, null, ct, ReadJsonAsync<User>).ConfigureAwait(false);
                ValidateUser(user, username);
                return;
            }

            var grant = await SendAsync(HttpMethod.Post, "/api/auth/login",
                new { username, password, scope = "all" }, null, ct, ReadJsonAsync<Grant>).ConfigureAwait(false);
            ValidateUser(grant.User, username);
            if (grant.Token is not { Length: 64 } || !grant.Token.All(char.IsAsciiHexDigit) ||
                grant.Scope != "all" || grant.ExpiresAt <= DateTimeOffset.UtcNow)
                throw InvalidReply();
            var identity = new HubIdentity(grant.User.UserId, grant.User.Username, grant.User.IsAdmin, grant.ExpiresAt);
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                if (_closed) throw SignedOut();
                _session = new(identity, grant.Token);
            }
        }
        finally
        {
            lock (_gate) _authorizing = false;
        }
    }

    private static void ValidateUser(User? user, string username)
    {
        if (user == null || user.Disabled || user.UserId is not { Length: 32 } || !user.UserId.All(char.IsAsciiHexDigit) ||
            user.Username is not { Length: > 0 and <= 64 } || user.Username.Any(char.IsControl) ||
            !string.Equals(user.Username, username?.Trim(), StringComparison.OrdinalIgnoreCase))
            throw InvalidReply();
    }

    private Session Current()
    {
        Session signedIn;
        lock (_gate) signedIn = _session ?? throw SignedOut();
        if (signedIn.Identity.ExpiresAt > DateTimeOffset.UtcNow)
            return signedIn;
        End(signedIn);
        throw SignedOut();
    }

    // Only the first transition to closed can revoke observers or notify the UI.
    private Session? End(Session? expired = null)
    {
        Session? previous;
        lock (_gate)
        {
            if (_closed || expired != null && !ReferenceEquals(_session, expired))
                return null;
            _closed = true;
            previous = _session;
            _session = null;
        }
        try { _ended.Cancel(); }
        catch (AggregateException) { }
        finally { _ended.Dispose(); }
        if (expired != null) Expired?.Invoke();
        return previous;
    }

    internal async Task LogoutAsync(CancellationToken ct)
    {
        if (End() is not { } previous) return;
        await SendAsync(HttpMethod.Post, "/api/auth/logout", null, previous, ct, NoContentAsync,
            logout: true).ConfigureAwait(false);
    }

    internal Task<T> GetAsync<T>(string path, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, path, null, Current(), ct, ReadJsonAsync<T>);

    internal Task<T> PostAsync<T>(string path, object? body, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, path, body, Current(), ct, ReadJsonAsync<T>);

    internal Task PostAsync(string path, object? body, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, path, body, Current(), ct, NoContentAsync);

    /// <summary>The observer owns the returned response and its body until it detaches.</summary>
    internal Task<HttpResponseMessage> StreamAsync(string path, object body, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, path, body, Current(), ct, StreamHeadersAsync, stream: true);

    public void Dispose()
    {
        End();
        _client.Dispose();
    }
}
