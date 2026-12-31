using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace QwenPaw.Local.Tests;

internal sealed class PiccoloFixture : HttpMessageHandler
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("qwenpaw-piccolo-test-");
    private readonly HttpClient _client;
    private readonly byte[] _archive;
    internal readonly byte[] Model = new byte[32];
    internal readonly List<Uri> Requests = [];
    internal RuntimeRelease Release { get; }
    internal PiccoloInstaller Installer { get; }
    internal string Root => _root.FullName;
    internal bool CorruptArchive { get; set; }
    internal bool CorruptModel { get; set; }

    internal PiccoloFixture(string script = "#!/bin/sh\nexit 1\n", string name = "llama-server", string? link = null)
    {
        "GGUF"u8.CopyTo(Model);
        Model[4] = 3;
        var model = PiccoloRelease.Model with { Sha256 = Digest(Model), Size = Model.Length };
        var executable = Encoding.UTF8.GetBytes(script);
        var installed = Digest(Encoding.UTF8.GetBytes($"llama-server\t{Digest(executable)}\n"));
        using var buffer = new MemoryStream();
        using (var compressed = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(compressed))
        {
            var entry = new PaxTarEntry(link == null ? TarEntryType.RegularFile : TarEntryType.SymbolicLink, name);
            if (link != null)
                entry.LinkName = link;
            else
                entry.DataStream = new MemoryStream(executable);
            tar.WriteEntry(entry);
        }
        _archive = buffer.ToArray();
        Release = new("linux-x64", "ubuntu-x64.tar.gz", _archive.Length, Digest(_archive), installed, model);
        _client = new(this, disposeHandler: false);
        Installer = new(Root, _client, Release);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Null(request.Headers.Authorization);
        var url = request.RequestUri!;
        Requests.Add(url);
        bool runtime = url == Release.Bundle.Source;
        if (!runtime)
            Assert.Equal(Release.Model.Source, url);
        byte[] bytes = runtime ? _archive : Model;
        if (runtime ? CorruptArchive : CorruptModel)
            bytes = new byte[bytes.Length];
        return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(bytes) });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _client.Dispose();
            if (_root.Exists)
                _root.Delete(true);
        }
        base.Dispose(disposing);
    }
}
