using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using QwenPaw.Channels;

namespace QwenPaw.Telephony.Tests;

internal sealed class AzureBotFixture : IChannelHandler, IDisposable
{
    internal const string Service = "https://connector.test/region/";
    internal const string Issuer = "https://api.botframework.com";
    internal const string KeysUrl = "https://login.botframework.com/v1/keys";
    private readonly RSA _rsa = RSA.Create(2048);
    private readonly string _password = Guid.NewGuid().ToString("N") + "+&=";
    private readonly string _app = Guid.NewGuid().ToString("D");
    private readonly string _token = Guid.NewGuid().ToString("N");
    private readonly TestClock _clock = new();
    private readonly string _tenant;

    internal AzureBotChannel Bot { get; }
    internal List<IncomingMessage> Received { get; } = [];
    internal List<(Uri Url, JsonElement Body)> Replies { get; } = [];
    internal Func<IncomingMessage, CancellationToken, Task>? Callback { get; set; }
    internal string MetadataKeys { get; set; } = KeysUrl;
    internal string KeyId { get; set; } = "connector-key";
    internal string[] Endorsements { get; set; } = ["msteams", "slack"];
    internal int MetadataRequests, KeyRequests, TokenRequests;
    internal HttpStatusCode ReplyStatus { get; set; } = HttpStatusCode.Created;
    internal long BodyRead { get; private set; }
    internal string ResponseBody { get; private set; } = "";
    internal long Now => _clock.GetUtcNow().ToUnixTimeSeconds();
    internal void Advance(int seconds) => _clock.Utc = _clock.Utc.AddSeconds(seconds);

    internal AzureBotFixture(string? tenant = null)
    {
        _tenant = tenant ?? "botframework.com";
        string idVar = $"AZURE_TEST_{Guid.NewGuid():N}";
        string passwordVar = $"AZURE_TEST_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(idVar, _app);
        Environment.SetEnvironmentVariable(passwordVar, _password);
        try
        {
            var access = new TelephonyAccess(["aad-user", "fallback"], ["msteams:room/A", "slack:room/A"]);
            Bot = new(access, 0, true, tenant, idVar, passwordVar, new FakeHttp(this), _clock);
        }
        finally
        {
            Environment.SetEnvironmentVariable(idVar, null);
            Environment.SetEnvironmentVariable(passwordVar, null);
        }
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Utc = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        public override DateTimeOffset GetUtcNow() => Utc;
    }

    private sealed class FakeHttp(AzureBotFixture owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            owner.RespondAsync(request, token);
    }

    private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken token)
    {
        static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
        var url = request.RequestUri!;
        Assert.Equal("https", url.Scheme);
        if (request.Method == HttpMethod.Get)
        {
            Assert.Null(request.Headers.Authorization);
            if (url.AbsoluteUri == "https://login.botframework.com/v1/.well-known/openidconfiguration")
            {
                MetadataRequests++;
                return Json(new { issuer = Issuer, jwks_uri = MetadataKeys });
            }
            Assert.Equal(KeysUrl, url.AbsoluteUri);
            KeyRequests++;
            var key = _rsa.ExportParameters(false);
            return Json(new
            {
                keys = new[] { new { kty = "RSA", alg = "RS256", use = "sig", kid = KeyId,
                    n = Base64Url.EncodeToString(key.Modulus!), e = Base64Url.EncodeToString(key.Exponent!),
                    endorsements = Endorsements } }
            });
        }
        Assert.Equal(HttpMethod.Post, request.Method);
        if (url.Host == "login.microsoftonline.com")
        {
            TokenRequests++;
            Assert.Equal($"/{_tenant}/oauth2/v2.0/token", url.AbsolutePath);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("application/x-www-form-urlencoded", request.Content!.Headers.ContentType?.MediaType);
            var form = QueryHelpers.ParseQuery(await request.Content.ReadAsStringAsync(token));
            Assert.Equal("client_credentials", form["grant_type"].ToString());
            Assert.Equal(_app, form["client_id"].ToString());
            Assert.Equal(_password, form["client_secret"].ToString());
            Assert.Equal(Issuer + "/.default", form["scope"].ToString());
            return Json(new { access_token = _token, expires_in = 3600 });
        }
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal(_token, request.Headers.Authorization?.Parameter);
        Replies.Add((url, await request.Content!.ReadFromJsonAsync<JsonElement>(token)));
        var response = Json(new { id = "reply-" + Replies.Count });
        response.StatusCode = ReplyStatus;
        if (ReplyStatus == HttpStatusCode.Redirect)
            response.Headers.Location = new Uri("https://redirect.test/");
        return response;
    }

    internal string Sign(Action<Dictionary<string, object>>? change = null, string algorithm = "RS256",
        string? kid = null)
    {
        static string Encode(object value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
        var claims = new Dictionary<string, object>
        {
            ["iss"] = Issuer, ["aud"] = _app, ["nbf"] = Now - 10, ["exp"] = Now + 3600,
            ["serviceurl"] = Service
        };
        change?.Invoke(claims);
        var header = new { kid = kid ?? KeyId, alg = algorithm };
        string value = Encode(header) + "." + Encode(claims);
        byte[] sig = _rsa.SignData(Encoding.ASCII.GetBytes(value), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return value + "." + Base64Url.EncodeToString(sig);
    }

    internal static object Activity(string channel = "msteams", string service = Service, string? aad = "aad-user",
        string room = "room/A", string bot = "bot-A", bool group = false, string? mention = null,
        string type = "message", string id = "activity-A") => new
    {
        type, id, serviceUrl = service, channelId = channel, from = new { id = "fallback", aadObjectId = aad },
        recipient = new { id = bot }, conversation = new { id = room, isGroup = group },
        text = mention == null ? " hello " : "<at>Paw</at> hello",
        entities = mention == null ? Array.Empty<object>() :
            [new { type = "mention", mentioned = new { id = mention }, text = "<at>Paw</at>" }]
    };

    internal async Task<int> PostAsync(string jwt, object? activity = null, string path = "/api/messages",
        string method = "POST")
    {
        var context = new DefaultHttpContext();
        using var body = new MemoryStream(activity is byte[] bytes ? bytes :
            JsonSerializer.SerializeToUtf8Bytes(activity ?? Activity()));
        using var response = new MemoryStream();
        context.Request.Path = path;
        context.Request.Method = method;
        context.Request.Body = body;
        context.Response.Body = response;
        if (jwt.Length > 0) context.Request.Headers.Authorization = "Bearer " + jwt;
        await Bot.ProcessAsync(context, this, TestContext.Current.CancellationToken);
        BodyRead = body.Position;
        ResponseBody = Encoding.UTF8.GetString(response.ToArray());
        return context.Response.StatusCode;
    }

    public Task HandleAsync(IncomingMessage message, CancellationToken token)
    {
        Received.Add(message);
        return Callback?.Invoke(message, token) ?? Task.CompletedTask;
    }

    public void Dispose()
    {
        Bot.Dispose();
        _rsa.Dispose();
    }
}
