using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Authorization.Tests;

internal sealed record Observation(string Method, Uri Url, string Body, string? Authorization)
{
    internal Dictionary<string, string> Fields => Parse(Body);
    internal JsonElement Json => JsonElement.Parse(Body);

    internal static Dictionary<string, string> Parse(string encoded) =>
        encoded.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(part => part.Split('=', 2))
            .ToDictionary(pair => WebUtility.UrlDecode(pair[0]), pair => WebUtility.UrlDecode(pair[1]));
}

internal sealed class OAuthFixture : IDisposable
{
    internal const string Access = "fake-access";
    internal const string Refresh = "fake-refresh";
    internal const string Code = "fake-code";
    internal const string Device = "private-device-code";
    internal static readonly Uri Issuer = new("https://issuer.invalid/tenant");
    internal static readonly OAuthServer Server = new(Issuer, new(Issuer, "/token"), new(Issuer, "/authorize"),
        new(Issuer, "/device"), SupportsS256: true);
    internal static readonly OAuthOptions Provider = new(
        new("agent", "custom", new("https://service.invalid/v1"), OAuthPurpose.Provider),
        Server, ClientId: "desktop", Scope: "read write");

    internal MemoryTokenStore Store { get; } = new();
    internal ClockProvider Clock { get; } = new();
    internal List<TimeSpan> Delays { get; } = [];
    internal ConcurrentQueue<Observation> Requests { get; } = new();
    internal Func<Observation, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; }
        = (_, _) => Task.FromResult(Json(new { access_token = Access, refresh_token = Refresh, expires_in = 120 }));
    internal Func<TimeSpan, CancellationToken, Task>? Delay { get; set; }
    internal Uri? Authorization { get; private set; }
    internal OAuthClient Client { get; }
    private readonly HttpClient _http;
    private readonly HttpClient _browser = new(OAuthTransport.NewHandler()) { Timeout = TimeSpan.FromSeconds(5) };

    internal OAuthFixture()
    {
        _http = new HttpClient(new Handler(async (request, token) =>
        {
            var observation = new Observation(request.Method.Method, request.RequestUri!,
                request.Content == null ? "" : await request.Content.ReadAsStringAsync(token),
                request.Headers.Authorization?.ToString());
            Requests.Enqueue(observation);
            return await Respond(observation, token);
        }));
        Client = new OAuthClient(Store, new OAuthTransport(_http), Clock, (duration, token) =>
        {
            token.ThrowIfCancellationRequested();
            Delays.Add(duration);
            if (Delay != null)
                return Delay(duration, token);
            Clock.Advance(duration);
            return Task.CompletedTask;
        });
    }

    internal static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };

    internal static object DeviceGrant(int interval = 3, int expires = 600) => new
    {
        user_code = "TEST-CODE", device_code = Device, interval, expires_in = expires,
        verification_uri = "https://issuer.invalid/verify",
        verification_uri_complete = "https://issuer.invalid/verify?user_code=TEST-CODE"
    };

    internal async Task BrowserAsync(Uri url, CancellationToken token)
    {
        Authorization = url;
        var query = Observation.Parse(url.Query);
        string callback = query.TryGetValue("redirect_uri", out var uri)
            ? uri + "?state=" + query["state"] + "&code=" + Code : query["callback_url"] + "?code=" + Code;
        if (!new Uri(callback).IsLoopback)
            throw new InvalidOperationException();
        using var response = await _browser.GetAsync(callback, token);
        response.EnsureSuccessStatusCode();
    }

    internal sealed class ClockProvider : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddDays(20000);
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan by) => _now += by;
    }

    internal sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }

    public void Dispose()
    {
        _http.Dispose();
        _browser.Dispose();
    }
}
