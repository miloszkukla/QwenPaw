using System.Net;
using System.Text.Json;
using static QwenPaw.Authorization.Tests.OAuthFixture;

namespace QwenPaw.Authorization.Tests;

public sealed class McpTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DiscoveryThroughRegistrationAndAuthenticatedResourceRequestStaysLocal(bool challenge, bool openId)
    {
        await using var mock = new LocalIssuer { OmitChallenge = !challenge, UseOpenId = openId };
        var client = new OAuthClient(new MemoryTokenStore());
        var options = OAuthOptions.Mcp("agent", "local", mock.Resource, scope: "tools:read", allowDynamicRegistration: true);
        var status = await client.SignInAsync(options, mock.BrowserAsync, mock.Token);
        Assert.True(status.Authorized);
        Assert.True(status.CanRefresh);
        Assert.Equal("tools:read", status.Scope);
        var requests = mock.Requests.ToArray();
        Assert.All(requests, request => Assert.Null(request.Authorization));
        Assert.Equal(mock.Resource, requests[0].Url);
        Assert.Equal(challenge ? "/metadata" : "/.well-known/oauth-protected-resource/tools/mcp", requests[1].Url.AbsolutePath);
        var register = Assert.Single(requests, r => r.Url.AbsolutePath == "/register");
        var auth = Observation.Parse(Assert.Single(requests, r => r.Url.AbsolutePath == "/authorize").Url.Query);
        var post = Assert.Single(requests, r => r.Url.AbsolutePath == "/token");
        Assert.Equal("none", register.Json.GetProperty("token_endpoint_auth_method").GetString());
        Assert.Equal(auth["redirect_uri"], register.Json.GetProperty("redirect_uris")[0].GetString());
        Assert.Equal(auth["redirect_uri"], post.Fields["redirect_uri"]);
        Assert.Equal(mock.Resource.AbsoluteUri, auth["resource"]);
        Assert.Equal(mock.Resource.AbsoluteUri, post.Fields["resource"]);
        Assert.Equal("local-desktop", post.Fields["client_id"]);
        Assert.Equal("S256", auth["code_challenge_method"]);
        Assert.Equal(auth["code_challenge"], OAuthContext.Challenge(post.Fields["code_verifier"]));
        using var http = new HttpClient(client.CreateHandler(options));
        using var response = await http.GetAsync(mock.Resource, mock.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(response.RequestMessage!.Headers.Authorization);
        Assert.Equal("Bearer " + Access, mock.Requests.Last().Authorization);
        await Assert.ThrowsAsync<OAuthException>(() => http.GetAsync(new Uri(mock.Root, "/tools/mcp/other"), mock.Token));
        Assert.DoesNotContain(mock.Requests, r => r.Url.AbsolutePath.EndsWith("/other"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RedirectsNeverReplayCodesOrCredentials(bool token)
    {
        await using var mock = new LocalIssuer { RedirectEndpoint = token, RedirectResource = !token };
        var client = new OAuthClient(new MemoryTokenStore());
        var options = OAuthOptions.Mcp("agent", "local", mock.Resource, "public");
        if (token)
        {
            var failure = await Assert.ThrowsAsync<OAuthException>(() => client.SignInAsync(options, mock.BrowserAsync, mock.Token));
            Assert.Equal(OAuthFailure.UnsafeEndpoint, failure.Failure);
            Assert.False((await client.StatusAsync(options)).Authorized);
        }
        else
        {
            await client.SignInAsync(options, mock.BrowserAsync, mock.Token);
            using var http = new HttpClient(client.CreateHandler(options));
            await Assert.ThrowsAsync<OAuthException>(() => http.GetAsync(mock.Resource, mock.Token));
        }
        Assert.DoesNotContain(mock.Requests, r => r.Url.AbsolutePath == "/leak");
    }

    [Theory]
    [InlineData("resource", OAuthFailure.Discovery)]
    [InlineData("untrusted", OAuthFailure.UnsafeEndpoint)]
    [InlineData("issuer", OAuthFailure.Discovery)]
    [InlineData("registration", OAuthFailure.UnsafeEndpoint)]
    [InlineData("token", OAuthFailure.UnsafeEndpoint)]
    [InlineData("auth", OAuthFailure.UnsafeEndpoint)]
    [InlineData("no-pkce", OAuthFailure.Unsupported)]
    [InlineData("client-secret", OAuthFailure.Unsupported)]
    [InlineData("unsafe-challenge", OAuthFailure.UnsafeEndpoint)]
    [InlineData("no-client", OAuthFailure.Configuration)]
    public async Task BadMetadataCannotLaunchOrRouteRequestsToUnapprovedServers(string mode, OAuthFailure expected)
    {
        using var test = new OAuthFixture();
        var resource = new Uri("https://mcp.invalid/tools");
        var options = OAuthOptions.Mcp("agent", "mcp", resource, trustedIssuer: Issuer,
            allowDynamicRegistration: mode != "no-client");
        test.Respond = (request, _) =>
        {
            if (request.Url == resource)
            {
                var response = Json(new { }, HttpStatusCode.Unauthorized);
                if (mode == "unsafe-challenge")
                    response.Headers.WwwAuthenticate.ParseAdd("Bearer resource_metadata=\"https://escape.invalid/meta\"");
                return Task.FromResult(response);
            }
            if (request.Url.AbsolutePath.Contains("oauth-protected-resource"))
                return Task.FromResult(Json(new
                {
                    resource = mode == "resource" ? "https://mcp.invalid/wrong" : resource.AbsoluteUri,
                    authorization_servers = new[] { mode == "untrusted" ? "https://escape.invalid" : Issuer.AbsoluteUri }
                }));
            return Task.FromResult(Json(new
            {
                issuer = mode == "issuer" ? "https://issuer.invalid/other" : Issuer.AbsoluteUri,
                token_endpoint = mode == "token" ? "https://escape.invalid/token" : Server.TokenEndpoint.AbsoluteUri,
                authorization_endpoint = mode == "auth" ? "https://escape.invalid/auth" : Server.AuthorizationEndpoint!.AbsoluteUri,
                registration_endpoint = mode == "registration" ? "https://escape.invalid/reg" : "https://issuer.invalid/reg",
                code_challenge_methods_supported = new[] { mode == "no-pkce" ? "plain" : "S256" },
                token_endpoint_auth_methods_supported = new[] { mode == "client-secret" ? "client_secret_basic" : "none" }
            }));
        };
        bool opened = false;
        var failure = await Assert.ThrowsAsync<OAuthException>(() => test.Client.SignInAsync(options, (_, _) =>
        {
            opened = true;
            return Task.CompletedTask;
        }));
        Assert.Equal(expected, failure.Failure);
        Assert.False(opened);
        Assert.DoesNotContain(test.Requests, r => r.Method != "GET" || r.Url.Host == "escape.invalid");
    }
}
