using System.Net;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Media.Tests;

internal sealed class ServiceFixture : IDisposable
{
    internal const string Variable = "FIXTURE_KEY";
    internal const string Credential = "private-fixture-key";
    internal const string Root = "https://models.invalid";
    private readonly HttpClient _client;

    internal MediaTransport Transport { get; }
    internal int Requests { get; private set; }

    internal ServiceFixture(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        string? credential = Credential)
    {
        _client = new HttpClient(new Handler((request, token) =>
        {
            Requests++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("application/json", Assert.Single(request.Headers.Accept).MediaType);
            Assert.DoesNotContain(Credential, request.RequestUri!.AbsoluteUri);
            return send(request, token);
        }));
        Transport = new(_client, variable => variable == Variable ? credential : null);
    }

    internal ServiceFixture(string json, HttpStatusCode status = HttpStatusCode.OK, string? credential = Credential)
        : this((_, _) => Task.FromResult(Json(json, status)), credential) { }

    internal static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    internal static async Task<JsonElement> RequestBodyAsync(HttpRequestMessage request, CancellationToken token)
    {
        Assert.Equal("application/json", request.Content!.Headers.ContentType?.MediaType);
        var body = await request.Content.ReadAsStringAsync(token);
        Assert.DoesNotContain(Credential, body);
        return JsonElement.Parse(body);
    }

    public void Dispose() => _client.Dispose();

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => send(request, token);
    }
}
