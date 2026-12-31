using System.Buffers.Binary;
using System.Diagnostics;
using static QwenPaw.Creative.Tests.Fixture;
using static QwenPaw.Creative.CreativeProvider;

namespace QwenPaw.Creative.Tests;

public sealed class VideoOutputTests
{
    // This stub copies inert track-layout probes. It never invokes a media codec.
    private sealed class CopyFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-wan-fixture-");
        public string FilePath(string name) => Path.Combine(_root.FullName, name);
        public string Executable => FilePath("copy fixture");

        public CopyFixture(string command)
        {
            if (OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException();
            File.WriteAllBytes(FilePath("silent.probe"), Movie("vide"));
            File.WriteAllBytes(FilePath("source.probe"), Movie("vide", "soun"));
            string script = """
                #!/bin/sh
                set -eu
                root=$(dirname "$0")
                test "$TMPDIR" = "$PWD"
                if env | grep -Eq '^(HOME|DOTNET_ROOT|LD_PRELOAD|HTTP_PROXY|OPENAI_API_KEY|DASHSCOPE_API_KEY)='; then exit 7; fi
                cmp "$root/source.probe" input.mp4
                printf '%s\n' "$@" > "$root/args"
                printf '%s\n%s\n' "$PWD" "$$" > "$root/starting"
                mv "$root/starting" "$root/started"
                """;
            File.WriteAllText(Executable, script.ReplaceLineEndings("\n") + "\n" + command + "\n");
            File.SetUnixFileMode(Executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        public void Dispose() => _root.Delete(true);
    }

    [Fact]
    public void MissingSilentVideoConfigurationMustFailBeforeAPaidRequest()
    {
        using var wire = new Fixture();
        var options = new CreativeOptions(Wan27, Variable);
        Assert.True(options.Silent);
        Assert.Throws<ArgumentException>(() => wire.Configured(options));
        foreach (string path in new[] { "ffmpeg", "./ffmpeg", "//machine/share/path", "https://example.test/ffmpeg" })
            Assert.Throws<ArgumentException>(() => wire.Configured(options with { Ffmpeg = path }));
        Assert.Empty(wire.Credentials);
        Assert.Empty(wire.Api);
    }

    [Fact]
    public void ARemovedOrDisabledExecutablePreventsSubmission()
    {
        if (OperatingSystem.IsWindows()) return;
        using var wire = new Fixture();
        using var stub = new CopyFixture("exit 1");
        var client = wire.Configured(new(Wan27, Variable, Ffmpeg: stub.Executable));
        File.SetUnixFileMode(stub.Executable, UnixFileMode.UserRead);
        Assert.Throws<ArgumentException>(() => { _ = client.TextToVideoAsync(new("prompt")); });
        File.Delete(stub.Executable);
        Assert.Throws<ArgumentException>(() => { _ = client.TextToVideoAsync(new("prompt")); });
        Assert.Empty(wire.Credentials);
        Assert.Empty(wire.Api);
    }

    [Fact]
    public async Task SilentOutputUsesFixedStreamCopyArgumentsAndNeverPassesProviderDataToTheProcess()
    {
        if (OperatingSystem.IsWindows()) return;
        using var wire = new Fixture();
        wire.Video();
        using var stub = new CopyFixture("cp \"$root/silent.probe\" result.mp4");
        var client = wire.Configured(new(Wan27, Variable, Ffmpeg: stub.Executable));
        var result = await client.TextToVideoAsync(new("private prompt"));
        Assert.Equal(Movie("vide"), result.Data);
        string[] args = await File.ReadAllLinesAsync(stub.FilePath("args"));
        Assert.DoesNotContain(args, arg => arg.Contains("private", StringComparison.Ordinal));
        Assert.Contains("-nostdin", args);
        Assert.Contains("-an", args);
        Assert.Contains("-sn", args);
        Assert.Contains("-dn", args);
        string Value(string key) => args[Array.IndexOf(args, key) + 1];
        Assert.Equal("file", Value("-protocol_whitelist"));
        Assert.Equal("0", Value("-enable_drefs"));
        Assert.Equal("0", Value("-use_absolute_path"));
        Assert.Equal("0:v:0", Value("-map"));
        Assert.Equal("copy", Value("-c:v"));
        Assert.Equal("-1", Value("-map_metadata"));
        Assert.Equal("-1", Value("-map_chapters"));
        Assert.Equal("input.mp4", Value("-i"));
        Assert.Equal("result.mp4", args[^1]);
        var dir = (await File.ReadAllLinesAsync(stub.FilePath("started")))[0];
        Assert.StartsWith("qwenpaw-wan-", Path.GetFileName(dir));
        Assert.False(Directory.Exists(dir));
    }

    [Theory]
    [InlineData("cp input.mp4 result.mp4")]
    [InlineData("printf 'private' > result.mp4")]
    [InlineData("printf 'private diagnostic' >&2; exit 2")]
    [InlineData("ln -s \"$root/silent.probe\" result.mp4")]
    [InlineData("exit 0")]
    public async Task FailedRemuxOrRetainedAudioCannotFallBackToTheOriginal(string command)
    {
        if (OperatingSystem.IsWindows()) return;
        using var wire = new Fixture();
        wire.Video();
        using var stub = new CopyFixture(command);
        var client = wire.Configured(new(Wan27, Variable, Ffmpeg: stub.Executable));
        var error = await Assert.ThrowsAsync<CreativeException>(() => client.TextToVideoAsync(new("private")));
        Assert.DoesNotContain("private", error.ToString());
        var dir = (await File.ReadAllLinesAsync(stub.FilePath("started")))[0];
        Assert.False(Directory.Exists(dir));
        Assert.True(File.Exists(stub.FilePath("silent.probe")));
        Assert.Single(wire.Downloads);
    }

    [Fact]
    public async Task CancellationReapsTheCopyProcessAndRemovesItsWorkingDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        using var wire = new Fixture();
        wire.Video();
        using var stub = new CopyFixture("exec /bin/sleep 120");
        var client = wire.Configured(new(Wan27, Variable, Ffmpeg: stub.Executable));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pending = client.TextToVideoAsync(new("private"), stop.Token);
        while (!File.Exists(stub.FilePath("started")))
            await Task.Delay(20, stop.Token);
        var info = await File.ReadAllLinesAsync(stub.FilePath("started"), stop.Token);
        using var process = Process.GetProcessById(int.Parse(info[1]));
        Assert.True(File.Exists(Path.Combine(info[0], "input.mp4")));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.True(process.HasExited);
        Assert.False(Directory.Exists(info[0]));
    }

    [Fact]
    public void OnlyOneVideoTrackIsPermittedForSilentResults()
    {
        Mp4Tracks.Validate(Movie("vide"), true);
        Mp4Tracks.Validate(Movie("vide", "soun"), false);
        foreach (byte[] bytes in new[] { Movie(), Movie("soun"), Movie("vide", "soun"), Movie("vide", "vide"), Movie("text") })
            Assert.Throws<CreativeException>(() => Mp4Tracks.Validate(bytes, true));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("header")]
    [InlineData("empty")]
    [InlineData("excessive")]
    [InlineData("duplicate")]
    [InlineData("too-many")]
    public void MalformedContainerMetadataIsRejectedWithoutDecodingSamples(string kind)
    {
        var data = Movie("vide");
        switch (kind)
        {
            case "short": data = data[..^1]; break;
            case "header": data[4] = 0; break;
            case "empty": data = []; break;
            case "excessive": BinaryPrimitives.WriteUInt32BigEndian(data, uint.MaxValue); break;
            case "duplicate": data = [.. data, .. data]; break;
            case "too-many":
                data = [.. data, .. Enumerable.Repeat(new byte[] { 0, 0, 0, 8, 102, 114, 101, 101 }, 4096).SelectMany(b => b)];
                break;
        }
        Assert.Throws<CreativeException>(() => Mp4Tracks.Validate(data, false));
    }

    [Fact]
    public async Task UnexpectedContentOrNoVideoTrackRejectsTheDownload()
    {
        foreach (var (bytes, type) in new[] { (Movie("vide"), "text/html"), (Movie("soun"), "video/mp4"), (Png, "video/mp4") })
        {
            using var wire = new Fixture();
            wire.Job("SUCCEEDED", url: Url);
            wire.Media(bytes, type);
            await Assert.ThrowsAsync<CreativeException>(() => wire.Client(Wan27).TextToVideoAsync(new("prompt")));
            Assert.Single(wire.Api);
            Assert.Single(wire.Downloads);
        }
    }
}
