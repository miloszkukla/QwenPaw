using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace QwenPaw.Local.Tests;

public sealed class InstallerTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("qwenpaw-local-");
    private static readonly byte[] Payload = "Sample public asset"u8.ToArray();
    private static readonly Artifact Sample = new("sample.gguf", new("https://example.test/download"),
        Payload.Length, Convert.ToHexStringLower(SHA256.HashData(Payload)));

    public void Dispose() => _root.Delete(true);

    private sealed class Reply(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Count { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class Recorder(Action<LocalProgress> progress) : IProgress<LocalProgress>
    {
        public void Report(LocalProgress value) => progress(value);
    }

    [Fact]
    public async Task ResumesAPartialDownloadAndChecksTheWholeDigest()
    {
        var path = Path.Combine(_root.FullName, Sample.FileName + ".partial");
        await File.WriteAllBytesAsync(path, Payload[..4]);
        var handler = new Reply(request =>
        {
            Assert.Equal("bytes=4-", request.Headers.Range?.ToString());
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Payload[4..]) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(4, Payload.Length - 1, Payload.Length);
            return response;
        });
        using var client = new HttpClient(handler);
        var installer = new LocalModelInstaller(_root.FullName, client);
        var progress = new List<LocalProgress>();
        Assert.Equal(path, await installer.DownloadAsync(Sample, "sample", new Recorder(progress.Add), default));
        Assert.Equal(4, progress[0].Bytes);
        Assert.Equal(1d, progress[^1].Fraction);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
        Assert.Equal(path, await installer.DownloadAsync(Sample, "sample", null, default));
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task RestartsWhenTheOriginIgnoresRangeRequests()
    {
        var path = Path.Combine(_root.FullName, Sample.FileName + ".partial");
        await File.WriteAllBytesAsync(path, "old"u8.ToArray());
        var handler = new Reply(_ => new HttpResponseMessage { Content = new ByteArrayContent(Payload) });
        using var client = new HttpClient(handler);
        var installer = new LocalModelInstaller(_root.FullName, client);
        await installer.DownloadAsync(Sample, "sample", null, default);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task WrongContentRangeDoesNotAppendToAValidPartialFile()
    {
        var path = Path.Combine(_root.FullName, Sample.FileName + ".partial");
        await File.WriteAllBytesAsync(path, Payload[..4]);
        using var client = new HttpClient(new Reply(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Payload[5..]) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(5, Payload.Length - 1, Payload.Length);
            return response;
        }));
        var installer = new LocalModelInstaller(_root.FullName, client);
        await Assert.ThrowsAsync<InvalidDataException>(() => installer.DownloadAsync(Sample, "sample", null, default));
        Assert.Equal(Payload[..4], await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task RejectsCorruptedDownloadAndLeavesNoExecutableOrFinalModel()
    {
        using var client = new HttpClient(new Reply(_ => new HttpResponseMessage
        {
            Content = new ByteArrayContent(new byte[Payload.Length])
        }));
        var installer = new LocalModelInstaller(_root.FullName, client);
        await Assert.ThrowsAsync<InvalidDataException>(() => installer.DownloadAsync(Sample, "sample", null, default));
        Assert.Empty(_root.GetFiles());
    }

    [Fact]
    public async Task CancellationPreservesAPartialDownloadForResume()
    {
        var payload = new byte[2 * 1024 * 1024];
        var artifact = Sample with { Size = payload.Length };
        var handler = new Reply(_ => new HttpResponseMessage { Content = new ByteArrayContent(payload) });
        using var client = new HttpClient(handler);
        using var stop = new CancellationTokenSource();
        var installer = new LocalModelInstaller(_root.FullName, client);
        var progress = new Recorder(p =>
        {
            if (p.Bytes > 0) stop.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            installer.DownloadAsync(artifact, "sample", progress, stop.Token));
        var file = Assert.Single(_root.GetFiles());
        Assert.EndsWith(".partial", file.Name);
        Assert.InRange(file.Length, 1, payload.Length - 1);
    }

    [Fact]
    public async Task NeverDownloadsForCancelledRequestsOrUnsupportedPlatforms()
    {
        var handler = new Reply(_ => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var installer = new LocalModelInstaller(_root.FullName, client, null);
        Assert.False(installer.IsSupported);
        Assert.False(installer.IsInstalled);
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => installer.InstallAsync());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => installer.InstallAsync(cancellationToken: new(true)));
        Assert.Equal(0, handler.Count);
    }

    [Fact]
    public async Task PreconfiguredAuthorizationIsNeverSentToADownloadHost()
    {
        var handler = new Reply(_ => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");
        var installer = new LocalModelInstaller(_root.FullName, client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => installer.DownloadAsync(Sample, "sample", null, default));
        Assert.Equal(0, handler.Count);
    }

    [Fact]
    public async Task RejectsSymlinksBeforeModifyingTheTarget()
    {
        if (OperatingSystem.IsWindows())
            return;
        var target = Path.Combine(_root.FullName, "target");
        await File.WriteAllBytesAsync(target, [1, 2]);
        File.CreateSymbolicLink(Path.Combine(_root.FullName, Sample.FileName + ".partial"), target);
        var handler = new Reply(_ => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var installer = new LocalModelInstaller(_root.FullName, client);
        await Assert.ThrowsAsync<IOException>(() => installer.DownloadAsync(Sample, "sample", null, default));
        Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(target));
        Assert.Equal(0, handler.Count);
    }
}
