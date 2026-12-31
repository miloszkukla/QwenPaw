using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;

namespace QwenPaw.Local.Tests;

public sealed class LocalBoundaryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("qwenpaw-launch-");

    public void Dispose() => _root.Delete(true);

    [Fact]
    public async Task RefusesInvalidGgufBeforeStartingAnExecutable()
    {
        var model = Path.Combine(_root.FullName, "bad.gguf");
        await File.WriteAllBytesAsync(model, new byte[128]);
        var files = new LocalModelFiles(Environment.ProcessPath!, model);
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalModelServer.StartAsync(files));
    }

    [Theory]
    [InlineData("-not-an-alias", 8192, 1024, 1)]
    [InlineData("two,aliases", 8192, 1024, 1)]
    [InlineData("model", 8192, 0, 1)]
    [InlineData("model", 128, 16, 1)]
    [InlineData("model", 1024, 1024, 1)]
    [InlineData("model", 8192, 1024, -1)]
    public async Task ValidatesTheLaunchOptions(string name, int context, int maxTokens, int threads)
    {
        var files = new LocalModelFiles("missing", "missing");
        await Assert.ThrowsAsync<ArgumentException>(() => LocalModelServer.StartAsync(files, new(name, context, maxTokens, threads)));
    }

    [Fact]
    public async Task StartupCancellationReapsTheChild()
    {
        if (OperatingSystem.IsWindows())
            return;
        var script = Path.Combine(_root.FullName, "trusted launcher.sh");
        await File.WriteAllTextAsync(script,
            """
            #!/bin/sh
            test -n "$LLAMA_API_KEY" || exit 1
            printf '%s' "$$" > started
            exec /bin/sleep 60
            """);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var model = Path.Combine(_root.FullName, "model.gguf");
        var header = new byte[32];
        "GGUF"u8.CopyTo(header);
        header[4] = 3;
        await File.WriteAllBytesAsync(model, header);
        var started = Path.Combine(_root.FullName, "started");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pending = LocalModelServer.StartAsync(new(script, model), cancellationToken: stop.Token);
        while (!File.Exists(started) && !pending.IsCompleted)
            await Task.Delay(20, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(File.Exists(started));
        var pid = int.Parse(await File.ReadAllTextAsync(started));
        try
        {
            using var child = Process.GetProcessById(pid);
            Assert.True(child.HasExited);
        }
        catch (ArgumentException) { } // Reaped by the operating system.
    }

    [Theory]
    [InlineData("../liboutside", null)]
    [InlineData("libbad", "../outside")]
    [InlineData("libbad", "/tmp/file")]
    [InlineData("libbad", "libbad")]
    [InlineData("libbad", "libmissing")]
    [InlineData(@"..\liboutside", null)]
    public async Task RejectsUnsafeTarEntries(string name, string? target)
    {
        var release = RuntimeRelease.Supported.Single(r => r.Platform == "linux-x64");
        var archive = Path.Combine(_root.FullName, "archive.tar.gz");
        await using (var file = File.Create(archive))
        await using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
        await using (var writer = new TarWriter(gzip))
        {
            var entry = new PaxTarEntry(target == null ? TarEntryType.RegularFile : TarEntryType.SymbolicLink,
                $"llama-{RuntimeRelease.Version}/{name}");
            if (target != null)
                entry.LinkName = target;
            else
                entry.DataStream = new MemoryStream([1, 2]);
            await writer.WriteEntryAsync(entry);
        }
        var stage = Path.Combine(_root.FullName, "stage");
        await Assert.ThrowsAsync<InvalidDataException>(() => RuntimeArchive.ExtractAsync(release, archive, stage, default));
        Assert.False(File.Exists(Path.Combine(_root.FullName, "liboutside")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(stage));
    }

    [Fact]
    public async Task RejectsUnsafeZipEntries()
    {
        var release = RuntimeRelease.Supported.Single(r => r.Platform == "win-x64");
        var archive = Path.Combine(_root.FullName, "archive.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            zip.CreateEntry("../outside.dll");
        var stage = Path.Combine(_root.FullName, "stage");
        await Assert.ThrowsAsync<InvalidDataException>(() => RuntimeArchive.ExtractAsync(release, archive, stage, default));
        Assert.False(File.Exists(Path.Combine(_root.FullName, "outside.dll")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(stage));
    }
}
