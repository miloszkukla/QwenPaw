using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Decisions;

namespace QwenPaw.Local.Tests;

public sealed class PiccoloTransportTests
{
    private sealed record Exchange(string StartLine, Dictionary<string, string> Headers, JsonElement Body);
    private sealed record Reply(string Status, string Content, string Media = "application/json", string ExtraHeaders = "",
        TaskCompletionSource? Stall = null, bool Chunked = false);

    private sealed class Endpoint : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
        internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        internal string Url => "http://127.0.0.1:" + Port;
        internal bool Pending => _listener.Pending();

        internal Endpoint() => _listener.Start();

        internal async Task<Exchange> ServeAsync(Func<JsonElement, Reply> respond)
        {
            var token = _stop.Token;
            using var socket = await _listener.AcceptTcpClientAsync(token);
            await using var stream = socket.GetStream();
            byte[] data = new byte[144 * 1024];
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
            int size = int.Parse(headers.GetValueOrDefault("Content-Length", "0"), System.Globalization.CultureInfo.InvariantCulture);
            int remaining = end + 4 + size - length;
            if (remaining > 0)
                await stream.ReadExactlyAsync(data.AsMemory(length, remaining), token);
            var body = size == 0 ? default : JsonElement.Parse(data.AsSpan(end + 4, size));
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
                if (response.Stall != null)
                {
                    response.Stall.TrySetResult();
                    _ = await stream.ReadAsync(data, token);
                }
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

    private const string Models =
        """{"data":[{"id":"agentscope-ai/Piccolo-4B-Q4_K_M","architecture":{"output_modalities":["decisions"]}}]}""";
    private const string Body =
        """{"model":"agentscope-ai/Piccolo-4B-Q4_K_M","state":{},"questions":{"one":{"type":"noul","instructions":"Needed?"}}}""";
    private static readonly byte[] Request = Encoding.UTF8.GetBytes(Body);

    [Theory]
    [InlineData("wrong-alias")]
    [InlineData("chat")]
    [InlineData("mixed")]
    [InlineData("no-architecture")]
    [InlineData("truncated")]
    [InlineData("duplicate")]
    public async Task DiscoveryRejectsChatOnlyOrAmbiguousServers(string scenario)
    {
        using var endpoint = new Endpoint();
        string content = scenario switch
        {
            "wrong-alias" => Models.Replace("Piccolo", "Other"),
            "chat" => Models.Replace("decisions", "text"),
            "mixed" => Models.Replace("decisions", "text\",\"decisions"),
            "no-architecture" => Models.Replace("architecture", "none"),
            "duplicate" => Models.Replace("\"id\":", "\"id\":\"other\",\"id\":"),
            _ => "{"
        };
        var served = endpoint.ServeAsync(_ => new("200 OK", content));
        using var transport = new PiccoloTransport(endpoint.Port, "fixture");
        await Assert.ThrowsAsync<InvalidDataException>(() => transport.VerifyAsync(default));
        var request = await served;
        Assert.Equal("GET /v1/models HTTP/1.1", request.StartLine);
        Assert.Equal("Bearer fixture", request.Headers["Authorization"]);
    }

    [Theory]
    [InlineData("noul")]
    [InlineData("choice")]
    public async Task FixedEndpointAcceptsDecisionQuestionsAndReadsChunkedJson(string type)
    {
        using var endpoint = new Endpoint();
        using var transport = new PiccoloTransport(endpoint.Port, "fixture");
        var served = endpoint.ServeAsync(_ => new("200 OK", "{\"answers\":{}}", Chunked: true));
        string input = type == "choice" ? Body.Replace("\"noul\"", "\"choice\",\"criteria\":{\"yes\":\"safe\"}") : Body;
        var response = await transport.SendAsync(Encoding.UTF8.GetBytes(input), default);
        Assert.Equal("{\"answers\":{}}", Encoding.UTF8.GetString(response));
        var request = await served;
        Assert.Equal("POST /v1/systemone HTTP/1.1", request.StartLine);
        Assert.Equal(input, request.Body.GetRawText());
        Assert.Equal("Bearer fixture", request.Headers["Authorization"]);
        Assert.Equal("application/json", request.Headers["Content-Type"]);
        Assert.False(request.Headers.ContainsKey("Content-Encoding"));
        Assert.False(request.Headers.ContainsKey("Cookie"));
    }

    [Fact]
    public async Task MisroutedOrMalformedRequestsNeverOpenASocket()
    {
        using var endpoint = new Endpoint();
        using var transport = new PiccoloTransport(endpoint.Port, "fixture");
        foreach (string invalid in new[]
        {
            "", "{", "[]", "{}", Body.Replace("Piccolo", "chat"), Body.Replace("\"state\":{}", "\"state\":[]"),
            Body.Replace("\"state\":{}", "\"state\":{},\"state\":{}"),
            Body.Replace("\"state\":{}", "\"state\":{},\"url\":\"other\""),
            Body.Replace("questions", "messages"), Body.Replace("noul", "text"), Body.Replace("Needed?", ""),
            Body.Replace("Needed?", new string('x', 128 * 1024))
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => transport.SendAsync(Encoding.UTF8.GetBytes(invalid), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.SendAsync(Request, new(true)));
        Assert.False(endpoint.Pending);
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("encoded")]
    [InlineData("media")]
    [InlineData("oversized")]
    [InlineData("chunked")]
    [InlineData("empty")]
    [InlineData("loading")]
    public async Task InvalidResponsesFailClosedAndNeverForwardSecrets(string scenario)
    {
        using var endpoint = new Endpoint();
        using var destination = new Endpoint();
        using var transport = new PiccoloTransport(endpoint.Port, "private-key");
        var served = endpoint.ServeAsync(_ => scenario switch
        {
            "redirect" => new("307 Temporary Redirect", "private body", ExtraHeaders: "Location: " + destination.Url + "\r\n"),
            "encoded" => new("200 OK", "private body", ExtraHeaders: "Content-Encoding: gzip\r\n"),
            "media" => new("200 OK", "private body", "text/html"),
            "empty" => new("200 OK", ""),
            "loading" => new("503 Service Unavailable", "private body"),
            _ => new("200 OK", "private body" + new string('x', 65536), Chunked: scenario == "chunked")
        });
        var error = await Record.ExceptionAsync(() => transport.SendAsync(Request, default));
        Assert.True(error is IOException or InvalidDataException);
        Assert.DoesNotContain("private", error.ToString());
        await served;
        Assert.False(destination.Pending);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationOrDisposalClosesAnIncompleteResponse(bool dispose)
    {
        using var endpoint = new Endpoint();
        using var transport = new PiccoloTransport(endpoint.Port, "fixture");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var stall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var served = endpoint.ServeAsync(_ => new("200 OK", "{}", Stall: stall));
        var pending = transport.SendAsync(Request, stop.Token);
        await stall.Task.WaitAsync(stop.Token);
        if (dispose)
        {
            transport.Dispose();
            var error = await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(pending.IsCompleted);
            Assert.True(error is TimeoutException or IOException);
        }
        else
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        await served.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static string Launcher(Endpoint endpoint) =>
        $$"""
        #!/bin/sh
        test -n "$LLAMA_API_KEY" || exit 1
        printf '%s\n' "$@" > ../args
        printf '%s' "$$" > ../pid
        echo 'listening on {{endpoint.Url}}'
        exec /bin/sleep 60
        """;

    private static async Task<string?> HandshakeAsync(Endpoint endpoint, bool anonymousAccess = false, bool chat = false)
    {
        var health = await endpoint.ServeAsync(_ => new("200 OK", "{}"));
        Assert.Equal("GET /v1/health HTTP/1.1", health.StartLine);
        Assert.False(health.Headers.ContainsKey("Authorization"));
        var denied = await endpoint.ServeAsync(_ => new(anonymousAccess ? "200 OK" : "401 Unauthorized", "{}"));
        Assert.Equal("GET /v1/models HTTP/1.1", denied.StartLine);
        Assert.False(denied.Headers.ContainsKey("Authorization"));
        if (anonymousAccess)
            return null;
        var models = await endpoint.ServeAsync(_ => new("200 OK", chat ? Models.Replace("decisions", "text") : Models));
        Assert.Equal("GET /v1/models HTTP/1.1", models.StartLine);
        return models.Headers["Authorization"];
    }

    [Theory]
    [InlineData(2048)]
    [InlineData(8192)]
    public async Task ChildUsesPrivateCredentialsAndFullAttentionBatches(int context)
    {
        if (OperatingSystem.IsWindows())
            return;
        using var endpoint = new Endpoint();
        using var fixture = new PiccoloFixture(Launcher(endpoint));
        var files = await fixture.Installer.InstallAsync();
        var handshake = HandshakeAsync(endpoint);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = await PiccoloServer.StartVerifiedAsync(files, fixture.Release, 2, timeout.Token, context);
        await using (server)
        {
            Assert.True(server.IsRunning);
            var auth = await handshake;
            Assert.True(auth is { Length: 71 } && auth.StartsWith("Bearer ", StringComparison.Ordinal));
            var args = await File.ReadAllLinesAsync(Path.Combine(fixture.Root, "args"), timeout.Token);
            Assert.DoesNotContain(args, arg => arg.Contains(auth[7..], StringComparison.Ordinal));
            Assert.False(auth[7..] == Environment.GetEnvironmentVariable("LLAMA_API_KEY"));
            string Value(string key) => args[Array.IndexOf(args, key) + 1];
            Assert.Equal("127.0.0.1", Value("--host"));
            Assert.Equal("0", Value("--port"));
            Assert.Equal(PiccoloServer.Model, Value("--alias"));
            Assert.Equal("1", Value("--parallel"));
            Assert.Equal("0", Value("--cache-ram"));
            Assert.Equal("2", Value("--threads"));
            Assert.Equal("2", Value("--threads-batch"));
            Assert.Equal(OperatingSystem.IsMacOS() ? "auto" : "0", Value("--gpu-layers"));
            foreach (string flag in new[] { "--ctx-size", "--batch-size", "--ubatch-size" })
                Assert.Equal(context.ToString(), Value(flag));
            foreach (string flag in new[] { "--no-context-shift", "--no-cache-prompt", "--offline", "--no-warmup", "--no-webui", "--no-agent" })
                Assert.Contains(flag, args);
            Assert.DoesNotContain("--jinja", args);
            Assert.DoesNotContain("--reasoning", args);
            var served = endpoint.ServeAsync(_ => new("200 OK", "{}"));
            Assert.Equal("{}"u8.ToArray(), await server.SendAsync(Request, timeout.Token));
            var exchange = await served;
            Assert.True(exchange.Headers["Authorization"] == auth);
            Assert.Equal("POST /v1/systemone HTTP/1.1", exchange.StartLine);
        }
        await server.DisposeAsync();
        Assert.False(server.IsRunning);
        Assert.Throws<ObjectDisposedException>(() => { _ = server.SendAsync(Request); });
        Assert.False(endpoint.Pending);
    }

    [Fact]
    public async Task ManagedCallbackReviewsAndCompactsWithoutOverridingApprovalOrExposingArguments()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var endpoint = new Endpoint();
        using var fixture = new PiccoloFixture(Launcher(endpoint));
        var files = await fixture.Installer.InstallAsync();
        var handshake = HandshakeAsync(endpoint);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = await PiccoloServer.StartVerifiedAsync(files, fixture.Release, 2, timeout.Token);
        var auth = await handshake;
        using var decisions = new DecisionClient(new(PiccoloServer.Model, ReviewEnabled: true, CompactionEnabled: true,
            ReviewTimeoutSeconds: 300, CompactionTimeoutSeconds: 300, PreserveRecentMessages: 0), server.SendAsync);

        var reviewReply = endpoint.ServeAsync(_ => new("200 OK", """
            {
                "model":"agentscope-ai/Piccolo-4B-Q4_K_M",
                "answers":{
                    "impact":{"type":"choice","choice":"routine","confidence":0.99,
                        "probabilities":{"read_only":0,"routine":1,"risky":0,"unclear":0}},
                    "destructive":{"type":"noul","noul":0.01},
                    "secret_exposure":{"type":"noul","noul":0.01},
                    "privilege_change":{"type":"noul","noul":0.01}
                },
                "usage":{"input_tokens":36,"output_tokens":0}
            }
            """));
        var review = await decisions.ReviewAsync(new("a", "write_file",
            """{"file_path":"notes.md","content":"private contents"}"""), true, timeout.Token);
        Assert.Equal(DecisionStatus.Completed, review.Status);
        Assert.True(review.LowRisk);
        Assert.True(review.RequiresApproval);
        var risk = await reviewReply;
        Assert.True(risk.Headers["Authorization"] == auth);
        Assert.DoesNotContain("private contents", risk.Body.GetRawText());

        var selectionReply = endpoint.ServeAsync(body =>
        {
            var id = body.GetProperty("questions").EnumerateObject().Single().Name;
            return new("200 OK", JsonSerializer.Serialize(new
            {
                model = PiccoloServer.Model,
                answers = new Dictionary<string, object> { [id] = new { type = "noul", noul = .01 } },
                usage = new { input_tokens = 50, output_tokens = 0 }
            }));
        });
        var selection = await decisions.SelectAsync(
        [
            new(Role.User, "Read notes"),
            new(Role.Assistant, "", [new("b", "read_file", """{"file_path":"private-path.md"}""")]),
            new(Role.Tool, new string('x', 1000), ToolCallId: "b", ToolName: "read_file"),
            new(Role.User, "Summarize")
        ], new Dictionary<string, string> { ["b"] = "recover-b" }, timeout.Token);
        Assert.Equal(DecisionStatus.Completed, selection.Status);
        Assert.Equal("b", Assert.Single(selection.Previews).CallId);
        var evidence = await selectionReply;
        Assert.True(evidence.Headers["Authorization"] == auth);
        Assert.DoesNotContain("private-path", evidence.Body.GetRawText());
        Assert.DoesNotContain("recover-b", evidence.Body.GetRawText());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedLaunchChecksTerminateTheChild(bool anonymous)
    {
        if (OperatingSystem.IsWindows())
            return;
        using var endpoint = new Endpoint();
        using var fixture = new PiccoloFixture(Launcher(endpoint));
        var files = await fixture.Installer.InstallAsync();
        var handshake = HandshakeAsync(endpoint, anonymous, chat: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pending = PiccoloServer.StartVerifiedAsync(files, fixture.Release, cancellationToken: timeout.Token);
        if (anonymous)
            await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => pending);
        _ = await handshake;
        var pid = int.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Root, "pid")));
        try
        {
            using var child = System.Diagnostics.Process.GetProcessById(pid);
            Assert.True(child.HasExited);
        }
        catch (ArgumentException) { }
        Assert.False(endpoint.Pending);
    }
}
