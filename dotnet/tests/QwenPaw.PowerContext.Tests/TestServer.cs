using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace QwenPaw.PowerContext.Tests;

internal sealed class TestServer : HttpMessageHandler
{
    internal sealed record Request(HttpMethod Method, Uri Uri, string? Authorization, JsonElement Body);
    internal ConcurrentQueue<Request> Requests { get; } = new();
    internal Func<Request, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
        (_, _) => Task.FromResult(Json("""{"hits":[]}"""));

    internal static HttpResponseMessage Json(string content, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    internal static string Hit(string text = "prior decision", double score = 0.9) => JsonSerializer.Serialize(new
    {
        text,
        score,
        matched_by = new[] { "fts", "vector" },
        citation = new
        {
            memory_ref = new { family = "memory", artifact_id = "artifact-8", revision = 2 },
            entry_id = "entry-1",
            entry_version_id = "version-1"
        }
    });

    internal static string Hits(params string[] values) => "{\"hits\":[" + string.Join(',', values) + "]}";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var item = new Request(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(),
            JsonElement.Parse(await request.Content!.ReadAsStringAsync(token)));
        Requests.Enqueue(item);
        return await Respond(item, token);
    }
}

internal sealed class Profile : IDisposable
{
    internal string Root { get; } = Directory.CreateTempSubdirectory("qp-pc-").FullName;
    internal static PowerContextOptions Options => new("https://pc.invalid/proxy/");
    internal TestServer Server { get; } = new();
    internal static CancellationToken Token => TestContext.Current.CancellationToken;

    internal PowerContextService Create(PowerContextOptions? options = null, string? token = null, string agent = "worker") =>
        new(Root, agent, options ?? Options, token, Server);

    public void Dispose()
    {
        Server.Dispose();
        Directory.Delete(Root, recursive: true);
    }
}
