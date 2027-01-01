using static QwenPaw.Local.Tests.LibraryFixture;

namespace QwenPaw.Local.Tests;

public sealed class LibraryLaunchTests
{
    [Fact]
    public async Task OnlyExplicitRuntimeInstallationDownloadsASyntheticArchiveAndNeverFetchesWeights()
    {
        using var f = new LibraryFixture();
        var entry = await f.Library.RegisterAsync(Alias, f.Source);
        var plan = f.Library.Files(Alias, entry.Revision);
        Assert.Equal(f.Archive.Length, f.Library.RuntimeDownloadSize);
        Assert.False(f.Library.IsRuntimeInstalled);
        Assert.Equal(f.Release, plan.Release);
        Assert.Equal(f.Server, plan.ServerPath);
        Assert.False(plan.VerifyFlash);
        Assert.Equal(f.Source, plan.ModelPath);
        Assert.Equal(entry, plan.Registration!.Entry);
        Assert.True(f.Installer.Location.VerifyFlash);
        Assert.Null(f.Installer.Location.Registration);
        Assert.NotEqual(f.Source, f.Installer.Location.ModelPath);
        await Assert.ThrowsAsync<FileNotFoundException>(() => LocalModelServer.StartAsync(plan));
        Assert.Empty(f.Requests);

        var files = await f.Library.InstallRuntimeAsync(Alias);
        Assert.Equal(plan, files);
        Assert.True(f.Library.IsRuntimeInstalled);
        Assert.False(f.Installer.IsInstalled);
        Assert.False(File.Exists(f.Installer.Location.ModelPath));
        Assert.Equal(f.Release.Bundle.Source, Assert.Single(f.Requests));
        Assert.Equal(plan, await f.Library.InstallRuntimeAsync(Alias));
        Assert.Single(f.Requests);
        Assert.Equal(Build(), await File.ReadAllBytesAsync(f.Source));
    }

    [Fact]
    public async Task RehashesEvenWhenFileLengthAndModificationTimeHaveNotChanged()
    {
        using var f = new LibraryFixture();
        var plan = await f.Install();
        await f.Library.ValidateAsync(Alias);
        var old = File.GetLastWriteTimeUtc(f.Source);
        var bytes = await File.ReadAllBytesAsync(f.Source);
        bytes[^1] ^= 0x80;
        await File.WriteAllBytesAsync(f.Source, bytes);
        File.SetLastWriteTimeUtc(f.Source, old);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => LocalModelServer.StartAsync(plan));
        Assert.Contains("SHA-256", error.Message);
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Library.ValidateAsync(Alias));
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Library.InstallRuntimeAsync(Alias));
        Assert.Single(f.Requests);
        Assert.False(File.Exists(f.Marker));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(f.Source));
    }

    [Fact]
    public async Task ChangedOrMissingSourceCannotTriggerEvenAnExplicitRuntimeDownload()
    {
        using var f = new LibraryFixture();
        await f.Library.RegisterAsync(Alias, f.Source);
        await File.WriteAllBytesAsync(f.Source, [1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Library.InstallRuntimeAsync(Alias));
        File.Delete(f.Source);
        await Assert.ThrowsAsync<FileNotFoundException>(() => f.Library.InstallRuntimeAsync(Alias));
        Assert.Empty(f.Requests);
        Assert.False(f.Library.IsRuntimeInstalled);
    }

    [Fact]
    public async Task ChangingModelOrRuntimePathsOnTheReturnedRecordCannotBypassTheGuard()
    {
        using var f = new LibraryFixture();
        var plan = await f.Install();
        var replacement = Path.Combine(f.Directory.FullName, "copy.gguf");
        File.Copy(f.Source, replacement);
        LocalModelFiles[] forged =
        [
            plan with { ModelPath = replacement },
            plan with { ServerPath = Environment.ProcessPath! },
            plan with { Release = null },
            plan with { VerifyFlash = true },
            plan with { Release = f.Release with { InstalledHash = new string('a', 64) } }
        ];
        foreach (var files in forged)
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalModelServer.StartAsync(files));
        Assert.False(File.Exists(f.Marker));
    }

    [Fact]
    public async Task PinnedRuntimeCannotGainAnUnapprovedLibrary()
    {
        using var f = new LibraryFixture();
        var files = await f.Install();
        var extra = Path.Combine(Path.GetDirectoryName(f.Server)!, "libunapproved.so");
        await File.WriteAllBytesAsync(extra, [1, 2]);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => LocalModelServer.StartAsync(files));
        Assert.Contains("runtime verification", failure.Message);
        Assert.False(File.Exists(f.Marker));
        Assert.Empty(Directory.GetFiles(f.Root, "*.gguf", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OriginalRegistrationCannotLaunchAfterAliasIsForgottenAndReused()
    {
        using var f = new LibraryFixture();
        var stale = await f.Install();
        var entry = stale.Registration!.Entry;
        Assert.True(f.Library.Forget(entry.Alias, entry.Revision));
        var active = await f.Library.RegisterAsync(entry.Alias, entry.ModelPath);
        Assert.NotEqual(active.Revision, entry.Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => LocalModelServer.StartAsync(stale));
        Assert.False(File.Exists(f.Marker));
        Assert.True(File.Exists(f.Source));
    }

    [Fact]
    public async Task CancellationPreventsLaunchingARegisteredModel()
    {
        using var f = new LibraryFixture();
        var files = await f.Install();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalModelServer.StartAsync(files, cancellationToken: new CancellationToken(true)));
        Assert.False(File.Exists(f.Marker));
    }

    [Fact]
    public async Task VerifiedLaunchReachesOnlyTheSyntheticExecutableWithTheOriginalFileAndAlias()
    {
        if (OperatingSystem.IsWindows()) return;
        using var f = new LibraryFixture();
        var files = await f.Install();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        // The script records the arguments and exits without opening a socket or performing inference.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalModelServer.StartAsync(files, cancellationToken: lifetime.Token));
        var args = await File.ReadAllLinesAsync(f.Marker, lifetime.Token);
        Assert.Equal(f.Source, args[Array.IndexOf(args, "--model") + 1]);
        Assert.Equal(Alias, args[Array.IndexOf(args, "--alias") + 1]);
        Assert.Equal("127.0.0.1", args[Array.IndexOf(args, "--host") + 1]);
        Assert.Equal("0", args[Array.IndexOf(args, "--port") + 1]);
        Assert.Contains("--offline", args);
        Assert.DoesNotContain("--api-key", args);
        Assert.Equal(Build(), await File.ReadAllBytesAsync(f.Source, lifetime.Token));
    }

    [Fact]
    public async Task ExplicitPairsAndFlashKeepTheirExistingSemantics()
    {
        using var f = new LibraryFixture();
        await f.Install();
        var files = await f.Installer.InstallRuntimeAsync(f.Source);
        Assert.Null(files.Registration);
        Assert.Null(new LocalModelFiles(f.Server, f.Source).Registration);
        Assert.Equal(f.Release, files.Release);
        Assert.False(files.VerifyFlash);
        Assert.Equal(RuntimeRelease.Flash.Sha256, LocalModelInstaller.FlashSha256);
        Assert.True(f.Installer.Location.VerifyFlash);
        Assert.Equal(f.Release, f.Installer.Location.Release);
        Assert.Single(f.Requests);
    }
}