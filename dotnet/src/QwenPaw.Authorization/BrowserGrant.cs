namespace QwenPaw.Authorization;

public sealed partial class OAuthClient
{
    private async Task<OAuthGrant> BrowserAsync(OAuthContext context, OAuthServer server, long revision,
        Func<Uri, CancellationToken, Task> openBrowser, CancellationToken token)
    {
        if (!server.SupportsS256 || server.AuthorizationEndpoint == null)
            throw new OAuthException(OAuthFailure.Unsupported);
        string state = OAuthContext.RandomValue();
        string verifier = OAuthContext.RandomValue();
        using var callback = new LoopbackCallback(context, server, state);
        string clientId = await new Discovery(_http).RegisterAsync(context, server, callback.Address, token)
            .ConfigureAwait(false);
        var query = new Dictionary<string, string>
        {
            ["code_challenge"] = OAuthContext.Challenge(verifier),
            ["code_challenge_method"] = "S256"
        };
        if (context.IsRouter)
            query["callback_url"] = callback.Address.AbsoluteUri;
        else
        {
            query["response_type"] = "code";
            query["redirect_uri"] = callback.Address.AbsoluteUri;
            query["client_id"] = clientId;
            query["state"] = state;
            IncludeScope(context, query);
        }
        var authorization = OAuthContext.Query(server.AuthorizationEndpoint, query);
        await EnsureCurrentAsync(context, revision, token).ConfigureAwait(false);
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(token);
        var received = callback.WaitAsync(pending.Token);
        try
        {
            await openBrowser(authorization, token).WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            await pending.CancelAsync().ConfigureAwait(false);
            try { await received.ConfigureAwait(false); }
            catch (Exception) { }
            throw;
        }
        string code = await received.ConfigureAwait(false);
        await EnsureCurrentAsync(context, revision, token).ConfigureAwait(false);
        if (context.IsRouter)
        {
            var key = await _http.PostJsonAsync(server.TokenEndpoint,
                new { code, code_verifier = verifier, code_challenge_method = "S256" }, token).ConfigureAwait(false);
            if (!key.Success)
                throw Failure(key);
            return new(context.Binding, server.Issuer, server.TokenEndpoint, "", "", null,
                OAuthContext.Secret(key.Data.Text("key"), bearer: true));
        }

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code,
            ["client_id"] = clientId, ["redirect_uri"] = callback.Address.AbsoluteUri, ["code_verifier"] = verifier
        };
        if (context.IncludeResource)
            form["resource"] = context.Key.Resource.AbsoluteUri;
        var reply = await _http.PostAsync(server.TokenEndpoint, form, token).ConfigureAwait(false);
        return ReadGrant(context, server.Issuer, server.TokenEndpoint, clientId, reply);
    }

    private static void IncludeScope(OAuthContext context, Dictionary<string, string> form)
    {
        if (context.Scope.Length != 0)
            form["scope"] = context.Scope;
        if (context.IncludeResource)
            form["resource"] = context.Key.Resource.AbsoluteUri;
    }

    private async Task<OAuthGrant> RefreshAsync(OAuthContext context, OAuthGrant old, long revision, CancellationToken token)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = old.RefreshToken!, ["client_id"] = old.ClientId
        };
        if (context.IncludeResource)
            form["resource"] = context.Key.Resource.AbsoluteUri;
        var response = await _http.PostAsync(old.TokenEndpoint, form, token).ConfigureAwait(false);
        if (response.Error == "invalid_grant")
        {
            await WriteAsync(context.Key, revision, null, token).ConfigureAwait(false);
            throw new OAuthException(OAuthFailure.SignInRequired);
        }
        var grant = ReadGrant(context, old.Issuer, old.TokenEndpoint, old.ClientId, response, old);
        context.CheckGrant(grant);
        await WriteAsync(context.Key, revision, grant, token).ConfigureAwait(false);
        return grant;
    }

    private OAuthGrant ReadGrant(OAuthContext context, Uri issuer, Uri endpoint, string clientId, OAuthReply response,
        OAuthGrant? old = null)
    {
        if (!response.Success)
            throw Failure(response);
        var data = response.Data;
        if (data.Text("token_type") is { } type && !type.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            throw new OAuthException(OAuthFailure.Unsupported);
        string scope = OAuthContext.NormalizeScope(data.Text("scope") ?? old?.Scope ?? context.Scope);
        var granted = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (context.Scope.Length != 0 && scope != context.Scope ||
            old != null && granted.Except(old.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Any())
            throw new OAuthException(OAuthFailure.Denied);
        return new(context.Binding, issuer, endpoint, clientId, scope,
            _clock.GetUtcNow().AddSeconds(data.Positive("expires_in", 3600)),
            OAuthContext.Secret(data.Text("access_token"), bearer: true),
            data.Text("refresh_token") is { } refresh ? OAuthContext.Secret(refresh) : old?.RefreshToken);
    }

    private static OAuthException Failure(OAuthReply response) => new(response.Error switch
    {
        "access_denied" or "authorization_declined" or "insufficient_scope" => OAuthFailure.Denied,
        "expired_token" => OAuthFailure.Expired,
        "invalid_grant" => OAuthFailure.SignInRequired,
        "invalid_client" or "invalid_scope" => OAuthFailure.Configuration,
        "unsupported_grant_type" => OAuthFailure.Unsupported,
        _ => OAuthFailure.Protocol
    });
}
