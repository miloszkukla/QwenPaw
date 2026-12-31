using System.Net;
using static QwenPaw.Authorization.Tests.OAuthFixture;

namespace QwenPaw.Authorization.Tests;

public sealed class ScopeTests
{
    private static readonly Uri Destination = new("https://service.invalid/v1/chat/completions?stream=true");

    [Fact]
    public async Task ConcurrentCallersRefreshOnceAndRotateThenRetainRefreshToken()
    {
        using var test = new OAuthFixture();
        var options = Provider with { IncludeResource = true };
        await test.Client.SignInAsync(options, test.BrowserAsync);
        Assert.Equal(Access, await test.Client.ResolveBearerAsync(options, Destination));
        test.Clock.Advance(TimeSpan.FromSeconds(100));
        test.Respond = async (_, token) =>
        {
            await Task.Delay(20, token);
            return Json(new { access_token = "new", refresh_token = "rotated", expires_in = 3600 });
        };
        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => test.Client.ResolveBearerAsync(options, Destination)));
        Assert.All(results, value => Assert.Equal("new", value));
        Assert.Equal(2, test.Requests.Count);
        var refresh = test.Requests.Last();
        Assert.Equal("refresh_token", refresh.Fields["grant_type"]);
        Assert.Equal(Refresh, refresh.Fields["refresh_token"]);
        Assert.Equal("desktop", refresh.Fields["client_id"]);
        Assert.Equal(Provider.Key.Resource.AbsoluteUri, refresh.Fields["resource"]);
        Assert.Equal(Server.TokenEndpoint, refresh.Url);
        Assert.Null(refresh.Authorization);
        test.Clock.Advance(TimeSpan.FromSeconds(3580));
        test.Respond = (_, _) => Task.FromResult(Json(new { access_token = "latest", expires_in = 100 }));
        Assert.Equal("latest", await test.Client.ResolveBearerAsync(options, Destination));
        Assert.Equal("rotated", test.Requests.Last().Fields["refresh_token"]);
        Assert.Equal("rotated", (await test.Store.ReadAsync(options.Key, default)).Grant!.RefreshToken);
    }

    [Fact]
    public async Task ExpiryWithoutRefreshOrInvalidGrantRequiresExplicitSignIn()
    {
        using var test = new OAuthFixture();
        await test.Client.SignInAsync(Provider, test.BrowserAsync);
        test.Clock.Advance(TimeSpan.FromSeconds(121));
        var expired = await test.Client.StatusAsync(Provider);
        Assert.False(expired.Authorized);
        Assert.True(expired.CanRefresh);
        Assert.Single(test.Requests);
        test.Respond = (_, _) => Task.FromResult(Json(new { error = "invalid_grant" }, HttpStatusCode.BadRequest));
        var failure = await Assert.ThrowsAsync<OAuthException>(() => test.Client.ResolveBearerAsync(Provider, Destination));
        Assert.Equal(OAuthFailure.SignInRequired, failure.Failure);
        Assert.Equal(new TokenSnapshot(2, null), await test.Store.ReadAsync(Provider.Key, default));
        test.Respond = (_, _) => Task.FromResult(Json(new { access_token = Access, expires_in = 60 }));
        await test.Client.SignInAsync(Provider, test.BrowserAsync);
        test.Clock.Advance(TimeSpan.FromSeconds(61));
        failure = await Assert.ThrowsAsync<OAuthException>(() => test.Client.ResolveBearerAsync(Provider, Destination));
        Assert.Equal(OAuthFailure.SignInRequired, failure.Failure);
        Assert.Equal(3, test.Requests.Count);
    }

    [Theory]
    [InlineData("browser")]
    [InlineData("exchange")]
    [InlineData("refresh")]
    public async Task SignOutWinsAgainstInFlightCallbacksAndTokenResponses(string during)
    {
        using var test = new OAuthFixture();
        if (during == "refresh")
        {
            await test.Client.SignInAsync(Provider, test.BrowserAsync);
            test.Clock.Advance(TimeSpan.FromSeconds(100));
        }
        test.Respond = async (_, token) =>
        {
            await test.Client.SignOutAsync(Provider, token);
            return Json(new { access_token = Access, refresh_token = Refresh });
        };
        Task Run() => during == "refresh"
            ? test.Client.ResolveBearerAsync(Provider, Destination)
            : test.Client.SignInAsync(Provider, async (url, token) =>
            {
                if (during == "browser")
                    await test.Client.SignOutAsync(Provider, token);
                await test.BrowserAsync(url, token);
            });
        var failure = await Assert.ThrowsAsync<OAuthException>(Run);
        Assert.Equal(OAuthFailure.Changed, failure.Failure);
        Assert.Null((await test.Store.ReadAsync(Provider.Key, default)).Grant);
        if (during == "browser")
            Assert.Empty(test.Requests);
    }

    [Fact]
    public async Task CancellingARefreshAndWaitingCallerDoesNotConsumeOrReplaceAGrant()
    {
        using var test = new OAuthFixture();
        await test.Client.SignInAsync(Provider, test.BrowserAsync);
        test.Clock.Advance(TimeSpan.FromSeconds(100));
        var initial = await test.Store.ReadAsync(Provider.Key, default);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Respond = async (_, token) =>
        {
            reached.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Json(new { });
        };
        using var first = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var second = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var running = test.Client.ResolveBearerAsync(Provider, Destination, first.Token);
        await reached.Task.WaitAsync(first.Token);
        var waiting = test.Client.ResolveBearerAsync(Provider, Destination, second.Token);
        second.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        first.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(initial, await test.Store.ReadAsync(Provider.Key, default));
        Assert.Equal(2, test.Requests.Count);
        test.Respond = (_, _) => Task.FromResult(Json(new { access_token = "retried" }));
        Assert.Equal("retried", await test.Client.ResolveBearerAsync(Provider, Destination));
    }

    [Fact]
    public async Task ResourceAccountAndClientChangesNeverReuseAnotherGrant()
    {
        using var test = new OAuthFixture();
        await test.Client.SignInAsync(Provider, test.BrowserAsync);
        var key = Provider.Key;
        var variants = new[]
        {
            Provider with { Key = key with { AgentId = "other" } },
            Provider with { Key = key with { SourceId = "other" } },
            Provider with { Key = key with { SourceRevision = 1 } },
            Provider with { Key = key with { Resource = new("https://service.invalid/v2") } },
            Provider with { ClientId = "someone-else" }, Provider with { Scope = "read" },
            Provider with { IncludeResource = true },
            Provider with { Server = Server with { TokenEndpoint = new("https://issuer.invalid/other") } }
        };
        foreach (var other in variants)
        {
            Assert.False((await test.Client.StatusAsync(other)).Authorized);
            var failure = await Assert.ThrowsAsync<OAuthException>(() => test.Client.ResolveBearerAsync(other, other.Key.Resource));
            Assert.Equal(OAuthFailure.SignInRequired, failure.Failure);
        }
        Assert.Equal(Access, await test.Client.ResolveBearerAsync(Provider with { Scope = "write read read" }, Destination));
        Assert.Single(test.Requests);
    }

    [Theory]
    [InlineData("https://other.invalid/v1")]
    [InlineData("http://service.invalid/v1")]
    [InlineData("https://service.invalid:9443/v1")]
    [InlineData("https://user@service.invalid/v1")]
    [InlineData("https://service.invalid/v1#target")]
    [InlineData("https://service.invalid/v10")]
    [InlineData("https://service.invalid/V1")]
    [InlineData("https://service.invalid/v1/../admin")]
    [InlineData("https://service.invalid/v1/%2e%2e/admin")]
    [InlineData("https://service.invalid/v1/%252e%252e/admin")]
    [InlineData("https://service.invalid/v1/%2fadmin")]
    [InlineData("https://service.invalid/v1/%5cadmin")]
    public async Task UnsafeDestinationsFailBeforeAnyRefresh(string destination)
    {
        using var test = new OAuthFixture();
        await test.Client.SignInAsync(Provider, test.BrowserAsync);
        test.Clock.Advance(TimeSpan.FromMinutes(5));
        var error = await Assert.ThrowsAsync<OAuthException>(() => test.Client.ResolveBearerAsync(Provider, new(destination)));
        Assert.Equal(OAuthFailure.UnsafeEndpoint, error.Failure);
        Assert.Single(test.Requests);
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("Proxy-Authorization")]
    [InlineData("Cookie")]
    [InlineData("Host")]
    [InlineData("Api-Key")]
    [InlineData("X-Api-Key")]
    [InlineData("X-Goog-Api-Key")]
    public async Task HandlerRefusesAmbientCredentialsAndHostOverrides(string header)
    {
        using var test = new OAuthFixture();
        await test.Client.SignInAsync(Provider, test.BrowserAsync);
        int count = 0;
        using var http = new HttpClient(new OAuthClient.BearerHandler(test.Client, Provider, new Handler((_, _) =>
        {
            count++;
            return Task.FromResult(Json(new { }));
        })));
        using var request = new HttpRequestMessage(HttpMethod.Get, Destination);
        Assert.True(request.Headers.TryAddWithoutValidation(header, "other.invalid"));
        var error = await Assert.ThrowsAsync<OAuthException>(() => http.SendAsync(request));
        Assert.Equal(OAuthFailure.UnsafeEndpoint, error.Failure);
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task HandlerClearsBearerEvenWhenTransportFails()
    {
        using var test = new OAuthFixture();
        await test.Client.SignInAsync(Provider, test.BrowserAsync);
        string? auth = null;
        using var http = new HttpClient(new OAuthClient.BearerHandler(test.Client, Provider, new Handler((sent, _) =>
        {
            auth = sent.Headers.Authorization?.ToString();
            throw new HttpRequestException();
        })));
        using var request = new HttpRequestMessage(HttpMethod.Get, Destination);
        await Assert.ThrowsAsync<HttpRequestException>(() => http.SendAsync(request));
        Assert.Equal("Bearer " + Access, auth);
        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public async Task TamperedStoredGrantsCannotRedirectRefreshOrExpandScope()
    {
        using var test = new OAuthFixture();
        await test.Client.SignInAsync(Provider, test.BrowserAsync);
        test.Clock.Advance(TimeSpan.FromSeconds(110));
        var grant = (await test.Store.ReadAsync(Provider.Key, default)).Grant!;
        long revision = 1;
        foreach (var other in new[]
        {
            grant with { Issuer = new("https://other.invalid") },
            grant with { TokenEndpoint = new("https://other.invalid/token") },
            grant with { Scope = "read write root" }, grant with { ClientId = "other" },
            grant with { AccessToken = "bogus\r\n" }
        })
        {
            Assert.True(await test.Store.TryWriteAsync(Provider.Key, revision++, other, default));
            await Assert.ThrowsAsync<OAuthException>(() => test.Client.ResolveBearerAsync(Provider, Destination));
        }
        Assert.Single(test.Requests);
    }

    [Theory]
    [InlineData("scope-narrow", OAuthFailure.Denied)]
    [InlineData("scope-expand", OAuthFailure.Denied)]
    [InlineData("non-bearer", OAuthFailure.Unsupported)]
    [InlineData("bad-access", OAuthFailure.Protocol)]
    [InlineData("duplicate", OAuthFailure.Protocol)]
    [InlineData("huge", OAuthFailure.Protocol)]
    [InlineData("error", OAuthFailure.Protocol)]
    [InlineData("io", OAuthFailure.Transport)]
    public async Task BadRepliesAreBoundedAndRedacted(string mode, OAuthFailure expected)
    {
        using var test = new OAuthFixture();
        test.Respond = (_, _) => Task.FromResult(mode switch
        {
            "scope-narrow" => Json(new { access_token = Access, scope = "read" }),
            "scope-expand" => Json(new { access_token = Access, scope = "read plus write" }),
            "non-bearer" => Json(new { access_token = Access, token_type = "mac" }),
            "bad-access" => Json(new { access_token = Access + "\r\n" }),
            "duplicate" => new HttpResponseMessage { Content = new StringContent("{\"access_token\":\"one\",\"access_token\":\"two\"}") },
            "huge" => Json(new { access_token = new string('a', 300000) }),
            "error" => Json(new { error = Refresh, error_description = Access }, HttpStatusCode.BadRequest),
            _ => throw new IOException(Access + Refresh)
        });
        var failure = await Assert.ThrowsAsync<OAuthException>(() => test.Client.SignInAsync(Provider, test.BrowserAsync));
        Assert.Equal(expected, failure.Failure);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain(Access, failure.ToString());
        Assert.DoesNotContain(Refresh, failure.ToString());
        Assert.False((await test.Client.StatusAsync(Provider)).Authorized);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("openai-codex")]
    [InlineData("chatgpt")]
    public async Task OfficialCliOwnsCodexSignIn(string source)
    {
        using var test = new OAuthFixture();
        var options = Provider with { Key = Provider.Key with { SourceId = source } };
        var failure = await Assert.ThrowsAsync<OAuthException>(() => test.Client.SignInAsync(options, test.BrowserAsync));
        Assert.Equal(OAuthFailure.Unsupported, failure.Failure);
        Assert.Null(test.Authorization);
        Assert.Empty(test.Requests);
    }
}