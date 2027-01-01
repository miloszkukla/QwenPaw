using static QwenPaw.Local.Tests.LibraryFixture;

namespace QwenPaw.Local.Tests;

public sealed class ModelLibraryTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task PersistsAReferenceOnlyAndRevalidatesWithoutDownloading(int version)
    {
        using var f = new LibraryFixture();
        Assert.Empty(f.Library.List());
        Assert.False(f.Library.Forget(Alias));
        Assert.False(f.Library.IsRuntimeInstalled);
        Assert.False(Directory.Exists(f.Root));
        var bytes = Build(version);
        await File.WriteAllBytesAsync(f.Source, bytes);
        string digest = Digest(bytes);
        var steps = new List<LocalProgress>();
        var entry = await f.Library.RegisterAsync(Alias, f.Source, digest.ToUpperInvariant(), new Progress(steps.Add));
        Assert.Equal(Alias, entry.Alias);
        Assert.Equal(f.Source, entry.ModelPath);
        Assert.Equal(bytes.Length, entry.Size);
        Assert.Equal(version, entry.GgufVersion);
        Assert.Equal(digest, entry.Sha256);
        Assert.True(Guid.TryParseExact(entry.Revision, "N", out _));
        Assert.Equal(TimeSpan.Zero, entry.RegisteredAt.Offset);
        Assert.Equal(0, steps.First().Bytes);
        Assert.Equal(bytes.Length, steps.Last().Bytes);
        Assert.Equal(1d, steps.Last().Fraction);
        Assert.Empty(Directory.GetFiles(f.Root, "*.gguf", SearchOption.AllDirectories));
        Assert.DoesNotContain(f.Source, entry.ToString());
        var fresh = new LocalModelLibrary(new LocalModelInstaller(f.Root, f.Http, f.Release));
        Assert.Equal(entry, Assert.Single(fresh.List()));
        Assert.Equal(entry, fresh.Get(Alias));
        Assert.Equal(entry, await fresh.ValidateAsync(Alias));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(f.Source));
        Assert.Empty(f.Requests);
        Assert.True(fresh.Forget(Alias, entry.Revision));
        Assert.Empty(f.Library.List());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(f.Source));
        Assert.False(fresh.Forget(Alias));
        Assert.Throws<KeyNotFoundException>(() => fresh.Get(Alias));
        Assert.Throws<KeyNotFoundException>(() => fresh.Files(Alias));
    }

    [Fact]
    public async Task ListIsSortedAndMissingSourcesCanBeForgottenWithoutOpeningThem()
    {
        using var f = new LibraryFixture();
        var other = Path.Combine(f.Directory.FullName, "second.GGUF");
        File.Copy(f.Source, other);
        var last = await f.Library.RegisterAsync("z", f.Source);
        var first = await f.Library.RegisterAsync("a", other);
        File.Delete(f.Source);
        Assert.Equal([first, last], f.Library.List());
        await Assert.ThrowsAsync<FileNotFoundException>(() => f.Library.ValidateAsync("z"));
        Assert.True(f.Library.Forget("z"));
        Assert.Equal(first, Assert.Single(f.Library.List()));
        Assert.True(File.Exists(other));
        Assert.False(File.Exists(f.Source));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task MissingPlatformOnlyPreventsInstallationAndLaunch()
    {
        using var f = new LibraryFixture();
        var library = new LocalModelLibrary(new LocalModelInstaller(f.Root, f.Http, null));
        var entry = await library.RegisterAsync(Alias, f.Source);
        Assert.False(library.IsRuntimeInstalled);
        Assert.Equal(entry, await library.ValidateAsync(Alias));
        Assert.Throws<PlatformNotSupportedException>(() => library.Files(Alias));
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => library.InstallRuntimeAsync(Alias));
        Assert.True(library.Forget(Alias));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task DuplicateOrStaleReferencesCannotReplaceAnApprovedRevision()
    {
        using var f = new LibraryFixture();
        var old = await f.Library.RegisterAsync(Alias, f.Source);
        var plan = f.Library.Files(Alias, old.Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Library.RegisterAsync(Alias, f.Source));
        Assert.Equal(old, f.Library.Get(Alias));
        Assert.True(f.Library.Forget(Alias, old.Revision));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => LocalModelServer.StartAsync(plan));
        var current = await f.Library.RegisterAsync(Alias, f.Source);
        Assert.Equal(old.Sha256, current.Sha256);
        Assert.NotEqual(old.Revision, current.Revision);
        Assert.Throws<InvalidOperationException>(() => f.Library.Forget(Alias, old.Revision));
        Assert.Throws<InvalidOperationException>(() => f.Library.Files(Alias, old.Revision));
        await Assert.ThrowsAsync<InvalidOperationException>(() => LocalModelServer.StartAsync(plan));
        Assert.Equal(current, f.Library.Get(Alias));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("-option")]
    [InlineData("test-")]
    [InlineData("test--double")]
    [InlineData("Upper")]
    [InlineData("mixed.case")]
    [InlineData("path/name")]
    [InlineData("test_1")]
    [InlineData("a\u202eb")]
    [InlineData("模型")]
    [InlineData("qwenpaw-local")]
    [InlineData("flash")]
    [InlineData("piccolo")]
    [InlineData("1234567890123456789012345678901234567890123456789")]
    public async Task RejectsUnsafeReservedOrOversizedAliases(string alias)
    {
        using var f = new LibraryFixture();
        await Assert.ThrowsAsync<ArgumentException>(() => f.Library.RegisterAsync(alias, f.Source));
        Assert.Throws<ArgumentException>(() => f.Library.Get(alias));
        Assert.Throws<ArgumentException>(() => f.Library.Forget(alias));
        Assert.False(Directory.Exists(f.Root));
    }

    [Fact]
    public async Task ExpectedHashesAreValidatedBeforeWritingAnyRegistration()
    {
        using var f = new LibraryFixture();
        foreach (string value in new[] { "", "bad", new string('G', 64), new string('a', 65), new string('a', 63) })
            await Assert.ThrowsAsync<ArgumentException>(() => f.Library.RegisterAsync(Alias, f.Source, value));
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Library.RegisterAsync(Alias, f.Source, new string('f', 64)));
        Assert.False(Directory.Exists(f.Root));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task OwnerCancellationNeverCommitsOrDownloads()
    {
        using var f = new LibraryFixture();
        var canceled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Library.RegisterAsync(Alias, f.Source, cancellationToken: canceled));
        using var cts = new CancellationTokenSource();
        var progress = new Progress(item =>
        {
            if (item.Bytes == item.TotalBytes) cts.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Library.RegisterAsync(Alias, f.Source, progress: progress, cancellationToken: cts.Token));
        Assert.Empty(f.Library.List());
        var original = await f.Library.RegisterAsync(Alias, f.Source);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Library.ValidateAsync(Alias, cancellationToken: canceled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Library.InstallRuntimeAsync(Alias, cancellationToken: canceled));
        Assert.Equal(original, f.Library.Get(Alias));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ConcurrentDuplicateRegistrationCannotWinTwice()
    {
        using var f = new LibraryFixture();
        var second = new LocalModelLibrary(new LocalModelInstaller(f.Root, f.Http, f.Release));
        var winner = await second.RegisterAsync(Alias, f.Source);
        var other = new Progress(item =>
        {
            if (item.Bytes == 0) second.Forget(Alias, winner.Revision);
        });
        await Assert.ThrowsAsync<KeyNotFoundException>(() => f.Library.ValidateAsync(Alias, other));
        Assert.Empty(f.Library.List());

        async Task<LocalModelEntry?> Try(LocalModelLibrary library)
        {
            try { return await library.RegisterAsync(Alias, f.Source); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException) { return null; }
        }
        var outcomes = await Task.WhenAll(Try(f.Library), Try(second));
        Assert.Equal(Assert.Single(outcomes, item => item != null), Assert.Single(f.Library.List()));
        Assert.Empty(Directory.GetFiles(f.Root, "*.tmp-*"));
        Assert.Empty(f.Requests);
    }
}