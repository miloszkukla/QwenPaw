using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Creative.Tests;

internal sealed record Request(HttpMethod Method, string Url, string? Auth, string? AsyncMode,
    string? MediaType, JsonElement Body);

internal sealed class Fixture : IDisposable
{
    // Signature and box-layout probes only. These contain no pixel data or playable audio or video samples.
    internal static readonly byte[] Png = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82, 0, 0, 0, 7, 0, 0, 0, 5];
    internal static readonly byte[] Jpeg = [255, 216, 255, 0, 255, 217];
    internal static readonly byte[] Webp = [.. "RIFF"u8, 12, 0, 0, 0, .. "WEBPVP8X"u8, 0, 0, 0, 0];
    internal const string Url = "https://assets.example.test/item?sig=private-download";
    internal const string Variable = "FIXTURE_CREDENTIAL";
    internal const string Key = "private-test-bearer";
    internal static byte[] Movie(params string[] handlers)
    {
        static byte[] Box(string type, byte[] payload)
        {
            byte[] box = [0, 0, 0, 0, .. Encoding.ASCII.GetBytes(type), .. payload];
            BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
            return box;
        }
        var tracks = handlers.SelectMany(handler =>
            Box("trak", Box("mdia", Box("hdlr", [.. new byte[8], .. Encoding.ASCII.GetBytes(handler)]))));
        return [.. Box("ftyp", "isomtest"u8.ToArray()), .. Box("moov", tracks.ToArray()), .. Box("mdat", [0])];
    }

    private sealed class Handler(List<Request> received, Queue<Func<CancellationToken, Task<HttpResponseMessage>>> replies)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.False(message.Headers.Contains("Cookie"));
            Assert.False(message.Headers.Contains("Referer"));
            var body = message.Content == null ? default :
                JsonElement.Parse(await message.Content.ReadAsByteArrayAsync(token));
            var mode = message.Headers.TryGetValues("X-DashScope-Async", out var values) ? values.Single() : null;
            received.Add(new(message.Method, message.RequestUri!.AbsoluteUri, message.Headers.Authorization?.ToString(),
                mode, message.Content?.Headers.ContentType?.MediaType, body));
            Assert.NotEmpty(replies);
            return await replies.Dequeue()(token);
        }
    }

    private readonly HttpClient _provider;
    private readonly HttpClient _assets;
    internal readonly List<Request> Api = [];
    internal readonly List<Request> Downloads = [];
    internal readonly List<string> Credentials = [];
    internal readonly List<TimeSpan> Waits = [];
    internal readonly Queue<Func<CancellationToken, Task<HttpResponseMessage>>> Responses = [];
    internal readonly Queue<Func<CancellationToken, Task<HttpResponseMessage>>> Files = [];
    internal Func<string, string?> Resolve = _ => Key;
    internal Func<CancellationToken, Task> Wait = _ => Task.CompletedTask;
    private readonly CreativeTransport _transport;

    internal Fixture()
    {
        _provider = new(new Handler(Api, Responses));
        _assets = new(new Handler(Downloads, Files));
        _transport = new(_provider, _assets, name =>
        {
            Credentials.Add(name);
            return Resolve(name);
        }, (interval, token) =>
        {
            Waits.Add(interval);
            return Wait(token);
        });
    }

    internal CreativeClient Client(CreativeProvider provider, string? root = null) =>
        Configured(new(provider, Variable, root, Silent: false));

    internal CreativeClient Configured(CreativeOptions options) => new(options, _transport);

    internal static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    internal void Json(string json) => Responses.Enqueue(_ => Task.FromResult(Reply(json)));

    internal void Media(byte[] bytes, string type)
    {
        Files.Enqueue(_ =>
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new(type);
            return Task.FromResult(new HttpResponseMessage { Content = content });
        });
    }

    internal void Gpt() => Json(JsonSerializer.Serialize(new { data = new[] { new { b64_json = Png } } }));

    internal static object Choices(params string[] urls) => new
    {
        choices = urls.Select(url => new
        {
            message = new { role = "assistant", content = new object[] { new { text = "ignored" }, new { image = url } } }
        })
    };

    internal void Image(params string[] urls) => Json(JsonSerializer.Serialize(new { output = Choices(urls) }));

    internal void Job(string status, string id = "job-1", string? url = null) =>
        Json(JsonSerializer.Serialize(new { output = new { task_id = id, task_status = status, video_url = url } }));

    internal void Video()
    {
        Job("PENDING");
        Job("SUCCEEDED", url: Url);
        Media(Movie("vide", "soun"), "video/mp4");
    }

    public void Dispose()
    {
        _provider.Dispose();
        _assets.Dispose();
    }
}
