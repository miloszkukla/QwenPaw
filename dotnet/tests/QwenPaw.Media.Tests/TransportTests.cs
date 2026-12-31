using System.Net;
using System.Net.Sockets;
using System.Text;
using static QwenPaw.Media.Tests.ServiceFixture;

namespace QwenPaw.Media.Tests;

public sealed class TransportTests
{
    private static readonly EmbeddingOptions Options = new(EmbeddingBackend.OpenAI, Root, "memory-model", 2, Variable);

    [Theory]
    [InlineData("http://models.invalid")]
    [InlineData("file:///cache/model")]
    [InlineData("https://user:password@models.invalid")]
    [InlineData("https://models.invalid?api_key=no")]
    [InlineData("https://models.invalid#secret")]
    [InlineData("https://models.invalid\n")]
    [InlineData("models.invalid")]
    public void RefusesAmbiguousOrInsecureEndpoints(string url)
    {
        Assert.Throws<ArgumentException>(() => new EmbeddingClient(Options with { BaseUrl = url }));
        Assert.Throws<ArgumentException>(() => new TranscriptionClient(new TranscriptionOptions(url, "speech")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("a\r\nsecret: no")]
    public async Task MissingOrInvalidCredentialsPreventTransmission(string? credential)
    {
        using var fixture = new ServiceFixture("{}", credential: credential);
        var client = new EmbeddingClient(Options, fixture.Transport);
        var check = await client.CheckAsync();
        Assert.False(check.Success);
        Assert.Null(check.ActualDimensions);
        Assert.Contains("key", check.Message);
        Assert.Equal(0, fixture.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task DoesNotEchoHttpErrorsOrReplayPrivateRequests(HttpStatusCode status)
    {
        using var fixture = new ServiceFixture(Credential, status);
        var error = await Assert.ThrowsAsync<MediaException>(() => new EmbeddingClient(Options, fixture.Transport)
            .EmbedAsync("private note"));
        Assert.Contains(((int)status).ToString(), error.Message);
        Assert.DoesNotContain(Credential, error.ToString());
        Assert.DoesNotContain("private note", error.ToString());
        Assert.Equal(1, fixture.Requests);
    }

    [Fact]
    public async Task TransportExceptionDetailsDoNotEscape()
    {
        using var fixture = new ServiceFixture((_, _) => throw new HttpRequestException(Credential));
        var error = await Assert.ThrowsAsync<MediaException>(() => new EmbeddingClient(Options, fixture.Transport)
            .EmbedAsync("private note"));
        Assert.DoesNotContain(Credential, error.ToString());
    }

    [Fact]
    public async Task ContentAndStreamingLimitsAreEnforced()
    {
        using var fixture = new ServiceFixture(new string('x', 2 * 1024 * 1024 + 1));
        var check = await new EmbeddingClient(Options, fixture.Transport).CheckAsync();
        Assert.False(check.Success);
        Assert.Contains("oversized", check.Message);
        using var stream = new MemoryStream(new byte[64]);
        await Assert.ThrowsAsync<MediaException>(() => MediaTransport.ReadAsync(stream, 63, CancellationToken.None));
    }

    [Fact]
    public async Task CallerCancellationReachesTransportWithoutBeingConvertedToTimeout()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new ServiceFixture(async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Json("{}");
        });
        using var cancellation = new CancellationTokenSource();
        var client = new EmbeddingClient(Options, fixture.Transport);
        var task = client.CheckAsync(cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.EmbedAsync("again", cancellation.Token));
        Assert.Equal(1, fixture.Requests);
    }

    [Fact]
    public async Task TranscriptionTimeoutCancelsAStalledUpload()
    {
        using var fixture = new ServiceFixture(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return Json("{}");
        });
        var client = new TranscriptionClient(new TranscriptionOptions(Root, "speech", TimeoutSeconds: 1), fixture.Transport);
        await Assert.ThrowsAsync<TimeoutException>(() => client.TranscribeAsync(new("a.wav", "audio/wav", "AA==")));
        Assert.Equal(1, fixture.Requests);
    }

    [Fact]
    public async Task ProductionTransportDoesNotFollowRedirects()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string url = "http://" + listener.LocalEndpoint;
        var client = new EmbeddingClient(Options with { BaseUrl = url, KeyVariable = null });
        var task = client.EmbedAsync("private note", timeout.Token);
        using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        Assert.Equal("POST /v1/embeddings HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 307 Temporary Redirect\r\nLocation: " + url +
            "/other\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), timeout.Token);
        var failure = await Assert.ThrowsAsync<MediaException>(() => task);
        Assert.Contains("307", failure.Message);
        Assert.False(listener.Pending());
    }
}
