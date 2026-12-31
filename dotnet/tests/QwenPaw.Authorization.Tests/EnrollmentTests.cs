using System.Net;
using System.Text.Json;
using System.Web;

namespace QwenPaw.Authorization.Tests;

public sealed class EnrollmentTests
{
    private static readonly Uri Platform = new("https://platform.example/");
    private const string Nonce = "random-opaque-callback-nonce";
    private const string State = "example-test-value-for-state";

    private static Uri Challenge(Uri origin) => new(Platform, "cli/login?state=" + State +
        "&redirect_uri=" + Uri.EscapeDataString(new Uri(origin, "/callback/" + Nonce).AbsoluteUri));

    [Fact]
    public async Task LoopbackAcceptsOnlyTheBoundNonceAndStateAndDoesNotPrintTheReply()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var local = new HttpClient(new HttpClientHandler { UseProxy = false });
        Uri? callback = null;
        var reply = await EnrollmentCallback.ReceiveAsync(Platform,
            (origin, _) => Task.FromResult(Challenge(origin)), async (login, token) =>
            {
                Assert.Equal(Platform.Host, login.Host);
                callback = new Uri(HttpUtility.ParseQueryString(login.Query)["redirect_uri"]!);
                Assert.Equal("127.0.0.1", callback.Host);
                foreach (string query in new[] { "state=wrong&code=test", $"state={State}&code=first&code=second",
                    $"state={State}&code=test&iss=https://wrong.example" })
                {
                    using var response = await local.GetAsync(callback + "?" + query, token);
                    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                }
                using var badPath = await local.GetAsync(callback + "1?state=" + State + "&code=test", token);
                Assert.Equal(HttpStatusCode.BadRequest, badPath.StatusCode);
                using var good = await local.GetAsync(callback + "?state=" + State + "&code=single-use", token);
                Assert.True(good.IsSuccessStatusCode);
                Assert.True(good.Headers.CacheControl!.NoStore);
                Assert.DoesNotContain("single-use", await good.Content.ReadAsStringAsync(token));
            }, limit.Token);
        Assert.Equal(Nonce, reply.Nonce);
        Assert.Equal(State, reply.State);
        Assert.Equal("single-use", reply.Code);
        Assert.DoesNotContain(reply.Code, reply.ToString());
        Assert.Equal("{}", JsonSerializer.Serialize(reply));
        await Assert.ThrowsAsync<HttpRequestException>(() => local.GetAsync(callback, limit.Token));
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("missing-state")]
    [InlineData("duplicate-state")]
    [InlineData("foreign-redirect")]
    [InlineData("fragment")]
    [InlineData("bad-path")]
    public async Task IncorrectEnrollmentLinkNeverOpensTheBrowser(string variation)
    {
        bool opened = false;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<Uri> Begin(Uri origin, CancellationToken token)
        {
            string valid = Challenge(origin).AbsoluteUri;
            string invalid = variation switch
            {
                "origin" => valid.Replace("platform.example", "other.example"),
                "missing-state" => valid.Replace("state=" + State, "unused=x"),
                "duplicate-state" => valid + "&state=" + State,
                "foreign-redirect" => valid.Replace("127.0.0.1", "other.example"),
                "fragment" => valid + "#other",
                "bad-path" => valid.Replace("callback", "elsewhere"),
                _ => throw new ArgumentException()
            };
            return Task.FromResult(new Uri(invalid));
        }
        await Assert.ThrowsAsync<OAuthException>(() => EnrollmentCallback.ReceiveAsync(Platform, Begin,
            (_, _) => { opened = true; return Task.CompletedTask; }, limit.Token));
        Assert.False(opened);
    }

    [Fact]
    public async Task ACancelledOrFailedBrowserLaunchClosesTheListener()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Uri? origin = null;
        await Assert.ThrowsAsync<IOException>(() => EnrollmentCallback.ReceiveAsync(Platform,
            (address, _) => Task.FromResult(Challenge(origin = address)),
            (_, _) => throw new IOException("Browser failed."), limit.Token));
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(origin, limit.Token));
    }
}
