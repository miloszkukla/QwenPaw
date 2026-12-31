namespace QwenPaw.Authorization;

public sealed partial class OAuthClient
{
    private async Task<OAuthGrant> DeviceAsync(OAuthContext context, OAuthServer server, long revision,
        Func<DevicePrompt, CancellationToken, Task> present, CancellationToken token)
    {
        if (server.DeviceAuthorizationEndpoint == null || context.Options.DevicePkce && !server.SupportsS256)
            throw new OAuthException(OAuthFailure.Unsupported);
        string clientId = context.Options.ClientId!;
        var start = new Dictionary<string, string> { ["client_id"] = clientId };
        IncludeScope(context, start);
        string? verifier = null;
        if (context.Options.DevicePkce)
        {
            verifier = OAuthContext.RandomValue();
            start["code_challenge"] = OAuthContext.Challenge(verifier);
            start["code_challenge_method"] = "S256";
        }

        var first = await _http.PostAsync(server.DeviceAuthorizationEndpoint, start, token).ConfigureAwait(false);
        if (!first.Success)
            throw Failure(first);
        string deviceCode = OAuthContext.Secret(first.Data.Text("device_code"));
        string userCode = first.Data.Required("user_code");
        if (string.IsNullOrWhiteSpace(userCode) || userCode.Length > 256 || userCode.Any(c => c is < ' ' or > '~') || userCode == deviceCode)
            throw new OAuthException(OAuthFailure.Protocol);
        var verification = OAuthContext.Endpoint(first.Data.Required("verification_uri"), query: true);
        OAuthContext.RequireOrigin(verification, server.VerificationOrigin ?? server.Issuer, query: true);
        Uri? complete = null;
        if (first.Data.Text("verification_uri_complete") is { } value)
        {
            complete = OAuthContext.Endpoint(value, query: true);
            OAuthContext.RequireOrigin(complete, verification, query: true);
        }
        if (Uri.UnescapeDataString(verification.AbsoluteUri).Contains(deviceCode, StringComparison.Ordinal) ||
            complete != null && Uri.UnescapeDataString(complete.AbsoluteUri).Contains(deviceCode, StringComparison.Ordinal))
            throw new OAuthException(OAuthFailure.Protocol);
        int lifetimeSeconds = Math.Min(context.Options.TimeoutSeconds, first.Data.Positive("expires_in"));
        var expires = _clock.GetUtcNow().AddSeconds(lifetimeSeconds);
        int interval = Math.Min(lifetimeSeconds, first.Data.Positive("interval", 5));
        await EnsureCurrentAsync(context, revision, token).ConfigureAwait(false);
        using var device = CancellationTokenSource.CreateLinkedTokenSource(token);
        device.CancelAfter(TimeSpan.FromSeconds(lifetimeSeconds));
        await present(new(verification, userCode, complete, expires), device.Token)
            .WaitAsync(device.Token).ConfigureAwait(false);

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            ["device_code"] = deviceCode, ["client_id"] = clientId
        };
        if (context.IncludeResource)
            form["resource"] = context.Key.Resource.AbsoluteUri;
        if (verifier != null)
            form["code_verifier"] = verifier;
        while (true)
        {
            var wait = TimeSpan.FromSeconds(interval);
            if (_clock.GetUtcNow() + wait >= expires)
                throw new OAuthException(OAuthFailure.Expired);
            await _delay(wait, device.Token).ConfigureAwait(false);
            device.Token.ThrowIfCancellationRequested();
            if (_clock.GetUtcNow() >= expires)
                throw new OAuthException(OAuthFailure.Expired);
            await EnsureCurrentAsync(context, revision, device.Token).ConfigureAwait(false);
            OAuthReply response;
            try
            {
                response = await _http.PostAsync(server.TokenEndpoint, form, device.Token).ConfigureAwait(false);
            }
            catch (OAuthException ex) when (ex.Failure == OAuthFailure.Transport)
            {
                interval *= 2;
                continue;
            }

            if (response.Success)
                return ReadGrant(context, server.Issuer, server.TokenEndpoint, clientId, response);
            if (response.Error == "slow_down")
                interval += 5;
            else if (response.Error != "authorization_pending")
                throw Failure(response);
        }
    }
}
