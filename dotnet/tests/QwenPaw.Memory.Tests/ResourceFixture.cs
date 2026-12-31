using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QwenPaw.Documents;

namespace QwenPaw.Memory.Tests;

public abstract class ResourceFixture : MemoryFixture
{
    protected const string Brief = "memory/2026-12-31/daily-paper-brief.md";
    protected const string Financial = "memory/2026-12-31/auto_fin.md";
    protected const string PaperNote = "memory/2026-12-31/paper-2612.01001.md";
    protected const string Pdf = "resource/papers/2612.01001.pdf";
    protected const string PaperId = "2612.01001";
    protected static readonly AutoResourceOptions Approved = new(Enabled: true);
    protected static readonly long Now = Time.ToUnixTimeSeconds();
    protected readonly List<Uri> Requests = [];
    protected string[] Week { get; set; } = [PaperId];
    protected string[] Month { get; set; } = [PaperId];
    protected string[] Yesterday { get; set; } = [];
    protected string Ranking { get; set; } = "<html></html>";
    protected string Title { get; set; } = "Network graphs";
    protected string Summary { get; set; } = "Graph theory and vertex colouring.";
    protected byte[]? PaperBytes { get; set; }
    protected Func<Uri, HttpResponseMessage>? Override { get; set; }

    protected sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    protected sealed class FixtureHandler(Func<HttpRequestMessage, CancellationToken,
        Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await send(request, token);
            response.RequestMessage ??= request;
            return response;
        }
    }

    protected HttpMessageHandler Handler() => new FixtureHandler((request, token) =>
    {
        token.ThrowIfCancellationRequested();
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Null(request.Headers.Authorization);
        Assert.False(request.Headers.Contains("Cookie"));
        Assert.Null(request.Content);
        Uri address = Assert.IsType<Uri>(request.RequestUri);
        Assert.Equal("https", address.Scheme);
        Assert.Equal(443, address.Port);
        if (address.Host == "www.cls.cn")
            Assert.Equal("https://www.cls.cn/telegraph", request.Headers.Referrer?.AbsoluteUri);
        Requests.Add(address);
        return Task.FromResult(Override?.Invoke(address) ?? PaperResponse(address));
    });

    protected Task<AutoResourceReport> Run(AutoResourceKind kind = AutoResourceKind.DailyPaper,
        AutoResourceOptions? options = null, MemoryService? memory = null, DateOnly? day = null,
        CancellationToken? token = null) =>
        (memory ?? Memory).RunResourceAsync(kind, day ?? Day, options ?? Approved, Handler, new Clock(Time), token ?? Ct);

    protected Task<AutoResourceReport> Finance(AutoResourceOptions? options = null, MemoryService? memory = null) =>
        Run(AutoResourceKind.AutoFin, options, memory);

    protected async Task PreparePaper() =>
        PaperBytes = await DocumentService.BuildAsync("fixture.pdf", new DocumentDraft(
            "Graph colouring", "The experiment used a synthetic network."), Ct);

    protected HttpResponseMessage PaperResponse(Uri uri)
    {
        if (uri.Host == "arxiv.org")
        {
            Assert.StartsWith("/pdf/", uri.AbsolutePath);
            return Bytes(PaperBytes ?? throw new InvalidOperationException("Set up the PDF fixture."), "application/pdf");
        }
        Assert.Contains(uri.Host, new[] { "huggingface.co", "hf-mirror.com" });
        if (uri.AbsolutePath.StartsWith("/papers/", StringComparison.Ordinal))
            return Bytes(Encoding.UTF8.GetBytes(Ranking), "text/html");
        Assert.Equal("/api/daily_papers", uri.AbsolutePath);
        var ids = uri.Query switch
        {
            "?week=2026-W53&limit=100" => Week,
            "?month=2026-12&limit=100" => Month,
            "?date=2026-12-30&limit=100" => Yesterday,
            _ => throw new InvalidOperationException("Unexpected paper scope.")
        };
        return Json(ids.Select(id => new
        {
            paper = new
            {
                id, title = Title + " " + id, summary = Summary,
                authors = new[] { new { name = "Example" } }, publishedAt = Time.AddDays(-4),
                upvotes = 3, url = "https://unapproved.invalid/paper"
            }
        }));
    }

    protected static object Row(long id, long age, string title = "黄金市场", string content = "黄金行业资讯") =>
        new { id, ctime = Now - age, title, content, url = "https://unapproved.invalid/news" };

    protected static HttpResponseMessage News(params object[] rows) =>
        Json(new { errno = 0, data = new { roll_data = rows } });

    protected static HttpResponseMessage Json(object body) =>
        Bytes(JsonSerializer.SerializeToUtf8Bytes(body), "application/json");

    protected static HttpResponseMessage Bytes(byte[] data, string mime)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        return response;
    }
}
