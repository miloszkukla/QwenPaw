using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QwenPaw.RemoteAccess.Tests;

internal sealed class SyntheticPlatform : IDisposable
{
    internal static readonly Uri Origin = new("https://platform.example/");
    internal static readonly Uri Relay = new("wss://relay.example/");
    internal static readonly Uri Callback = new("http://127.0.0.1:8123/");
    internal readonly Guid Node = Guid.NewGuid(), Request = Guid.NewGuid();
    internal readonly string LoginToken = Guid.NewGuid().ToString("N"), Refresh = Guid.NewGuid().ToString("N");
    internal readonly string Credential = Guid.NewGuid().ToString("N"), Ticket = Guid.NewGuid().ToString("N");
    internal readonly string Enrollment = Guid.NewGuid().ToString("N"), MobileTicket = Guid.NewGuid().ToString("N");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-remote-");
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    internal string DirectoryPath => Path.Combine(_root.FullName, "private");
    internal string FilePath => Path.Combine(DirectoryPath, "binding.bin");
    internal readonly List<string> Calls = [];
    internal readonly FakeClock Clock = new();
    internal string Account = "account-A", PhoneStatus = "claimed", RelayEndpoint = "wss://relay.example/node";
    internal bool Existing, RejectRegistration, Redirect, UnconfirmedDelete, ExchangeOnApproval;
    internal int Connections, TicketRequests, Approvals;
    internal Func<CancellationToken, Task>? BeforeTicket;
    internal Action? BeforeRegister;
    internal RelayPeer? Peer;
    internal string? ExpectedChallenge;
    internal string? RedirectUri;

