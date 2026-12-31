using System.Net;
using System.Text.Json;
using static QwenPaw.Authorization.Tests.OAuthFixture;

namespace QwenPaw.Authorization.Tests;

public sealed class DeviceTests
{
    [Fact]
    public async Task HonorsIntervalsSlowDownAndOptionalDevicePkce()
    {
        using var test = new OAuthFixture();
        DevicePrompt? shown = null;
        int n = 0;
        test.Respond = (_, _) => Task.FromResult(n++ switch
        {
            0 => Json(DeviceGrant()),
            1 or 3 => Pending(),
            2 => Json(new { error = "slow_down" }, HttpStatusCode.BadRequest),
            _ => Json(new { access_token = Access, refresh_token = Refresh, expires_in = 7200 })
        });
        var options = Provider with { IncludeResource = true, DevicePkce = true };
        var status = await test.Client.SignInDeviceAsync(options, (prompt, _) =>
        {
            shown = prompt;
            return Task.CompletedTask;
        });
        Assert.True(status.Authorized);
        Assert.Equal("TEST-CODE", shown!.UserCode);
        Assert.Equal("https://issuer.invalid/verify", shown.VerificationUri.AbsoluteUri);
        Assert.EndsWith("user_code=TEST-CODE", shown.VerificationUriComplete!.Query);
        Assert.DoesNotContain(Device, shown.ToString());
        Assert.DoesNotContain(shown.UserCode, JsonSerializer.Serialize(shown));
        Assert.Equal([3d, 3d, 8d, 8d], test.Delays.Select(d => d.TotalSeconds));
        var first = test.Requests.First();
        Assert.Equal(Server.DeviceAuthorizationEndpoint, first.Url);
        Assert.Equal("read write", first.Fields["scope"]);
        Assert.Equal(Provider.ClientId, first.Fields["client_id"]);
        Assert.Equal("S256", first.Fields["code_challenge_method"]);
        Assert.DoesNotContain(Device, first.Body);
        Assert.All(test.Requests.Skip(1), poll =>
        {
            Assert.Null(poll.Authorization);
            Assert.Equal(Server.TokenEndpoint, poll.Url);
            Assert.Equal("urn:ietf:params:oauth:grant-type:device_code", poll.Fields["grant_type"]);
            Assert.Equal(Device, poll.Fields["device_code"]);
            Assert.Equal(Provider.ClientId, poll.Fields["client_id"]);
            Assert.Equal(Provider.Key.Resource.AbsoluteUri, poll.Fields["resource"]);
            Assert.Equal(first.Fields["code_challenge"], OAuthContext.Challenge(poll.Fields["code_verifier"]));
        });
        Assert.Equal(Access, await test.Client.ResolveBearerAsync(options, options.Key.Resource));
    }

    [Fact]
    public async Task DefaultsToFiveSecondsAndBacksOffOnTransportFailure()
    {
        using var test = new OAuthFixture();
        int n = 0;
        test.Respond = (_, _) => Task.FromResult(n++ switch
        {
            0 => Json(new { device_code = Device, user_code = "CODE", verification_uri = "https://issuer.invalid/verify", expires_in = 600 }),
            1 => throw new HttpRequestException("private"),
            _ => Json(new { access_token = Access })
        });
        await test.Client.SignInDeviceAsync(Provider, Show);
        Assert.Equal([5d, 10d], test.Delays.Select(d => d.TotalSeconds));
        Assert.DoesNotContain("code_challenge", test.Requests.First().Body);
        Assert.DoesNotContain("code_verifier", test.Requests.Last().Body);
    }

    [Theory]
    [InlineData("access_denied", OAuthFailure.Denied)]
    [InlineData("expired_token", OAuthFailure.Expired)]
    [InlineData("invalid_client", OAuthFailure.Configuration)]
    [InlineData("invalid_grant", OAuthFailure.SignInRequired)]
    [InlineData("wrong_response", OAuthFailure.Protocol)]
    public async Task StopsOnTerminalErrors(string error, OAuthFailure expected)
    {
        using var test = new OAuthFixture();
        test.Respond = (request, _) => Task.FromResult(request.Url == Server.DeviceAuthorizationEndpoint
            ? Json(DeviceGrant()) : Json(new { error, error_description = Device }, HttpStatusCode.BadRequest));
        var failure = await Assert.ThrowsAsync<OAuthException>(() => test.Client.SignInDeviceAsync(Provider, Show));
        Assert.Equal(expected, failure.Failure);
        Assert.DoesNotContain(Device, failure.ToString());
        Assert.Equal(2, test.Requests.Count);
        Assert.False((await test.Client.StatusAsync(Provider)).Authorized);
    }

    [Fact]
    public async Task NeverPollsPastExpiry()
    {
        using var test = new OAuthFixture();
        test.Respond = (request, _) => Task.FromResult(request.Url == Server.DeviceAuthorizationEndpoint
            ? Json(DeviceGrant(interval: 2, expires: 5)) : Pending());
        var failure = await Assert.ThrowsAsync<OAuthException>(() => test.Client.SignInDeviceAsync(Provider, Show));
        Assert.Equal(OAuthFailure.Expired, failure.Failure);
        Assert.Equal(3, test.Requests.Count);
    }

    [Fact]
    public async Task CancellingDuringTheWaitSendsNoPoll()
    {
        using var test = new OAuthFixture();
        using var cts = new CancellationTokenSource();
        test.Respond = (_, _) => Task.FromResult(Json(DeviceGrant()));
        test.Delay = (_, _) =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => test.Client.SignInDeviceAsync(Provider, Show, cts.Token));
        Assert.Single(test.Requests);
        Assert.False((await test.Client.StatusAsync(Provider)).Authorized);
    }

    [Theory]
    [InlineData("https://other.invalid/device", null)]
    [InlineData("http://issuer.invalid/device", null)]
    [InlineData("https://issuer.invalid/device", "https://other.invalid/link")]
    [InlineData("https://issuer.invalid/device", "https://issuer.invalid/device?key=private-device-code")]
    [InlineData("https://issuer.invalid/device", "file:///secrets")]
    public async Task RejectsUntrustedOrSensitiveVerificationLinksBeforePresentation(string uri, string? complete)
    {
        using var test = new OAuthFixture();
        test.Respond = (_, _) => Task.FromResult(Json(new { verification_uri = uri, verification_uri_complete = complete,
            user_code = "CODE", device_code = Device, expires_in = 60 }));
        bool shown = false;
        await Assert.ThrowsAsync<OAuthException>(() => test.Client.SignInDeviceAsync(Provider, (_, _) =>
        {
            shown = true;
            return Task.CompletedTask;
        }));
        Assert.False(shown);
        Assert.Single(test.Requests);
    }

    private static Task Show(DevicePrompt prompt, CancellationToken token) => Task.CompletedTask;
    private static HttpResponseMessage Pending() =>
        Json(new { error = "authorization_pending" }, HttpStatusCode.BadRequest);
}
