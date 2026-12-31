using System.Text.Json;

namespace QwenPaw.Authorization;

internal sealed class Discovery(OAuthTransport http)
{
    internal async Task<OAuthServer> ResolveAsync(OAuthContext context, CancellationToken token)
    {
        if (context.Configured is { } configured)
            return configured;
        var issuer = context.IsMcp
            ? await ResourceIssuerAsync(context, token).ConfigureAwait(false)
            : context.Options.TrustedIssuer ?? throw new OAuthException(OAuthFailure.Configuration);
        context.ValidateIssuer(issuer);

        var root = issuer.GetLeftPart(UriPartial.Authority);
        string suffix = issuer.AbsolutePath.TrimEnd('/');
        string[] paths =
        [
            root + "/.well-known/oauth-authorization-server" + suffix,
            root + "/.well-known/openid-configuration" + suffix,
            root + suffix + "/.well-known/openid-configuration"
        ];
        foreach (var address in paths.Distinct())
        {
            if (await http.MetadataAsync(new Uri(address), token).ConfigureAwait(false) is not { } metadata)
                continue;
            var actual = OAuthContext.Endpoint(metadata.Required("issuer"));
            if (actual.AbsoluteUri != issuer.AbsoluteUri)
                throw new OAuthException(OAuthFailure.Discovery);
            var authMethods = metadata.Strings("token_endpoint_auth_methods_supported");
            if (authMethods.Length > 0 && !authMethods.Contains("none"))
                throw new OAuthException(OAuthFailure.Unsupported);

            Uri? Optional(string name) => metadata.Text(name) is { } value ? OAuthContext.Endpoint(value) : null;
            var server = new OAuthServer(issuer, OAuthContext.Endpoint(metadata.Required("token_endpoint")),
                Optional("authorization_endpoint"), Optional("device_authorization_endpoint"),
                Optional("registration_endpoint"), metadata.Strings("code_challenge_methods_supported").Contains("S256"),
                metadata.TryGetProperty("authorization_response_iss_parameter_supported", out var responseIssuer) &&
                    responseIssuer.ValueKind == JsonValueKind.True);
            context.Validate(server);
            return server;
        }
        throw new OAuthException(OAuthFailure.Discovery);
    }

    private async Task<Uri> ResourceIssuerAsync(OAuthContext context, CancellationToken token)
    {
        var resource = context.Key.Resource;
        var challenge = await http.ChallengeAsync(resource, token).ConfigureAwait(false);
        var urls = new List<Uri>();
        if (challenge != null)
        {
            OAuthContext.RequireOrigin(challenge, resource);
            urls.Add(challenge);
        }

        string root = resource.GetLeftPart(UriPartial.Authority) + "/.well-known/oauth-protected-resource";
        urls.Add(new(root + resource.AbsolutePath.TrimEnd('/')));
        urls.Add(new(root));
        foreach (var url in urls.Distinct())
        {
            if (await http.MetadataAsync(url, token).ConfigureAwait(false) is not { } metadata)
                continue;
            if (OAuthContext.Endpoint(metadata.Required("resource")).AbsoluteUri != resource.AbsoluteUri)
                throw new OAuthException(OAuthFailure.Discovery);
            var issuers = metadata.Strings("authorization_servers");
            if (issuers.Length == 0)
                throw new OAuthException(OAuthFailure.Discovery);
            foreach (var value in issuers)
            {
                var issuer = OAuthContext.Endpoint(value);
                if (context.Options.TrustedIssuer is { } pinned ? pinned.AbsoluteUri == issuer.AbsoluteUri :
                    OAuthContext.SameOrigin(issuer, resource))
                    return issuer;
            }
            throw new OAuthException(OAuthFailure.UnsafeEndpoint);
        }
        throw new OAuthException(OAuthFailure.Discovery);
    }

    internal async Task<string> RegisterAsync(OAuthContext context, OAuthServer server, Uri callback, CancellationToken token)
    {
        if (context.Options.ClientId != null)
            return context.Options.ClientId;
        if (context.IsRouter)
            return "";
        if (!context.IsMcp || !context.Options.AllowDynamicRegistration || server.RegistrationEndpoint == null)
            throw new OAuthException(OAuthFailure.Configuration);
        var response = await http.PostJsonAsync(server.RegistrationEndpoint, new
        {
            client_name = "QwenPaw MCP Client",
            redirect_uris = new[] { callback.AbsoluteUri },
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "none"
        }, token).ConfigureAwait(false);
        if (!response.Success || response.Data.Text("token_endpoint_auth_method") is not (null or "none") ||
            response.Data.Text("client_secret") != null || response.Data.Text("client_id") is not { Length: > 0 and <= 2048 } clientId ||
            clientId.Any(char.IsControl) || clientId.Trim().Length != clientId.Length)
            throw new OAuthException(OAuthFailure.Registration);
        if (response.Data.TryGetProperty("redirect_uris", out _) &&
            !response.Data.Strings("redirect_uris").SequenceEqual([callback.AbsoluteUri]))
            throw new OAuthException(OAuthFailure.Registration);
        return clientId;
    }
}