    internal sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _time = DateTimeOffset.FromUnixTimeSeconds(1760000000);
        public override DateTimeOffset GetUtcNow() => _time;
        public override long GetTimestamp() => _time.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(int seconds) => _time = _time.AddSeconds(seconds);
    }

    internal RemoteAccessClient Open() =>
        new(Origin, Relay, DirectoryPath, "owner", _key, Clock, new Handler(this), ConnectAsync);

    internal async Task<(string Nonce, string State)> BeginAsync(RemoteAccessClient client, CancellationToken ct)
    {
        var pending = await client.BeginEnrollmentAsync("local", Callback, ct);
        var url = pending.AuthorizationUrl;
        Assert.Equal("https://platform.example/cli/login", url.GetLeftPart(UriPartial.Path));
        var values = url.Query[1..].Split('&').Select(x => x.Split('=', 2))
            .ToDictionary(x => x[0], x => Uri.UnescapeDataString(x[1]));
        Assert.Equal("qwenpaw-console", values["client_id"]);
        Assert.Equal("code", values["response_type"]);
        Assert.Equal("platform:control", values["scope"]);
        Assert.Equal("S256", values["code_challenge_method"]);
        ExpectedChallenge = values["code_challenge"];
        RedirectUri = values["redirect_uri"];
        Assert.StartsWith("http://127.0.0.1:8123/callback/", RedirectUri);
        Assert.DoesNotContain(values["state"], pending.ToString());
        Assert.DoesNotContain(values["state"], JsonSerializer.Serialize(pending));
        return (RedirectUri.Split('/')[^1], values["state"]);
    }

    internal async Task<RemoteAccessStatus> EnrollAsync(RemoteAccessClient client, CancellationToken ct)
    {
        var (nonce, state) = await BeginAsync(client, ct);
        return await client.CompleteEnrollmentAsync(nonce, state, "code", ct);
    }

    private Task<WebSocket> ConnectAsync(ConnectTicket ticket, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Assert.Equal(RelayEndpoint, ticket.Endpoint.AbsoluteUri);
        Assert.Equal(Ticket, ticket.Token);
        Proof(ticket.Proof, "GET", ticket.Endpoint, Ticket, "one-use");
        Assert.DoesNotContain(ticket.Token, ticket.ToString());
        Connections++;
        return Task.FromResult<WebSocket>(Peer ??= new RelayPeer());
    }

    private static void Proof(string proof, string method, Uri url, string credential, string nonce)
    {
        var parts = proof.Split('.');
        Assert.Equal(3, parts.Length);
        using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
        Assert.Equal("EdDSA", header.RootElement.GetProperty("alg").GetString());
        using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        Assert.Equal(method, claims.RootElement.GetProperty("htm").GetString());
        Assert.Equal(url.AbsoluteUri, claims.RootElement.GetProperty("htu").GetString());
        Assert.Equal(nonce, claims.RootElement.GetProperty("nonce").GetString());
        Assert.Equal(Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(credential))),
            claims.RootElement.GetProperty("ath").GetString());
        Assert.Equal(64, Base64Url.DecodeFromChars(parts[2]).Length);
    }

    private sealed class Handler(SyntheticPlatform fixture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            fixture.RespondAsync(request, ct);
    }

    private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!;
        Assert.Equal(Origin.Authority, url.Authority);
        Assert.Equal("https", url.Scheme);
        Assert.Empty(url.Query);
        string path = url.AbsolutePath;
        Calls.Add($"{request.Method} {path}");
        JsonElement body = request.Content == null ? default :
            await request.Content.ReadFromJsonAsync<JsonElement>(ct);
        static HttpResponseMessage Ok(object content) => new(HttpStatusCode.OK) { Content = JsonContent.Create(content) };
        static HttpResponseMessage Data(object content) => Ok(new { data = content });
        if (Redirect)
            return new HttpResponseMessage(HttpStatusCode.Found)
            {
                Content = new StringContent(LoginToken), Headers = { Location = new Uri("https://other.invalid/") }
            };
        string? auth = request.Headers.Authorization?.ToString();
        if (path.StartsWith("/api/cli/v1/oauth/", StringComparison.Ordinal))
        {
            Assert.Null(auth);
            Assert.False(request.Headers.Contains("DPoP"));
            if (path.EndsWith("/revoke", StringComparison.Ordinal))
            {
                Assert.Equal(Refresh, body.GetProperty("token").GetString());
                return Ok(new { });
            }
            if (path.EndsWith("/token", StringComparison.Ordinal))
            {
                Assert.Equal("code", body.GetProperty("code").GetString());
                Assert.Equal(RedirectUri, body.GetProperty("redirect_uri").GetString());
                var verifier = body.GetProperty("code_verifier").GetString()!;
                Assert.Equal(ExpectedChallenge, Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
            }
            else Assert.Equal(Refresh, body.GetProperty("refresh_token").GetString());
            return Ok(new { access_token = LoginToken, refresh_token = Refresh, expires_in = 120,
                user = new { id = Account, display_name = "test" } });
        }
        if (path == RemotePlatform.Nodes)
        {
            Assert.Equal("RelayEnrollment " + Enrollment, auth);
            Proof(Assert.Single(request.Headers.GetValues("DPoP")), "POST", url, Enrollment, "enroll");
            BeforeRegister?.Invoke();
            if (RejectRegistration) throw new HttpRequestException(Credential);
            var node = new { id = Node, credential_generation = 3, qwenpaw_id = body.GetProperty("qwenpaw_id"),
                public_key_thumbprint = _thumbprint };
            return Existing ? Data(new { node }) :
                Data(new { node, node_credential = Credential, dpop_nonce = "nonce-0" });
        }
        if (path == RemotePlatform.Tickets)
        {
            Assert.Equal("RelayNode " + Credential, auth);
            Proof(Assert.Single(request.Headers.GetValues("DPoP")), "POST", url, Credential, $"nonce-{TicketRequests}");
            TicketRequests++;
            if (BeforeTicket != null) await BeforeTicket(ct);
            return Data(new { role = "node", connect_ticket = Ticket, dpop_nonce = "one-use", expires_in = 30,
                websocket_url = RelayEndpoint, next_credential_dpop_nonce = $"nonce-{TicketRequests}" });
        }
        Assert.Equal("Bearer " + LoginToken, auth);
        Assert.False(request.Headers.Contains("DPoP"));
        if (path == RemotePlatform.Enrollments)
        {
            var jwk = body.GetProperty("public_key_jwk");
            _thumbprint = Base64Url.EncodeToString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(jwk)));
            Assert.Equal(1, body.GetProperty("protocol_version").GetInt32());
            Assert.Equal("Ed25519", jwk.GetProperty("crv").GetString());
            Assert.Equal(3, jwk.EnumerateObject().Count());
            return Data(new { token_type = "RelayEnrollment", enrollment_token = Enrollment, dpop_nonce = "enroll",
                credential_generation = 3, expires_in = 60 });
        }
        if (path == $"{RemotePlatform.Nodes}/{Node:D}")
        {
            Assert.False(File.Exists(FilePath));
            Assert.Equal(HttpMethod.Delete, request.Method);
            return UnconfirmedDelete ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Data(new { });
        }
        if (path == "/api/v1/auth/logout") return Ok(new { });
        long expiry = Clock.GetUtcNow().ToUnixTimeSeconds() + 60;
        if (path == RemotePlatform.Mobile)
        {
            Assert.Equal(Node, body.GetProperty("node_id").GetGuid());
            return Data(new { ticket = MobileTicket, request_id = Request, expires_at = expiry });
        }
        if (path == $"{RemotePlatform.Mobile}/{Request:D}/approve")
        {
            Assert.Equal("123456", body.GetProperty("verification_code").GetString());
            Approvals++;
            PhoneStatus = ExchangeOnApproval ? "exchanged" : "approved";
            return Data(new { });
        }
        Assert.Equal($"{RemotePlatform.Mobile}/{Request:D}", path);
        return Data(new { status = PhoneStatus, device_name = "simulated phone",
            verification_code = "123456", expires_at = expiry });
    }

    private string? _thumbprint;

    public void Dispose()
    {
        Peer?.Dispose();
        _root.Delete(recursive: true);
    }
}
