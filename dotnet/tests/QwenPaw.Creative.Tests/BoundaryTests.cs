using System.Net;
using System.Text;
using System.Text.Json;
using static QwenPaw.Creative.Tests.Fixture;
using static QwenPaw.Creative.CreativeProvider;

namespace QwenPaw.Creative.Tests;

public sealed class BoundaryTests
{
    [Theory]
    [InlineData(GptImage2, 60, 10, 300)]
    [InlineData(QwenImage, 120, 30, 600)]
    [InlineData(Wan27, 600, 60, 1800)]
    public void ProviderDeadlinesMatchThePluginConfiguration(CreativeProvider provider, int expected, int low, int high)
    {
        var defaults = new CreativeOptions(provider, Variable, Silent: false);
        Assert.Equal(expected, defaults.Validate().Deadline);
        Assert.Equal(low, (defaults with { TimeoutSeconds = low }).Validate().Deadline);
        Assert.Equal(high, (defaults with { TimeoutSeconds = high }).Validate().Deadline);
        Assert.Throws<ArgumentOutOfRangeException>(() => (defaults with { TimeoutSeconds = low - 1 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (defaults with { TimeoutSeconds = high + 1 }).Validate());
    }

    [Theory]
    [InlineData("file:///private/credentials")]
    [InlineData("http://gateway.example.test/v1")]
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://[::1]/")]
    [InlineData("https://localhost/")]
    [InlineData("https://single/")]
    [InlineData("https://intranet.local/api")]
    [InlineData("https://test.example.test:8080/")]
    [InlineData("https://private@api.example.test/v1")]
    [InlineData("https://@api.example.test/v1")]
    [InlineData("https://api.example.test/v1?token=private")]
    [InlineData("https://api.example.test/v1#private")]
    [InlineData("https://api.example.test/v1/../unsafe")]
    [InlineData("https://api.example.test/%2e%2e/unsafe")]
    [InlineData("https://api.example.test/v1\\private")]
    [InlineData("https://api.example.test/services/aigc/video-generation/video-synthesis")]
    public void RejectsUnsafeApiRootsWithoutReadingCredentials(string endpoint)
    {
        using var wire = new Fixture();
        var error = Assert.Throws<ArgumentException>(() => wire.Client(GptImage2, endpoint));
        Assert.DoesNotContain("private", error.ToString());
        Assert.Empty(wire.Credentials);
        Assert.Empty(wire.Api);
    }

    [Theory]
    [InlineData("")]
    [InlineData("sk-private-token")]
    [InlineData("1SECRET")]
    [InlineData("KEY\nNAME")]
    [InlineData("$NAME")]
    public void CredentialsMustBeSelectedByVariableName(string name)
    {
        using var wire = new Fixture();
        Assert.Throws<ArgumentException>(() => wire.Configured(new(QwenImage, name)));
        Assert.Empty(wire.Credentials);
        Assert.Empty(wire.Api);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("private key")]
    [InlineData("private\r\nother")]
    public async Task MissingOrInvalidCredentialsNeverSubmit(string? key)
    {
        using var wire = new Fixture { Resolve = _ => key };
        var client = wire.Client(GptImage2);
        var error = await Assert.ThrowsAsync<CreativeException>(() => client.GenerateAsync(new("private")));
        Assert.DoesNotContain("private", error.ToString());
        Assert.Empty(wire.Api);
        Assert.Empty(wire.Downloads);
    }

    [Fact]
    public async Task EachOperationCapturesItsOwnCredentialEvenAcrossPollsAndRotations()
    {
        using var wire = new Fixture();
        var first = wire.Configured(new(Wan27, "TEST_WAN", "https://regional.example.test", Silent: false));
        var second = wire.Configured(new(QwenImage, "TEST_IMAGE", "https://different.example.test"));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string value = "first-token";
        wire.Resolve = name => name == "TEST_WAN" ? value : "separate-token";
        wire.Wait = token => gate.Task.WaitAsync(token);
        wire.Job("PENDING");
        wire.Image(Url);
        wire.Media(Jpeg, "image/jpeg");
        wire.Job("SUCCEEDED", url: Url);
        wire.Media(Movie("vide"), "video/mp4");
        wire.Video();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = first.TextToVideoAsync(new("one"), timeout.Token);
        Assert.False(pending.IsCompleted);
        value = "rotated-token";
        await second.GenerateAsync(new("two"), timeout.Token);
        gate.TrySetResult();
        await pending;
        await first.TextToVideoAsync(new("three"), timeout.Token);
        Assert.Equal(["TEST_WAN", "TEST_IMAGE", "TEST_WAN"], wire.Credentials);
        Assert.Equal(["Bearer first-token", "Bearer separate-token", "Bearer first-token",
            "Bearer rotated-token", "Bearer rotated-token"], wire.Api.Select(request => request.Auth));
        Assert.All(wire.Downloads, request => Assert.Null(request.Auth));
    }

    [Theory]
    [InlineData("file:///private")]
    [InlineData("http://download.example.test/private")]
    [InlineData("https://127.1/private")]
    [InlineData("https://2130706433/private")]
    [InlineData("https://[::ffff:127.0.0.1]/private")]
    [InlineData("https://169.254.169.254/private")]
    [InlineData("https://192.168.10.11/private")]
    [InlineData("https://10.12.34.56/private")]
    [InlineData("https://host.localhost/private")]
    [InlineData("https://host.internal/private")]
    [InlineData("https://private@assets.example.test/item")]
    [InlineData("https://assets.example.test:445/private")]
    [InlineData("https://assets.example.test/file#private")]
    [InlineData("https://evil.example.test/file?echo=private-test-bearer")]
    [InlineData("https://evil.example.test/file?echo=priv%61te-test-bearer")]
    public async Task EveryAssetUrlIsCheckedBeforeAnyFileIsFetched(string url)
    {
        using var wire = new Fixture();
        wire.Image(Url, url);
        var client = wire.Client(QwenImage);
        var error = await Assert.ThrowsAsync<CreativeException>(() => client.GenerateAsync(new("x", Count: 2)));
        Assert.DoesNotContain("private", error.ToString());
        Assert.Empty(wire.Downloads);
        Assert.Single(wire.Api);
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("gateway")]
    [InlineData("html")]
    [InlineData("malformed")]
    [InlineData("error")]
    [InlineData("duplicate")]
    [InlineData("encoding")]
    [InlineData("unsafe-length")]
    [InlineData("truncated")]
    [InlineData("unavailable")]
    public async Task FailuresNeverRetryAChargeOrRevealDiagnostics(string scenario)
    {
        using var wire = new Fixture();
        wire.Responses.Enqueue(_ =>
        {
            if (scenario == "unavailable")
                throw new HttpRequestException("private url and bearer");
            var result = scenario switch
            {
                "redirect" => Reply("private", HttpStatusCode.TemporaryRedirect),
                "gateway" => Reply("private", HttpStatusCode.BadGateway),
                "html" => new HttpResponseMessage { Content = new StringContent("private", Encoding.UTF8, "text/html") },
                "malformed" => Reply("{private"),
                "error" => Reply("""{"error":{"message":"private"}}"""),
                "duplicate" => Reply("""{"data":[],"data":[{"b64_json":"private"}]}"""),
                _ => Reply("{}")
            };
            result.Headers.Location = new Uri(Url);
            if (scenario == "encoding") result.Content.Headers.ContentEncoding.Add("gzip");
            if (scenario == "unsafe-length") result.Content.Headers.ContentLength = long.MaxValue;
            if (scenario == "truncated") result.Content.Headers.ContentLength = 123;
            return Task.FromResult(result);
        });
        var error = await Assert.ThrowsAsync<CreativeException>(() => wire.Client(GptImage2).GenerateAsync(new("private prompt")));
        Assert.DoesNotContain("private", error.ToString());
        Assert.Single(wire.Api);
        Assert.Empty(wire.Downloads);
    }

    [Theory]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"data":[{},{}]}""")]
    [InlineData("""{"data":[{"url":"https://other.example.test/item"}]}""")]
    [InlineData("""{"data":[{"b64_json":"private-not-valid"}]}""")]
    [InlineData("""{"data":[{"b64_json":false}]}""")]
    [InlineData("""{"data":[{"b64_json":"U3ZnaHRtbA=="}]}""")]
    public async Task InvalidInlineResultsNeverFallBackToFetchingOtherUrls(string json)
    {
        using var wire = new Fixture();
        wire.Json(json);
        await Assert.ThrowsAsync<CreativeException>(() => wire.Client(GptImage2).GenerateAsync(new("x")));
        Assert.Empty(wire.Downloads);
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("error")]
    [InlineData("large")]
    [InlineData("encoding")]
    [InlineData("type")]
    [InlineData("signature")]
    public async Task InvalidDownloadsNeverReturnAPartialResult(string scenario)
    {
        using var wire = new Fixture();
        wire.Image(Url, "https://other.example.test/item");
        wire.Media(Jpeg, "image/jpeg");
        wire.Files.Enqueue(_ =>
        {
            var response = new HttpResponseMessage { Content = new ByteArrayContent(scenario == "signature" ? [1] : Png) };
            response.Content.Headers.ContentType = new(scenario == "type" ? "image/jpeg" : "image/png");
            response.Headers.Location = new Uri(Url);
            if (scenario == "redirect") response.StatusCode = HttpStatusCode.Redirect;
            if (scenario == "error") response.StatusCode = HttpStatusCode.Forbidden;
            if (scenario == "large") response.Content.Headers.ContentLength = CreativeAsset.ImageLimit + 1;
            if (scenario == "encoding") response.Content.Headers.ContentEncoding.Add("br");
            return Task.FromResult(response);
        });
        var error = await Assert.ThrowsAsync<CreativeException>(() => wire.Client(QwenImage).GenerateAsync(new("test", Count: 2)));
        Assert.DoesNotContain("private", error.ToString());
        Assert.Equal(2, wire.Downloads.Count);
        Assert.All(wire.Downloads, request => Assert.Null(request.Auth));
    }
}
