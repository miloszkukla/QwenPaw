using System.Diagnostics;
using System.Security.Cryptography;

namespace QwenPaw.Authorization;

/// <summary>Optional authenticated local storage. Supply a private directory and a dedicated random 32-byte key.</summary>
public sealed class EncryptedTokenStore : IOAuthTokenStore, IDisposable
{
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    private readonly string _directory;
    private readonly byte[] _key;
    private readonly Lock _gate = new();
    private bool _disposed;

    public EncryptedTokenStore(string directory, byte[] key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32)
            throw new ArgumentException("Supply a dedicated 32-byte encryption key.", nameof(key));
        try
        {
            _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (Path.GetPathRoot(_directory) == _directory || new Uri(_directory).IsUnc || !AesGcm.IsSupported)
                throw new InvalidOperationException();
            CheckDirectory(allowMissing: true);
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(_directory);
            else
                Directory.CreateDirectory(_directory, PrivateDirectory);
            CheckDirectory();
            _key = key.ToArray();
        }
        catch (Exception)
        {
            throw new OAuthException(OAuthFailure.Storage);
        }
    }

    public ValueTask<TokenSnapshot> ReadAsync(OAuthKey key, CancellationToken cancellationToken) =>
        AccessAsync(key, null, null, cancellationToken);

    public async ValueTask<bool> TryWriteAsync(OAuthKey key, long expectedRevision, OAuthGrant? grant,
        CancellationToken cancellationToken)
    {
        var before = await AccessAsync(key, expectedRevision, grant, cancellationToken).ConfigureAwait(false);
        return before.Revision == expectedRevision;
    }

    private async ValueTask<TokenSnapshot> AccessAsync(OAuthKey key, long? expected, OAuthGrant? grant,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var cipher = CreateCipher();
            string id = key.StableId;
            string path = Path.Combine(_directory, id + ".qao");
            using var lease = await AcquireAsync(token).ConfigureAwait(false);
            CheckDirectory();
            var before = new TokenSnapshot(0, null);
            if (CheckFile(path))
            {
                if (!EncryptedEntry.ValidSize(new FileInfo(path).Length))
                    throw new InvalidDataException();
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, true);
                if (!input.CanSeek || !EncryptedEntry.ValidSize(input.Length))
                    throw new InvalidDataException();
                byte[] entry = new byte[checked((int)input.Length)];
                await input.ReadExactlyAsync(entry, token).ConfigureAwait(false);
                if (input.Position != input.Length)
                    throw new InvalidDataException();
                before = EncryptedEntry.Open(cipher, id, entry);
            }
            token.ThrowIfCancellationRequested();
            if (expected == before.Revision)
            {
                var sealedEntry = EncryptedEntry.Seal(cipher, id, checked(before.Revision + 1), grant);
                await ReplaceAsync(path, sealedEntry, token).ConfigureAwait(false);
            }
            return before;
        }
        catch (ObjectDisposedException) when (_disposed) { throw; }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            throw new OAuthException(OAuthFailure.Storage);
        }
    }

    private AesGcm CreateCipher()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new AesGcm(_key, EncryptedEntry.TagLength);
        }
    }

    private static FileStream OpenPrivate(string path, FileMode mode)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 1,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = PrivateFile;
        return new FileStream(path, options);
    }

    private async ValueTask<FileStream> AcquireAsync(CancellationToken token)
    {
        // Keep this separate file in place. Locking a file that is replaced would allow two concurrent writers.
        string path = Path.Combine(_directory, "store.lock");
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            CheckDirectory();
            CheckFile(path);
            FileStream lease;
            try
            {
                lease = OpenPrivate(path, FileMode.OpenOrCreate);
            }
            catch (IOException) when (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(20, token).ConfigureAwait(false);
                continue;
            }
            try
            {
                if (!lease.CanSeek || lease.Length != 0 || !CheckFile(path))
                    throw new InvalidDataException();
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
    }

    private async Task ReplaceAsync(string path, byte[] entry, CancellationToken token)
    {
        string temporary = Path.Combine(_directory, Path.GetRandomFileName());
        var output = OpenPrivate(temporary, FileMode.CreateNew);
        try
        {
            using (output)
            {
                await output.WriteAsync(entry, token).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            CheckDirectory();
            CheckFile(path);
            if (!CheckFile(temporary))
                throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    private void CheckDirectory(bool allowMissing = false)
    {
        for (var item = new DirectoryInfo(_directory); item != null; item = item.Parent)
        {
            var attributes = Attributes(item.FullName);
            if (attributes == null && allowMissing)
                continue;
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InvalidDataException();
        }
        if (!OperatingSystem.IsWindows() && Directory.Exists(_directory) &&
            (File.GetUnixFileMode(_directory) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new InvalidDataException();
    }

    private static bool CheckFile(string path)
    {
        var attributes = Attributes(path);
        if (attributes == null)
            return false;
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            !OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & ~PrivateFile) != 0)
            throw new InvalidDataException();
        return true;
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CryptographicOperations.ZeroMemory(_key);
        }
    }
}