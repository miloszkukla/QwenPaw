using System.Net;
using static QwenPaw.Web.Tests.WebFixture;

namespace QwenPaw.Web.Tests;

public sealed class NetworkTests
{
    [Fact]
    public void LiveTransportDisablesRedirectsCredentialsCookiesProxiesAndAmbientTracing()
    {
        using var handler = PublicNetwork.CreateHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Credentials);
        Assert.Null(handler.ActivityHeadersPropagator);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.NotNull(handler.ConnectCallback);
        Assert.True(handler.ConnectTimeout <= TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task DeniesPrivateReservedAndNonWebDestinationsBeforeMakingAnyRequest()
    {
        string[] urls =
        [
            "file:///etc/hosts", "ftp://example.org/", "gopher://example.org/", "//example.org/",
            "https://name:password@example.org/", "https://example.org:8443/", "https://example.org:80/",
            "http://localhost", "http://host.localhost./", "http://printer.local", "http://router.lan",
            "http://intranet/", "http://metadata.google.internal", "http://169.254.169.254/",
            "http://127.0.0.1", "http://127.42", "http://0177.1", "http://0x7f000001", "http://2130706433",
            "http://[::1]/", "http://[::ffff:127.0.0.1]/", "http://[fe80::1%253]/", "http://[fc00::1]/",
            "http://[2002:7f00:1::]/", "http://[64:ff9b::7f00:1]/", "https://[2001:db8::1]/",
            "https://[3fff::1]/", "http://[ff02::1]/", "http://[::]/", "http://0.0.0.0/",
            "http://10.1.1.1/", "http://100.100.100.200/", "http://168.63.129.16/", "https://172.31.1.1/",
            "https://192.168.10.1/", "http://192.0.2.1/", "https://198.18.0.1/", "http://224.0.0.1/",
            "http://255.255.255.255/"
        ];
        var handler = new ScriptedHandler();
        using var client = new HttpClient(handler);
        foreach (var url in urls)
        {
            var result = await Page(client, url);
            Assert.True(result.IsError, url);
            Assert.DoesNotContain("password", result.Text);
        }
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task PinsValidatedAddressesAndRejectsAnEntireMixedOrReboundAnswer()
    {
        var host = new DnsEndPoint("example.org", 443);
        var publicV4 = IPAddress.Parse("93.184.216.34");
        var publicV6 = IPAddress.Parse("2606:2800:220:1:248:1893:25c8:1946");
        int resolutions = 0;
        Task<IPAddress[]> Resolve(string name, CancellationToken token)
        {
            Assert.Equal("example.org", name);
            resolutions++;
            return Task.FromResult<IPAddress[]>(resolutions switch
            {
                1 => [publicV4, publicV6],
                2 => [IPAddress.Loopback],
                3 => [publicV4, IPAddress.IPv6Loopback],
                _ => []
            });
        }
        var endpoints = await PublicNetwork.ResolveAsync(host, Resolve, default);
        Assert.Equal([new IPEndPoint(publicV4, 443), new IPEndPoint(publicV6, 443)], endpoints);
        Assert.Equal(1, resolutions);
        for (int i = 0; i < 3; i++)
            await Assert.ThrowsAsync<HttpRequestException>(() => PublicNetwork.ResolveAsync(host, Resolve, default));
        await Assert.ThrowsAsync<HttpRequestException>(() => PublicNetwork.ResolveAsync(
            new DnsEndPoint("127.0.0.1", 443), Resolve, default));
        await Assert.ThrowsAsync<HttpRequestException>(() => PublicNetwork.ResolveAsync(
            new DnsEndPoint("example.org", 22), Resolve, default));
        Assert.Equal(4, resolutions);
    }

    [Fact]
    public async Task FollowsOnlyBoundedSameHostRedirectsAndNeverSendsHeadersFromSearch()
    {
        var handler = new ScriptedHandler(Reply("""{"data":{"results":[]}}"""),
            Redirect("https://example.org/start", 301), Redirect("../article", 307), Reply("body", "text/plain"));
        using var client = new HttpClient(handler);
        Assert.Equal("No results found.", (await Query(client)).Text);
        var result = await Page(client, "http://example.org/");
        Assert.False(result.IsError);
        Assert.Contains("body", result.Text);
        Assert.Equal("https://example.org/article", handler.Requests[^1].Url.AbsoluteUri);
        Assert.Equal(4, handler.Requests.Count);
        Assert.All(handler.Requests.Skip(1), request =>
        {
            Assert.Equal("GET", request.Method);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.False(request.Headers.ContainsKey("Cookie"));
            Assert.False(request.Headers.ContainsKey("Referer"));
        });
    }

    [Theory]
    [InlineData("https://127.0.0.1/")]
    [InlineData("//other.org/")]
    [InlineData("http://example.org/")]
    [InlineData("https://example.org:8888/")]
    [InlineData("https://user:pass@example.org/")]
    [InlineData("/docs/")]
    public async Task BlocksLocalCrossHostDowngradeAndCyclicRedirects(string url)
    {
        var handler = new ScriptedHandler(Redirect(url));
        using var client = new HttpClient(handler);
        var result = await Page(client);
        Assert.True(result.IsError);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task CapsRedirectChainsWithoutConsumingTheBodies()
    {
        var handler = new ScriptedHandler((i, _) => Task.FromResult(Redirect("/article" + i)));
        using var client = new HttpClient(handler);
        var result = await Page(client);
        Assert.True(result.IsError);
        Assert.Equal(5, handler.Requests.Count);
    }

    [Fact]
    public async Task CallerCancellationIsNotConvertedToAToolError()
    {
        using var cancel = new CancellationTokenSource();
        var handler = new ScriptedHandler(async (_, token) =>
        {
            cancel.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return Reply("unreachable");
        });
        using var client = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Page(client, token: cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Query(client, token: cancel.Token));
        Assert.Single(handler.Requests);
    }
}
