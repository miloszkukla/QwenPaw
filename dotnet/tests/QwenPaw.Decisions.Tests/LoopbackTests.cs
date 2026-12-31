using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Decisions.Tests;

public sealed class LoopbackTests : DecisionFixture
{
    private sealed record Exchange(string StartLine, Dictionary<string, string> Headers, JsonElement Body);
    private sealed record Reply(string Status, string Content, string Media = "application/json", string ExtraHeaders = "",
        bool Stall = false, bool Chunked = false);

    private sealed class Endpoint : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
        internal string Url => "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
        internal bool Pending => _listener.Pending();

        internal Endpoint() => _listener.Start();

        internal async Task<Exchange> ServeAsync(Func<JsonElement, Reply> respond)
        {
            var token = _stop.Token;
            using var socket = await _listener.AcceptTcpClientAsync(token);
            await using var stream = socket.GetStream();
            byte[] data = new byte[16384];
            int length = 0, end = -1;
            while (end == -1)
            {
                int read = await stream.ReadAsync(data.AsMemory(length), token);
                if (read == 0)
                    throw new EndOfStreamException();
                length += read;
                end = data.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            }
            string[] lines = Encoding.ASCII.GetString(data, 0, end).Split("\r\n");
            var headers = lines.Skip(1).Select(line => line.Split(':', 2))
                .ToDictionary(parts => parts[0], parts => parts[1].Trim(), StringComparer.OrdinalIgnoreCase);
            int size = int.Parse(headers["Content-Length"], System.Globalization.CultureInfo.InvariantCulture);
            int remaining = end + 4 + size - length;
            if (remaining > 0)
                await stream.ReadExactlyAsync(data.AsMemory(length, remaining), token);
            var body = JsonElement.Parse(data.AsSpan(end + 4, size));
            var response = respond(body);
            string framing = response.Chunked ? "Transfer-Encoding: chunked" :
                $"Content-Length: {Encoding.UTF8.GetByteCount(response.Content)}";
            string head = $"HTTP/1.1 {response.Status}\r\nContent-Type: {response.Media}\r\n{framing}\r\n" +
                $"{response.ExtraHeaders}Connection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), token);
            string payload = response.Chunked ?
                $"{Encoding.UTF8.GetByteCount(response.Content):X}\r\n{response.Content}\r\n0\r\n\r\n" : response.Content;
            try
            {
                if (response.Stall)
                    _ = await stream.ReadAsync(data, token);
                else
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(payload), token);
            }
            catch (IOException) { }
            return new(lines[0], headers, body);
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("/", true)]
    [InlineData("/v1", true)]
    [InlineData("/v1/", false)]
    [InlineData("/v1/systemone", true)]
    public async Task ReviewsUseUncompressedSystemOneAndCredentialsFromANamedVariable(string path, bool hostname)
    {
        using var endpoint = new Endpoint();
        string url = hostname ? endpoint.Url.Replace("127.0.0.1", "localhost") : endpoint.Url;
        string env = "PAW_DECISION_FIXTURE_" + Guid.NewGuid().ToString("N");
        string key = "temporary-fixture-" + Guid.NewGuid().ToString("N");
        try
        {
            using var client = new DecisionClient(Enabled with { BaseUrl = url + path, KeyVariable = env });
            Assert.Equal(DecisionStatus.Unavailable, (await client.ReviewAsync(Write(), false)).Status);
            Assert.False(endpoint.Pending);
            var served = endpoint.ServeAsync(body => new("200 OK", Valid(body).ToJsonString()));
            Environment.SetEnvironmentVariable(env, key);
            var review = await client.ReviewAsync(Write(), true);
            Assert.Equal(DecisionStatus.Completed, review.Status);
            Assert.True(review.RequiresApproval);
            var exchange = await served;
            Assert.Equal("POST /v1/systemone HTTP/1.1", exchange.StartLine);
            Assert.Equal("application/json", exchange.Headers["Content-Type"]);
            Assert.Equal("Bearer " + key, exchange.Headers["Authorization"]);
            Assert.False(exchange.Headers.ContainsKey("Content-Encoding"));
            Assert.False(exchange.Headers.ContainsKey("Cookie"));
            Assert.DoesNotContain(key, exchange.Body.GetRawText());
            Assert.DoesNotContain("private-value", exchange.Body.GetRawText());
            Assert.DoesNotContain(key, JsonSerializer.Serialize(client.Options));
        }
        finally { Environment.SetEnvironmentVariable(env, null); }
    }

    [Fact]
    public async Task ProjectedEvidenceUsesTheLocalCredentialAndAnUncompressedChunkedResponse()
    {
        using var endpoint = new Endpoint();
        var served = endpoint.ServeAsync(body => new("200 OK", Valid(body).ToJsonString(), Chunked: true));
        using var client = new DecisionClient(Enabled with { BaseUrl = endpoint.Url });
        var result = await client.SelectAsync(History(), Refs("a"));
        Assert.Single(result.Previews);
        var exchange = await served;
        Assert.Equal("Bearer local", exchange.Headers["Authorization"]);
        Assert.False(exchange.Headers.ContainsKey("Content-Encoding"));
        Assert.DoesNotContain("private-input", exchange.Body.GetRawText());
    }

    [Fact]
    public async Task RedirectsCannotForwardTheReviewToAnotherListener()
    {
        using var original = new Endpoint();
        using var second = new Endpoint();
        var served = original.ServeAsync(_ => new("307 Temporary Redirect", "private body",
            ExtraHeaders: "Location: " + second.Url + "/v1/systemone\r\n"));
        using var client = new DecisionClient(Enabled with { BaseUrl = original.Url });
        var result = await client.ReviewAsync(Write(), false);
        await served;
        Assert.Equal(DecisionStatus.Unavailable, result.Status);
        Assert.True(result.RequiresApproval);
        Assert.False(second.Pending);
        Assert.DoesNotContain("private body", result.Reason);
    }

    [Theory]
    [InlineData("loading", DecisionStatus.Unavailable)]
    [InlineData("syntax", DecisionStatus.InvalidResponse)]
    [InlineData("encoding", DecisionStatus.InvalidResponse)]
    [InlineData("media", DecisionStatus.InvalidResponse)]
    [InlineData("length", DecisionStatus.InvalidResponse)]
    [InlineData("chunked", DecisionStatus.InvalidResponse)]
    [InlineData("stall", DecisionStatus.TimedOut)]
    public async Task UnexpectedHttpResponsesRequireApproval(string scenario, DecisionStatus expected)
    {
        using var endpoint = new Endpoint();
        var served = endpoint.ServeAsync(body =>
        {
            string valid = Valid(body).ToJsonString();
            return scenario switch
            {
                "loading" => new("503 Service Unavailable", "private diagnostic"),
                "syntax" => new("200 OK", "private diagnostic"),
                "encoding" => new("200 OK", valid, ExtraHeaders: "Content-Encoding: zstd\r\n"),
                "media" => new("200 OK", valid, "text/plain"),
                "stall" => new("200 OK", valid, Stall: true),
                _ => new("200 OK", valid + new string(' ', 65536), Chunked: scenario == "chunked")
            };
        });
        using var client = new DecisionClient(Enabled with
        {
            BaseUrl = endpoint.Url, ReviewTimeoutSeconds = scenario == "stall" ? 2 : 15
        });
        var result = await client.ReviewAsync(Write(), false);
        Assert.Equal(expected, result.Status);
        Assert.True(result.RequiresApproval);
        Assert.DoesNotContain("private diagnostic", result.Reason);
        await served;
        Assert.False(endpoint.Pending);
    }

    [Theory]
    [InlineData("https://example.org/v1")]
    [InlineData("http://127.0.0.1.other/")]
    [InlineData("http://user:pass@127.0.0.1/")]
    [InlineData("http://127.0.0.1:8080/v1?api_key=private")]
    [InlineData("http://127.0.0.1:8080/v1#private")]
    [InlineData("http://127.0.0.1/v2")]
    [InlineData("http://127.0.0.1/../v1")]
    [InlineData("http://127.0.0.1:0/")]
    [InlineData("http://127.0.0.1:65536/v1")]
    [InlineData("http://127.1/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    [InlineData("file:///private/")]
    [InlineData("http://localhost.example.org")]
    [InlineData("http://localhost\\@example.org/")]
    public void RestrictedEndpointsAreRejectedBeforeOpeningAnySocket(string url)
    {
        var error = Assert.Throws<ArgumentException>(() => new DecisionClient(Enabled with { BaseUrl = url }));
        Assert.DoesNotContain("private", error.Message);
    }

    [Fact]
    public void Ipv6AndHttpsLoopbackAreValidExplicitConfigurations()
    {
        using var client = new DecisionClient(Enabled with { BaseUrl = "https://[::1]:8443/v1" });
        Assert.Equal("https://[::1]:8443/v1", client.Options.BaseUrl);
    }
}
