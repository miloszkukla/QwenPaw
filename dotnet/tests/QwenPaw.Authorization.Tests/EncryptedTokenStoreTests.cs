using System.Security.Cryptography;
using System.Text;
using static QwenPaw.Authorization.Tests.OAuthFixture;

namespace QwenPaw.Authorization.Tests;

public sealed class EncryptedTokenStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("qwenpaw_oauth_");
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    private string Folder => Path.Combine(_root.FullName, "tokens");
    private static OAuthKey Key => Provider.Key;
    private static OAuthGrant Grant => new(new OAuthContext(Provider).Binding, Issuer, Server.TokenEndpoint,
        "desktop", "read write", DateTimeOffset.UtcNow.AddHours(1), Access, Refresh);
    private string Entry => Path.Combine(Folder, Key.StableId + ".qao");
    private string Lease => Path.Combine(Folder, "store.lock");
    private EncryptedTokenStore Open() => new(Folder, _secret);

    [Fact]
    public async Task PrivateGrantAndSignOutSurviveReopenAndNeverBecomePlaintext()
    {
        var grant = Grant;
        using (var first = Open())
        {
            Assert.Equal(new TokenSnapshot(0, null), await first.ReadAsync(Key, default));
            Assert.True(await first.TryWriteAsync(Key, 0, grant, default));
            Assert.False(await first.TryWriteAsync(Key, 0, null, default));
        }
        byte[] entry = await File.ReadAllBytesAsync(Entry);
        Assert.Equal(2, Directory.GetFiles(Folder).Length);
        foreach (string value in new[] { Access, Refresh, grant.BindingId, Issuer.AbsoluteUri, "read write", "desktop" })
            Assert.Equal(-1, entry.AsSpan().IndexOf(Encoding.UTF8.GetBytes(value)));
        Assert.Equal(-1, entry.AsSpan().IndexOf(_secret));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Entry));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Lease));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Folder));
        }
        using (var second = Open())
        {
            Assert.Equal(new TokenSnapshot(1, grant), await second.ReadAsync(Key, default));
            var host = new OAuthClient(second);
            Assert.Equal(Access, await host.ResolveBearerAsync(Provider, Key.Resource));
            Assert.True(await second.TryWriteAsync(Key, 1, grant, default));
            var next = await File.ReadAllBytesAsync(Entry);
            Assert.False(entry.AsSpan(4, 12).SequenceEqual(next.AsSpan(4, 12)));
            await host.SignOutAsync(Provider);
        }
        using var last = Open();
        Assert.Equal(new TokenSnapshot(3, null), await last.ReadAsync(Key, default));
        Assert.False(await last.TryWriteAsync(Key, 2, grant, default));
        Assert.True(await last.TryWriteAsync(Key, 3, null, default));
        Assert.Equal(new TokenSnapshot(4, null), await last.ReadAsync(Key, default));
    }

    [Fact]
    public async Task CompleteKeyBindsTheEntryEvenAfterRenamingOrCopyingTombstones()
    {
        using var store = Open();
        var variants = new[]
        {
            Key with { AgentId = "other" }, Key with { SourceId = "other" }, Key with { SourceRevision = 1 },
            Key with { Resource = new("https://service.invalid/v2") }, Key with { Purpose = OAuthPurpose.Mcp }
        };
        Assert.True(await store.TryWriteAsync(Key, 0, Grant, default));
        foreach (var other in variants)
        {
            Assert.Equal(new TokenSnapshot(0, null), await store.ReadAsync(other, default));
            string path = Path.Combine(Folder, other.StableId + ".qao");
            File.Copy(Entry, path);
            await StorageFailure(() => store.ReadAsync(other, default).AsTask());
            await StorageFailure(() => store.TryWriteAsync(other, 0, Grant, default).AsTask());
            File.Delete(path);
        }
        Assert.True(await store.TryWriteAsync(Key, 1, null, default));
        File.Copy(Entry, Path.Combine(Folder, variants[0].StableId + ".qao"));
        await StorageFailure(() => store.ReadAsync(variants[0], default).AsTask());
    }

    [Fact]
    public async Task KeyIsCopiedAndDisposePermanentlyClosesStore()
    {
        var buffer = _secret.ToArray();
        using var store = new EncryptedTokenStore(Folder, buffer);
        CryptographicOperations.ZeroMemory(buffer);
        Assert.True(await store.TryWriteAsync(Key, 0, Grant, default));
        using var next = Open();
        Assert.Equal(Access, (await next.ReadAsync(Key, default)).Grant!.AccessToken);
        using var wrong = new EncryptedTokenStore(Folder, RandomNumberGenerator.GetBytes(32));
        await StorageFailure(() => wrong.ReadAsync(Key, default).AsTask());
        await StorageFailure(() => wrong.TryWriteAsync(Key, 1, null, default).AsTask());
        store.Dispose();
        store.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => store.ReadAsync(Key, default).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => store.TryWriteAsync(Key, 1, null, default).AsTask());
        Assert.Equal(Access, (await next.ReadAsync(Key, default)).Grant!.AccessToken);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(31)]
    [InlineData(33)]
    public void RequiresDedicated256BitKey(int size)
    {
        Assert.Throws<ArgumentException>(() => new EncryptedTokenStore(Folder, new byte[size]));
        Assert.False(Directory.Exists(Folder));
    }

    [Theory]
    [InlineData("magic")]
    [InlineData("nonce")]
    [InlineData("tag")]
    [InlineData("ciphertext")]
    [InlineData("truncated")]
    [InlineData("empty")]
    [InlineData("oversized")]
    public async Task DamagedRecordIsNeverTreatedAsMissingOrOverwritten(string mode)
    {
        using var store = Open();
        Assert.True(await store.TryWriteAsync(Key, 0, Grant, default));
        byte[] entry = await File.ReadAllBytesAsync(Entry);
        switch (mode)
        {
            case "magic": entry[0] ^= 1; break;
            case "nonce": entry[4] ^= 1; break;
            case "tag": entry[16] ^= 1; break;
            case "ciphertext": entry[^1] ^= 1; break;
            case "truncated": entry = entry[..^1]; break;
            case "empty": entry = []; break;
            case "oversized": entry = new byte[300000]; break;
        }
        await File.WriteAllBytesAsync(Entry, entry);
        await StorageFailure(() => store.ReadAsync(Key, default).AsTask());
        await StorageFailure(() => store.TryWriteAsync(Key, 0, Grant, default).AsTask());
        await StorageFailure(() => store.TryWriteAsync(Key, 1, null, default).AsTask());
        Assert.Equal(entry, await File.ReadAllBytesAsync(Entry));
    }

    [Fact]
    public async Task MalformedInputNeverLeaksAndKeepsExistingEntry()
    {
        using var store = Open();
        var grant = Grant;
        Assert.True(await store.TryWriteAsync(Key, 0, grant, default));
        foreach (var bad in new[]
        {
            grant with { AccessToken = Access + "\r\n" + Refresh },
            grant with { RefreshToken = new string('x', 17000) },
            grant with { TokenEndpoint = new("https://unexpected.invalid/" + Access) }
        })
            await StorageFailure(() => store.TryWriteAsync(Key, 1, bad, default).AsTask());
        Assert.Equal(new TokenSnapshot(1, grant), await store.ReadAsync(Key, default));
        Assert.Equal(2, Directory.GetFiles(Folder).Length);
    }

    [Fact]
    public async Task ContentionIsCancellableAndNeverCommitsCancelledWrite()
    {
        using var store = Open();
        Assert.True(await store.TryWriteAsync(Key, 0, null, default));
        using (var lease = new FileStream(Lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.TryWriteAsync(Key, 1, Grant, timeout.Token).AsTask());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ReadAsync(Key, timeout.Token).AsTask());
        }
        Assert.Equal(new TokenSnapshot(1, null), await store.ReadAsync(Key, default));
    }

    [Fact]
    public async Task CompetingInstancesOnlyOneWinsEvenWhenSigningOut()
    {
        using var store = Open();
        var grant = Grant;
        Assert.True(await store.TryWriteAsync(Key, 0, grant, default));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(1, 24).Select(async i =>
        {
            using var other = Open();
            await start.Task.WaitAsync(timeout.Token);
            var proposed = i % 2 == 0 ? null : grant with { AccessToken = Access + i };
            var won = await other.TryWriteAsync(Key, 1, proposed, timeout.Token);
            return (won, proposed);
        }).ToArray();
        start.SetResult();
        var winner = Assert.Single(await Task.WhenAll(tasks), item => item.won);
        Assert.Equal(new TokenSnapshot(2, winner.proposed), await store.ReadAsync(Key, default));
    }

    [Theory]
    [InlineData("entry")]
    [InlineData("lock")]
    [InlineData("folder")]
    [InlineData("parent")]
    [InlineData("dangling")]
    public async Task RefusesLinkedStorageBeforeOpeningPaths(string mode)
    {
        if (OperatingSystem.IsWindows())
            return;
        using var store = Open();
        string outside = Path.Combine(_root.FullName, "outside");
        Directory.CreateDirectory(outside);
        if (mode is "folder" or "parent")
        {
            Directory.Delete(Folder);
            Directory.CreateSymbolicLink(Folder, outside);
            var path = mode == "folder" ? Folder : Path.Combine(Folder, "child");
            var failure = Assert.Throws<OAuthException>(() => new EncryptedTokenStore(path, _secret));
            Assert.Equal(OAuthFailure.Storage, failure.Failure);
        }
        else
        {
            string target = Path.Combine(outside, Access);
            if (mode != "dangling")
                await File.WriteAllBytesAsync(target, []);
            File.CreateSymbolicLink(mode == "lock" ? Lease : Entry, target);
        }
        await StorageFailure(() => store.ReadAsync(Key, default).AsTask());
        await StorageFailure(() => store.TryWriteAsync(Key, 0, Grant, default).AsTask());
        Assert.Empty(Directory.GetDirectories(outside));
        Assert.All(Directory.GetFiles(outside), file => Assert.Equal(0, new FileInfo(file).Length));
    }

    [Theory]
    [InlineData("entry")]
    [InlineData("lock")]
    [InlineData("folder")]
    public async Task RejectsUnsafeUnixPermissions(string mode)
    {
        if (OperatingSystem.IsWindows())
            return;
        using var store = Open();
        Assert.True(await store.TryWriteAsync(Key, 0, Grant, default));
        string path = mode switch { "entry" => Entry, "lock" => Lease, _ => Folder };
        var original = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, original | (mode == "folder" ? UnixFileMode.GroupWrite : UnixFileMode.OtherRead));
        await StorageFailure(() => store.ReadAsync(Key, default).AsTask());
        await StorageFailure(() => store.TryWriteAsync(Key, 1, Grant, default).AsTask());
        File.SetUnixFileMode(path, original);
        Assert.Equal(1, (await store.ReadAsync(Key, default)).Revision);
    }

    private static async Task StorageFailure(Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<OAuthException>(action);
        Assert.Equal(OAuthFailure.Storage, error.Failure);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(Access, error.ToString());
        Assert.DoesNotContain(Refresh, error.ToString());
        Assert.DoesNotContain("qwenpaw_oauth_", error.ToString());
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_secret);
        _root.Delete(recursive: true);
    }
}