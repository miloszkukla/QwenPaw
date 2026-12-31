using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static QwenPaw.Authorization.Tests.OAuthFixture;

namespace QwenPaw.Authorization.Tests;

public sealed class BrowserTests
{
    [Fact]
    public async Task BrowserUsesUniqueStateS256AndBoundRedirect()
    {
        using var test = new OAuthFixture();
        var status = await test.Client.SignInAsync(Provider, test.BrowserAsync);
        Assert.True(status.Authorized);
        Assert.True(status.CanRefresh);
        Assert.Equal("read write", status.Scope);
        var query = Observation.Parse(test.Authorization!.Query);
        var post = Assert.Single(test.Requests);
        Assert.Equal("POST", post.Method);
        Assert.Equal(Server.TokenEndpoint, post.Url);
        Assert.Null(post.Authorization);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal(Provider.ClientId, query["client_id"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("authorization_code", post.Fields["grant_type"]);
        Assert.Equal(query["redirect_uri"], post.Fields["redirect_uri"]);
        Assert.Equal(Code, post.Fields["code"]);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", query["state"]);
        string verifier = post.Fields["code_verifier"];
        Assert.DoesNotContain(verifier, test.Authorization.OriginalString);
        Assert.Equal(Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))), query["code_challenge"]);
        var callback = new Uri(query["redirect_uri"]);
        Assert.True(callback.IsLoopback);
        Assert.NotEqual("localhost", callback.Host);
        Assert.NotEqual(80, callback.Port);
        await test.Client.SignInAsync(Provider, test.BrowserAsync);
        var second = Observation.Parse(test.Authorization.Query);
        Assert.NotEqual(query["state"], second["state"]);
        Assert.NotEqual(query["code_challenge"], second["code_challenge"]);
    }

    [Fact]
    public async Task OpenRouterBindsTheCallbackPathAndPostsOnlyTheExpectedPkcePayload()
    {
        using var test = new OAuthFixture();
        test.Respond = (_, _) => Task.FromResult(Json(new { key = "test-router-key" }));
        var options = OAuthOptions.OpenRouter("agent");
        var status = await test.Client.SignInAsync(options, test.BrowserAsync);
        Assert.True(status.Authorized);
        Assert.False(status.CanRefresh);
        Assert.Null(status.ExpiresAt);
        Assert.Equal("https://openrouter.ai/auth", test.Authorization!.GetLeftPart(UriPartial.Path));
        var query = Observation.Parse(test.Authorization.Query);
        Assert.Matches("^/oauth/callback/[A-Za-z0-9_-]{43}$", new Uri(query["callback_url"]).AbsolutePath);
        var post = Assert.Single(test.Requests);
        Assert.Equal("https://openrouter.ai/api/v1/auth/keys", post.Url.AbsoluteUri);
        Assert.Equal(3, post.Json.EnumerateObject().Count());
        Assert.Equal(Code, post.Json.GetProperty("code").GetString());
        Assert.Equal("S256", post.Json.GetProperty("code_challenge_method").GetString());
        Assert.Equal(query["code_challenge"], OAuthContext.Challenge(post.Json.GetProperty("code_verifier").GetString()!));
        Assert.Equal("test-router-key", await test.Client.ResolveBearerAsync(options, new("https://openrouter.ai/api/v1/models")));
    }

    [Fact]
    public async Task MismatchedStateIssuerHostAndDuplicatesCannotConsumeAnAttempt()
    {
        using var test = new OAuthFixture();
        using var browser = new HttpClient(OAuthTransport.NewHandler()) { Timeout = TimeSpan.FromSeconds(5) };
        var results = new List<HttpStatusCode>();
        string? text = null;
        Uri? callback = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var configured = Provider with { Server = Server with { RequireIssuerResponse = true } };
        await test.Client.SignInAsync(configured, async (url, token) =>
        {
            var fields = Observation.Parse(url.Query);
            callback = new Uri(fields["redirect_uri"]);
            var valid = $"?code={Code}&state={fields["state"]}&iss={Uri.EscapeDataString(Issuer.AbsoluteUri)}";
            foreach (string value in new[] { "?code=bad&state=wrong", valid + "&state=duplicate",
                         valid + "&code=second", valid.Split("&iss")[0], valid.Split("&iss")[0] + "&iss=https://bad.invalid" })
            {
                using var bad = await browser.GetAsync(new Uri(callback, value), token);
                results.Add(bad.StatusCode);
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(callback, valid));
            request.Headers.Host = "other.invalid";
            using var changedHost = await browser.SendAsync(request, token);
            results.Add(changedHost.StatusCode);
            using var success = await browser.GetAsync(new Uri(callback, valid), token);
            results.Add(success.StatusCode);
            text = await success.Content.ReadAsStringAsync(token);
        }, timeout.Token);
        Assert.Equal(7, results.Count);
        Assert.All(results.Take(6), value => Assert.Equal(HttpStatusCode.BadRequest, value));
        Assert.Equal(HttpStatusCode.OK, results[^1]);
        Assert.DoesNotContain(Code, text);
        Assert.DoesNotContain(Access, text);
        Assert.Single(test.Requests);
        await Assert.ThrowsAsync<HttpRequestException>(() => browser.GetAsync(callback));
    }

    [Fact]
    public async Task DeclineDoesNotEchoTheProviderDiagnosticOrExchangeACode()
    {
        using var test = new OAuthFixture();
        using var browser = new HttpClient(OAuthTransport.NewHandler());
        var failure = await Assert.ThrowsAsync<OAuthException>(() => test.Client.SignInAsync(Provider, async (url, token) =>
        {
            var query = Observation.Parse(url.Query);
            string rejected = query["redirect_uri"] + "?state=" + query["state"] +
                "&error=access_denied&error_description=private";
            using var response = await browser.GetAsync(rejected, token);
        }));
        Assert.Equal(OAuthFailure.Denied, failure.Failure);
        Assert.DoesNotContain("private", failure.ToString());
        Assert.Empty(test.Requests);
    }

    [Fact]
    public async Task CancellingAWaitingBrowserClosesTheListenerAndDoesNotSave()
    {
        using var test = new OAuthFixture();
        var prompt = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var task = test.Client.SignInAsync(Provider, (url, _) =>
        {
            prompt.SetResult(new Uri(Observation.Parse(url.Query)["redirect_uri"]));
            return Task.CompletedTask;
        }, stop.Token);
        var callback = await prompt.Task.WaitAsync(stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Empty(test.Requests);
        Assert.False((await test.Client.StatusAsync(Provider)).Authorized);
        using var browser = new HttpClient(OAuthTransport.NewHandler());
        await Assert.ThrowsAsync<HttpRequestException>(() => browser.GetAsync(callback));
    }

    [Fact]
    public async Task SecretsAreExcludedFromStatusAndDefaultGrantSerialization()
    {
        using var test = new OAuthFixture();
        var status = await test.Client.SignInAsync(Provider, test.BrowserAsync);
        var snapshot = await test.Store.ReadAsync(Provider.Key, default);
        Assert.Equal(Access, snapshot.Grant!.AccessToken);
        foreach (string text in new[] { JsonSerializer.Serialize(status), JsonSerializer.Serialize(snapshot), snapshot.ToString() })
        {
            Assert.DoesNotContain(Access, text);
            Assert.DoesNotContain(Refresh, text);
        }
    }
}
