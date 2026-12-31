namespace QwenPaw.Local.Tests;

public sealed class PiccoloInstallerTests
{
    private sealed class Recorder(Action<LocalProgress> receive) : IProgress<LocalProgress>
    {
        public void Report(LocalProgress value) => receive(value);
    }

    [Fact]
    public void ManifestSeparatesTheChatAndDecisionInstallations()
    {
        using var fixture = new PiccoloFixture();
        using var http = new HttpClient(fixture, disposeHandler: false);
        var platforms = PiccoloRelease.Supported.Select(r => r.Platform).Order(StringComparer.Ordinal);
        Assert.Equal(["linux-arm64", "linux-x64", "osx-arm64", "osx-x64", "win-arm64", "win-x64"], platforms);
        Assert.Equal("agentscope-ai/Piccolo-4B-Q4_K_M", PiccoloServer.Model);
        Assert.Equal(2708805184, PiccoloRelease.Model.Size);
        Assert.Equal("https://huggingface.co/agentscope-ai/Piccolo-4B-Q4_K_M/resolve/" +
            "f59bb3818035bf8d5ec812c7a7022d9b03985f12/Piccolo-4B-Q4_K_M.gguf", PiccoloRelease.Model.Source.AbsoluteUri);
        foreach (var release in PiccoloRelease.Supported)
        {
            var installer = new PiccoloInstaller(fixture.Root, http, release);
            Assert.True(installer.IsSupported);
            Assert.False(installer.IsInstalled);
            Assert.Equal(release.Platform, installer.Platform);
            Assert.Same(PiccoloRelease.Model, release.DecisionModel);
            Assert.Equal(release.Size + PiccoloRelease.Model.Size, installer.DownloadSize);
            Assert.Equal("https://download.qwenpaw.agentscope.io/files/models/llama_cpp/piccolo-v1/" +
                "llama-piccolo-v1-bin-" + release.Archive, release.Bundle.Source.AbsoluteUri);
            Assert.Equal(Path.Combine(fixture.Root, "llama-piccolo-v1-" + release.Platform, release.Executable),
                installer.Location.ServerPath);
            Assert.Equal(Path.Combine(fixture.Root, "Piccolo-4B-Q4_K_M.gguf"), installer.Location.ModelPath);
            Assert.Matches("^[a-f0-9]{64}$", release.Sha256);
            Assert.Matches("^[a-f0-9]{64}$", release.InstalledHash);
        }
        Assert.Throws<ArgumentException>(() => new PiccoloInstaller(fixture.Root, http, RuntimeRelease.Supported[0]));
        Assert.Empty(fixture.Requests);
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Root));
    }

    [Fact]
    public async Task InstallReusesVerifiedFilesAndRepairsEachIndependently()
    {
        using var fixture = new PiccoloFixture();
        var installer = fixture.Installer;
        var progress = new List<LocalProgress>();
        var files = await installer.InstallAsync(new Recorder(progress.Add));
        Assert.Contains(progress, p => p.Stage == "Downloading Piccolo-4B");
        Assert.Equal("Ready", progress[^1].Stage);
        Assert.Equal(installer.DownloadSize, progress[^1].Bytes);
        Assert.True(installer.IsInstalled);
        Assert.Equal([fixture.Release.Bundle.Source, fixture.Release.Model.Source], fixture.Requests);
        Assert.Equal(files, await installer.InstallAsync());
        Assert.Equal(2, fixture.Requests.Count);
        Assert.Throws<ArgumentException>(() => { _ = LocalModelServer.StartAsync(files); });

        await File.WriteAllBytesAsync(files.ModelPath, new byte[fixture.Model.Length]);
        await Assert.ThrowsAsync<InvalidDataException>(() => PiccoloServer.StartVerifiedAsync(files, fixture.Release));
        await installer.InstallAsync();
        Assert.Equal(fixture.Release.Model.Source, fixture.Requests[2]);
        Assert.Equal(fixture.Model, await File.ReadAllBytesAsync(files.ModelPath));

        var root = Path.GetDirectoryName(files.ServerPath)!;
        await File.WriteAllBytesAsync(Path.Combine(root, "libchanged"), [1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => PiccoloServer.StartVerifiedAsync(files, fixture.Release));
        await installer.InstallAsync();
        Assert.Equal(fixture.Release.Bundle.Source, fixture.Requests[3]);
        Assert.False(File.Exists(Path.Combine(root, "libchanged")));
        Assert.Single(Directory.EnumerateDirectories(fixture.Root, "*.replaced-*"));
        Assert.Equal(4, fixture.Requests.Count);
    }

    [Fact]
    public async Task RuntimeOnlyChecksExistingWeightsBeforeNetworkAndNeverCopiesThem()
    {
        using var fixture = new PiccoloFixture();
        var installer = fixture.Installer;
        var path = Path.Combine(fixture.Root, "existing.gguf");
        await Assert.ThrowsAsync<FileNotFoundException>(() => installer.InstallRuntimeAsync(path));
        await File.WriteAllBytesAsync(path, new byte[fixture.Model.Length]);
        await Assert.ThrowsAsync<InvalidDataException>(() => installer.InstallRuntimeAsync(path));
        await File.WriteAllBytesAsync(path, fixture.Model);
        if (!OperatingSystem.IsWindows())
        {
            var link = File.CreateSymbolicLink(Path.Combine(fixture.Root, "alias.gguf"), path);
            await Assert.ThrowsAsync<IOException>(() => installer.InstallRuntimeAsync(link.FullName));
        }
        Assert.Empty(fixture.Requests);
        var files = await installer.InstallRuntimeAsync(path);
        Assert.Equal(path, files.ModelPath);
        Assert.False(File.Exists(installer.Location.ModelPath));
        Assert.False(installer.IsInstalled);
        Assert.Equal(fixture.Release.Bundle.Source, Assert.Single(fixture.Requests));
        Assert.Equal(fixture.Model, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedDigestsAreDiscardedBeforeUse(bool archive)
    {
        using var fixture = new PiccoloFixture { CorruptArchive = archive, CorruptModel = !archive };
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Installer.InstallAsync());
        Assert.False(fixture.Installer.IsInstalled);
        Assert.False(File.Exists(fixture.Installer.Location.ModelPath));
        Assert.Equal(!archive, File.Exists(fixture.Installer.Location.ServerPath));
        Assert.Empty(Directory.EnumerateFiles(fixture.Root, "*.partial"));
    }

    [Theory]
    [InlineData("llama-b13866/llama-server", null)]
    [InlineData("../llama-server", null)]
    [InlineData("llama-server", "libggml")]
    [InlineData("llama-server", "../libother")]
    [InlineData("unlisted", null)]
    public async Task FlatRuntimeRejectsLinksUnexpectedNamesAndOtherArchiveRoots(string name, string? link)
    {
        using var fixture = new PiccoloFixture(name: name, link: link);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Installer.InstallAsync());
        Assert.False(File.Exists(fixture.Installer.Location.ServerPath));
        Assert.Empty(Directory.GetDirectories(fixture.Root));
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task UnsupportedOrCancelledOperationsHaveNoSideEffects()
    {
        using var fixture = new PiccoloFixture();
        using var http = new HttpClient(fixture, disposeHandler: false);
        var unsupported = new PiccoloInstaller(fixture.Root, http, null);
        Assert.False(unsupported.IsSupported);
        Assert.False(unsupported.IsInstalled);
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => unsupported.InstallAsync());
        var files = fixture.Installer.Location;
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => PiccoloServer.StartVerifiedAsync(files, null));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Installer.InstallAsync(cancellationToken: new(true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Installer.InstallRuntimeAsync(files.ModelPath, cancellationToken: new(true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PiccoloServer.StartAsync(files, cancellationToken: new(true)));
        Assert.Empty(fixture.Requests);
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Root));
    }

    [Theory]
    [InlineData(0, 511)]
    [InlineData(0, 8193)]
    [InlineData(-1, 2048)]
    [InlineData(1025, 2048)]
    public async Task LaunchOptionsAreValidatedBeforeFileAccess(int threads, int context)
    {
        using var fixture = new PiccoloFixture();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            PiccoloServer.StartVerifiedAsync(fixture.Installer.Location, fixture.Release, threads, contextSize: context));
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task ExplicitServerPathsNeverOptOutOfVerification()
    {
        if (PiccoloRelease.Current == null)
            return;
        using var fixture = new PiccoloFixture();
        var files = await fixture.Installer.InstallAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => PiccoloServer.StartAsync(files));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PiccoloServer.StartAsync(new(files.ServerPath, files.ModelPath)));
        Assert.Equal(2, fixture.Requests.Count);
    }
}
