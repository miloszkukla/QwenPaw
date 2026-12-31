using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace QwenPaw.RemoteAccess.Tests;

public sealed class BindingVaultTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-binding-");
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private string DirectoryPath => Path.Combine(_root.FullName, "private");
    private string Pathname => Path.Combine(DirectoryPath, "binding.bin");
    private BindingVault Open(string profile = "profile", byte[]? key = null, string platform = "https://app.test",
        string relay = "wss://relay.test", string? directory = null) =>
        new(directory ?? DirectoryPath, profile, new Uri(platform), new Uri(relay), key ?? _key);

    [Fact]
    public void AtomicReplacementUsesFreshNoncesAndKeepsCallerKeyIndependent()
    {
        byte[] plaintext = "synthetic credentials and private identity"u8.ToArray();
        byte[] copy = _key.ToArray();
        using (var vault = Open(key: copy))
        {
            CryptographicOperations.ZeroMemory(copy);
            Assert.Null(vault.Read());
            vault.Write(plaintext);
            var first = File.ReadAllBytes(Pathname);
            Assert.True(first.AsSpan().IndexOf(plaintext) < 0);
            using var prior = new FileStream(Pathname, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            vault.Write(plaintext);
            byte[] second = File.ReadAllBytes(Pathname);
            Assert.NotEqual(first[1..13], second[1..13]);
            var original = new byte[first.Length];
            prior.ReadExactly(original);
            Assert.Equal(first, original);
            Assert.Equal(plaintext, vault.Read());
            Assert.Empty(Directory.GetFiles(DirectoryPath, "*.tmp"));
        }

        using var reopened = Open(platform: "https://APP.TEST:443", relay: "wss://RELAY.TEST:443");
        Assert.Equal(plaintext, reopened.Read());
        reopened.Write("replacement"u8);
        Assert.Equal("replacement"u8.ToArray(), reopened.Read());
        reopened.Delete();
        reopened.Delete();
        Assert.Null(reopened.Read());
        Assert.False(File.Exists(Pathname));
    }

    [Fact]
    public void ProfileBothOriginsAndKeyAreAuthenticatedBeforeAnyMutation()
    {
        using (var original = Open()) original.Write("private"u8);
        byte[] first = File.ReadAllBytes(Pathname);
        foreach (var other in new Func<BindingVault>[]
        {
            () => Open(profile: "Profile"), () => Open(platform: "https://app.test:8443"),
            () => Open(relay: "wss://elsewhere.test"), () => Open(key: RandomNumberGenerator.GetBytes(32))
        })
        {
            using var vault = other();
            Assert.ThrowsAny<CryptographicException>(() => vault.Read());
            Assert.ThrowsAny<CryptographicException>(() => vault.Write("overwrite"u8));
            Assert.ThrowsAny<CryptographicException>(vault.Delete);
            Assert.Equal(first, File.ReadAllBytes(Pathname));
        }
    }

    [Fact]
    public void VersionNonceTagCiphertextAndEnvelopeBoundsAreValidated()
    {
        using var vault = Open();
        vault.Write("secret"u8);
        var original = File.ReadAllBytes(Pathname);
        foreach (int index in new[] { 1, 13, original.Length - 1 })
        {
            var bytes = original.ToArray();
            bytes[index] ^= 1;
            File.WriteAllBytes(Pathname, bytes);
            Assert.ThrowsAny<CryptographicException>(() => vault.Read());
        }
        original[0]++;
        File.WriteAllBytes(Pathname, original);
        Assert.Throws<InvalidDataException>(() => vault.Read());
        File.WriteAllBytes(Pathname, new byte[10]);
        Assert.Throws<InvalidDataException>(() => vault.Read());
        using (var file = File.OpenWrite(Pathname)) file.SetLength(2 * 1024 * 1024);
        Assert.Throws<InvalidDataException>(() => vault.Read());
    }

    [Fact]
    public void SingleWriterLockIsReleasedOnDisposeAndOversizedWritesLeavePreviousDataIntact()
    {
        Assert.Throws<ArgumentException>(() => Open(key: new byte[31]));
        var vault = Open();
        Assert.ThrowsAny<IOException>(() => Open());
        vault.Write("before"u8);
        Assert.Throws<ArgumentOutOfRangeException>(() => vault.Write(new byte[1024 * 1024 + 1]));
        Assert.Equal("before"u8.ToArray(), vault.Read());
        vault.Dispose();
        vault.Dispose();
        Assert.Throws<ObjectDisposedException>(() => vault.Read());
        Assert.Throws<ObjectDisposedException>(() => vault.Write("after"u8));
        Assert.Throws<ObjectDisposedException>(vault.Delete);
        using var next = Open();
        Assert.Equal("before"u8.ToArray(), next.Read());
    }

    [Fact]
    public void InsecureUnixModesAreRejectedRatherThanChangingAnExistingDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        const UnixFileMode directoryMode = fileMode | UnixFileMode.UserExecute;
        using (var vault = Open())
        {
            Assert.Equal(directoryMode, File.GetUnixFileMode(DirectoryPath));
            vault.Write("private"u8);
            Assert.Equal(fileMode, File.GetUnixFileMode(Pathname));
            File.SetUnixFileMode(Pathname, fileMode | UnixFileMode.GroupRead);
            Assert.Throws<UnauthorizedAccessException>(() => vault.Read());
            Assert.Throws<UnauthorizedAccessException>(() => vault.Write("change"u8));
            Assert.Throws<UnauthorizedAccessException>(vault.Delete);
        }
        File.SetUnixFileMode(DirectoryPath, directoryMode | UnixFileMode.OtherExecute);
        Assert.Throws<UnauthorizedAccessException>(() => Open());
        Assert.Equal(directoryMode | UnixFileMode.OtherExecute, File.GetUnixFileMode(DirectoryPath));
    }

    [Fact]
    public void LinksCannotRedirectStorageOrTargetAnotherFile()
    {
        if (OperatingSystem.IsWindows()) return;
        string folder = Path.Combine(_root.FullName, "other");
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string alias = Path.Combine(_root.FullName, "alias");
        Directory.CreateSymbolicLink(alias, folder);
        Assert.ThrowsAny<IOException>(() => Open(directory: Path.Combine(alias, "child")));
        Assert.False(Directory.Exists(Path.Combine(folder, "child")));

        string target = Path.Combine(folder, "original");
        File.WriteAllText(target, "untouched");
        using var vault = Open();
        File.CreateSymbolicLink(Pathname, target);
        Assert.ThrowsAny<IOException>(() => vault.Read());
        Assert.ThrowsAny<IOException>(() => vault.Write("other"u8));
        Assert.ThrowsAny<IOException>(vault.Delete);
        Assert.Equal("untouched", File.ReadAllText(target));
        File.Delete(Pathname);
        File.CreateSymbolicLink(Pathname, target + ".missing");
        Assert.ThrowsAny<IOException>(() => vault.Write("other"u8));
        Assert.False(File.Exists(target + ".missing"));
    }

    [Fact]
    public void LinuxRejectsAdditionalHardLinksAndDirectoryReplacementDuringOwnership()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var vault = Open();
        vault.Write("secret"u8);
        string alias = Path.Combine(_root.FullName, "hardlink");
        Assert.Equal(0, link(Pathname, alias));
        Assert.Throws<UnauthorizedAccessException>(() => vault.Read());
        File.Delete(alias);

        Directory.Move(DirectoryPath, DirectoryPath + "-moved");
        Directory.CreateDirectory(DirectoryPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.ThrowsAny<IOException>(() => vault.Write("changed"u8));
        Assert.False(File.Exists(Pathname));
    }

    [DllImport("libc")] private static extern int link(string existing, string alias);

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_key);
        _root.Delete(recursive: true);
    }
}
