using System.IO.Compression;
using System.Net;
using System.Text;
using QwenPaw.Workspace;

namespace QwenPaw.Market.Tests;

public abstract class MarketFixture : IDisposable
{
    private readonly DirectoryInfo sandbox = Directory.CreateTempSubdirectory("paw-market-");

    protected MarketFixture()
    {
        Workspace = new WorkspaceService(LocalPath("agent"));
        Market = new SkillMarket(Workspace);
    }

    protected WorkspaceService Workspace { get; }
    protected SkillMarket Market { get; }
    protected string LocalPath(string name) => Path.Combine(sandbox.FullName, name);
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected static string Instructions(string version = "1.0", string body = "Read the notes.", string name = "notebook") =>
        $"---\nname: {name}\nversion: {version}\ndescription: >-\n  Use for\n  notes\n---\n{body}\n";

    protected static byte[] Zip(params (string Path, string Content)[] files) =>
        Package(files.Select(x => (x.Path, Encoding.UTF8.GetBytes(x.Content), 0)).ToArray());

    protected static byte[] Package(params (string Path, byte[] Data, int Attributes)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                var entry = zip.CreateEntry(file.Path);
                entry.ExternalAttributes = file.Attributes;
                using var output = entry.Open();
                output.Write(file.Data);
            }
        }
        return buffer.ToArray();
    }

    protected sealed class Catalog(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }

    protected static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    protected static HttpResponseMessage Ok(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };

    public void Dispose()
    {
        sandbox.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }
}
