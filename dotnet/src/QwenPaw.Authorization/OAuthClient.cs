using System.Net.Http.Headers;

namespace QwenPaw.Authorization;

/// <summary>Interactive public-client OAuth. The host chooses the account, storage and browser surface.</summary>
public sealed partial class OAuthClient
{
    private readonly IOAuthTokenStore _store;
    private readonly OAuthTransport _http;
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly SemaphoreSlim[] _refresh = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public OAuthClient(IOAuthTokenStore store) : this(store, OAuthTransport.Shared, TimeProvider.System, Task.Delay) { }

    internal OAuthClient(IOAuthTokenStore store, OAuthTransport http, TimeProvider clock,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _http = http;
        _clock = clock;
        _delay = delay;
    }

    public Task<OAuthStatus> SignInAsync(OAuthOptions options, Func<Uri, CancellationToken, Task> openBrowser,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(openBrowser);
        return SignInCoreAsync(new(options), (context, server, revision, token) =>
            BrowserAsync(context, server, revision, openBrowser, token), cancellationToken);
    }

    public Task<OAuthStatus> SignInDeviceAsync(OAuthOptions options, Func<DevicePrompt, CancellationToken, Task> present,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(present);
        var context = new OAuthContext(options);
        if (context.Key.Purpose != OAuthPurpose.Provider)
            throw new OAuthException(OAuthFailure.Unsupported);
        return SignInCoreAsync(context, (ctx, server, revision, token) =>
            DeviceAsync(ctx, server, revision, present, token), cancellationToken);
    }

    private async Task<OAuthStatus> SignInCoreAsync(OAuthContext context,
        Func<OAuthContext, OAuthServer, long, CancellationToken, Task<OAuthGrant>> authorize, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(context.Options.TimeoutSeconds));
        try
        {
            var snapshot = await ReadAsync(context.Key, lifetime.Token).ConfigureAwait(false);
            var server = await new Discovery(_http).ResolveAsync(context, lifetime.Token).ConfigureAwait(false);
            var grant = await authorize(context, server, snapshot.Revision, lifetime.Token).ConfigureAwait(false);
            context.CheckGrant(grant);
            await WriteAsync(context.Key, snapshot.Revision, grant, lifetime.Token).ConfigureAwait(false);
            return Status(grant);
        }
        catch (OAuthException) { throw; }
        catch (Exception ex)
        {
            token.ThrowIfCancellationRequested();
            throw new OAuthException(lifetime.IsCancellationRequested || ex is OperationCanceledException
                ? OAuthFailure.Expired : OAuthFailure.Protocol);
        }
    }

    public async Task<OAuthStatus> StatusAsync(OAuthOptions options, CancellationToken cancellationToken = default)
    {
        var context = new OAuthContext(options);
        var snapshot = await ReadAsync(context.Key, cancellationToken).ConfigureAwait(false);
        if (snapshot.Grant is not { } grant || grant.BindingId != context.Binding)
            return new(false, null, false, null);
        context.CheckGrant(grant);
        return Status(grant);
    }

    private OAuthStatus Status(OAuthGrant grant) => new(grant.ExpiresAt == null || grant.ExpiresAt > _clock.GetUtcNow(),
        grant.ExpiresAt, grant.RefreshToken != null, grant.Scope);

    /// <summary>Remove this local grant. The issuer may separately offer revocation in its account settings.</summary>
    public async Task SignOutAsync(OAuthOptions options, CancellationToken cancellationToken = default)
    {
        var context = new OAuthContext(options);
        var snapshot = await ReadAsync(context.Key, cancellationToken).ConfigureAwait(false);
        await WriteAsync(context.Key, snapshot.Revision, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolve a scoped bearer for a trusted host integration. Never place the result in chat or logs.</summary>
    public async Task<string> ResolveBearerAsync(OAuthOptions options, Uri destination,
        CancellationToken cancellationToken = default)
    {
        var context = new OAuthContext(options);
        context.CheckDestination(destination);
        var gate = _refresh[(uint)StringComparer.Ordinal.GetHashCode(context.Key.StableId) % _refresh.Length];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = await ReadAsync(context.Key, cancellationToken).ConfigureAwait(false);
            var grant = snapshot.Grant ?? throw new OAuthException(OAuthFailure.SignInRequired);
            context.CheckGrant(grant);
            if (grant.RefreshToken != null && grant.ExpiresAt <= _clock.GetUtcNow().AddSeconds(30))
                grant = await RefreshAsync(context, grant, snapshot.Revision, cancellationToken).ConfigureAwait(false);
            if (grant.ExpiresAt <= _clock.GetUtcNow())
                throw new OAuthException(OAuthFailure.SignInRequired);
            cancellationToken.ThrowIfCancellationRequested();
            return grant.AccessToken;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Creates a dedicated non-redirecting HTTP handler which resolves the credential on each request.</summary>
    public HttpMessageHandler CreateHandler(OAuthOptions options) =>
        new BearerHandler(this, new OAuthContext(options).Options, OAuthTransport.NewHandler());

    internal sealed class BearerHandler(OAuthClient owner, OAuthOptions options, HttpMessageHandler inner)
        : DelegatingHandler(inner)
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Use asynchronous HTTP requests for scoped OAuth.");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri == null || request.Headers.Host != null ||
                new[] { "Authorization", "Proxy-Authorization", "Cookie", "X-Api-Key", "X-Goog-Api-Key", "Api-Key" }
                    .Any(request.Headers.Contains))
                throw new OAuthException(OAuthFailure.UnsafeEndpoint);
            var secret = await owner.ResolveBearerAsync(options, request.RequestUri, cancellationToken).ConfigureAwait(false);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            try
            {
                var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    response.Dispose();
                    throw new OAuthException(OAuthFailure.UnsafeEndpoint);
                }
                return response;
            }
            finally
            {
                request.Headers.Authorization = null;
            }
        }
    }

    private async Task<TokenSnapshot> ReadAsync(OAuthKey key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return await _store.ReadAsync(key, token).ConfigureAwait(false); }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            throw new OAuthException(OAuthFailure.Storage);
        }
    }

    private async Task WriteAsync(OAuthKey key, long revision, OAuthGrant? grant, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool changed;
        try { changed = await _store.TryWriteAsync(key, revision, grant, token).ConfigureAwait(false); }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            throw new OAuthException(OAuthFailure.Storage);
        }
        if (!changed)
            throw new OAuthException(OAuthFailure.Changed);
    }

    private async Task EnsureCurrentAsync(OAuthContext context, long revision, CancellationToken token)
    {
        if ((await ReadAsync(context.Key, token).ConfigureAwait(false)).Revision != revision)
            throw new OAuthException(OAuthFailure.Changed);
    }
}
