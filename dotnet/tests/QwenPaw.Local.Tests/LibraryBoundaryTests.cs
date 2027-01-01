using System.Text.Json;
using System.Text.Json.Nodes;
using static QwenPaw.Local.Tests.LibraryFixture;

namespace QwenPaw.Local.Tests;

public sealed class LibraryBoundaryTests
{
    [Theory]
    [InlineData("NUL.gguf", true)]
    [InlineData("Aux.data.gguf", true)]
    [InlineData("conOUT$.gguf", true)]
    [InlineData("COM1.gguf", true)]
    [InlineData("lpt³ .gguf", true)]
    [InlineData("folder.", true)]
    [InlineData("folder ", true)]
    [InlineData("convert.gguf", false)]
    [InlineData("model-1.gguf", false)]
    [InlineData("com10.gguf", false)]
    public void WindowsDeviceAndPathAliasesAreDistinctFromRegularNames(string name, bool invalid) =>
        Assert.Equal(invalid, ModelPaths.WindowsDeviceOrAlias(name));

    [Fact]
    public async Task RejectsRelativeRemoteAmbiguousLinkedOrNonModelPaths()
    {
        using var f = new LibraryFixture();
        string[] paths =
        [
            "", "./relative.gguf", "https://example.invalid/model.gguf", "file:///tmp/fixture.gguf",
            @"\\server\share\model.gguf", "//server/share/model.gguf", @"\\?\C:\test.gguf",
            Path.Combine(f.Directory.FullName, "..", "test.gguf"), f.Source + ".bin",
            Path.Combine(f.Directory.FullName, "line\nbreak.gguf"),
            Path.Combine(f.Directory.FullName, "deceive\u202ethis.gguf")
        ];
        foreach (var path in paths)
            await Assert.ThrowsAsync<ArgumentException>(() => f.Library.RegisterAsync(Alias, path));
        var folder = Directory.CreateDirectory(Path.Combine(f.Directory.FullName, "fake.gguf"));
        await Assert.ThrowsAsync<IOException>(() => f.Library.RegisterAsync(Alias, folder.FullName));
        var shard = Path.Combine(f.Directory.FullName, "model-00001-of-00002.gguf");
        File.Copy(f.Source, shard);
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Library.RegisterAsync(Alias, shard));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Library.RegisterAsync(Alias,
            Path.Combine(Path.GetDirectoryName(f.Server)!, "extra.gguf")));
        Assert.Empty(f.Requests);
        Assert.False(File.Exists(f.Registry));
    }

    [Fact]
    public async Task DirectOrAncestorLinksCannotRegisterAndDanglingLinksAreNotFollowed()
    {
        if (OperatingSystem.IsWindows()) return;
        using var f = new LibraryFixture();
        var link = Path.Combine(f.Directory.FullName, "alias.gguf");
        File.CreateSymbolicLink(link, f.Source);
        await Assert.ThrowsAsync<IOException>(() => f.Library.RegisterAsync(Alias, link));
        File.Delete(link);
        File.CreateSymbolicLink(link, Path.Combine(f.Directory.FullName, "missing.gguf"));
        await Assert.ThrowsAsync<IOException>(() => f.Library.RegisterAsync(Alias, link));
        var outside = Directory.CreateDirectory(Path.Combine(f.Directory.FullName, "actual"));
        var model = Path.Combine(outside.FullName, "test.gguf");
        File.Copy(f.Source, model);
        var reference = Path.Combine(f.Directory.FullName, "reference");
        Directory.CreateSymbolicLink(reference, outside.FullName);
        await Assert.ThrowsAsync<IOException>(() =>
            f.Library.RegisterAsync(Alias, Path.Combine(reference, "test.gguf")));
        Assert.False(File.Exists(f.Registry));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ReplacingSourceWithALinkDoesNotOpenTargetDuringForgetOrLaunch()
    {
        if (OperatingSystem.IsWindows()) return;
        using var f = new LibraryFixture();
        var files = await f.Install();
        string target = f.Source + ".elsewhere";
        File.Move(f.Source, target);
        File.CreateSymbolicLink(f.Source, target);
        Assert.Single(f.Library.List());
        await Assert.ThrowsAsync<IOException>(() => f.Library.ValidateAsync(Alias));
        await Assert.ThrowsAsync<IOException>(() => LocalModelServer.StartAsync(files));
        Assert.True(f.Library.Forget(Alias));
        Assert.False(File.Exists(f.Marker));
        Assert.Equal(target, new FileInfo(f.Source).LinkTarget);
        Assert.Equal(Build(), await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public async Task RegistryAndLockLinksCannotAffectOtherFiles()
    {
        if (OperatingSystem.IsWindows()) return;
        using var f = new LibraryFixture();
        Directory.CreateDirectory(f.Root);
        File.CreateSymbolicLink(f.Registry, f.Source);
        Assert.Throws<IOException>(() => f.Library.List());
        await Assert.ThrowsAsync<IOException>(() => f.Library.RegisterAsync(Alias, f.Source));
        File.Delete(f.Registry);
        File.CreateSymbolicLink(f.LockFile, f.Source);
        await Assert.ThrowsAsync<IOException>(() => f.Library.RegisterAsync(Alias, f.Source));
        Assert.False(File.Exists(f.Registry));
        Assert.Equal(Build(), await File.ReadAllBytesAsync(f.Source));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task NestedLibraryUnderSymlinkRejectsReadAndMutation()
    {
        if (OperatingSystem.IsWindows()) return;
        using var f = new LibraryFixture();
        var outside = Directory.CreateDirectory(Path.Combine(f.Directory.FullName, "other"));
        Directory.CreateSymbolicLink(f.Root, outside.FullName);
        var fresh = new LocalModelLibrary(new LocalModelInstaller(Path.Combine(f.Root, "subdirectory"), f.Http));
        Assert.Throws<IOException>(() => fresh.List());
        await Assert.ThrowsAsync<IOException>(() => fresh.RegisterAsync(Alias, f.Source));
        Assert.Empty(outside.EnumerateFileSystemInfos());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RegistrationRejectsAPathReplacementDuringTheLastProgressUpdate()
    {
        if (OperatingSystem.IsWindows()) return;
        using var f = new LibraryFixture();
        string moved = f.Source + ".moved";
        var progress = new Progress(item =>
        {
            if (item.Bytes != item.TotalBytes) return;
            File.Move(f.Source, moved);
            File.CreateSymbolicLink(f.Source, moved);
        });
        await Assert.ThrowsAsync<IOException>(() => f.Library.RegisterAsync(Alias, f.Source, progress: progress));
        Assert.Empty(f.Library.List());
        Assert.Equal(Build(), await File.ReadAllBytesAsync(moved));
    }

    [Fact]
    public async Task RegistrationFilesArePrivateAndPubliclyWritableManifestsAreRejected()
    {
        if (OperatingSystem.IsWindows()) return;
        using var f = new LibraryFixture();
        await f.Library.RegisterAsync(Alias, f.Source);
        const UnixFileMode expected = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(expected, File.GetUnixFileMode(f.Registry));
        Assert.Equal(expected, File.GetUnixFileMode(f.LockFile));
        File.SetUnixFileMode(f.Registry, expected | UnixFileMode.OtherWrite);
        Assert.Throws<IOException>(() => f.Library.Get(Alias));
        Assert.Throws<IOException>(() => f.Library.Forget(Alias));
        Assert.Equal(Build(), await File.ReadAllBytesAsync(f.Source));
    }

    [Fact]
    public async Task InvalidManifestCannotGrantAccessOrBeOverwrittenSilently()
    {
        using var f = new LibraryFixture();
        var entry = await f.Library.RegisterAsync(Alias, f.Source);
        static string Manifest(LocalModelEntry record) => JsonSerializer.Serialize(new { Version = 1, Entries = new[] { record } });
        string[] samples =
        [
            "", "{}", "null", """{"Version":1,"Entries":[],"Version":2}""",
            """{"Version":2,"Entries":[]}""", """{"Version":1,"Entries":[null]}""",
            """{"Version":1,"Entries":[],"other":true}""", """{"Version":1,"Entries":null}""",
            JsonSerializer.Serialize(new { Version = 1, Entries = new[] { entry, entry } }),
            JsonSerializer.Serialize(new { Version = 1, Entries = new[] { entry, entry with { Alias = "new" } } }),
            Manifest(entry with { Alias = "qwenpaw-local" }), Manifest(entry with { Revision = "invalid" }),
            Manifest(entry with { ModelPath = "relative.gguf" }), Manifest(entry with { Sha256 = "truncated" }),
            Manifest(entry with { GgufVersion = 4 }), Manifest(entry with { Size = -1 })
        ];
        foreach (string value in samples)
        {
            await File.WriteAllTextAsync(f.Registry, value);
            Assert.Throws<InvalidDataException>(() => f.Library.List());
            await Assert.ThrowsAsync<InvalidDataException>(() => f.Library.RegisterAsync("another", f.Source));
            Assert.Equal(value, await File.ReadAllTextAsync(f.Registry));
        }
        Assert.Equal(Build(), await File.ReadAllBytesAsync(f.Source));
    }

    [Fact]
    public async Task OversizedSparseManifestIsRejectedBeforeDeserialization()
    {
        using var f = new LibraryFixture();
        await f.Library.RegisterAsync(Alias, f.Source);
        using (var stream = File.OpenWrite(f.Registry))
            stream.SetLength(4 * 1024 * 1024 + 1);
        Assert.Throws<InvalidDataException>(() => f.Library.List());
        Assert.Equal(Build(), await File.ReadAllBytesAsync(f.Source));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task EditedManifestWithReusedRevisionCannotRedirectAPreparedLaunch()
    {
        using var f = new LibraryFixture();
        var files = await f.Install();
        string copy = Path.Combine(f.Directory.FullName, "replacement.gguf");
        File.Copy(f.Source, copy);
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(f.Registry))!;
        manifest["Entries"]![0]!["ModelPath"] = copy;
        await File.WriteAllTextAsync(f.Registry, manifest.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalModelServer.StartAsync(files));
        Assert.False(File.Exists(f.Marker));
    }
}