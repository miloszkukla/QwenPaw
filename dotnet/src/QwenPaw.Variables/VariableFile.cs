using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace QwenPaw.Variables;

/// <summary>One encrypted file per agent and a stable, separate lock across atomic replacements.</summary>
internal sealed class VariableFile : IDisposable
{
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    private static ReadOnlySpan<byte> Magic => "QPV1"u8;
    private const int NonceLength = 12, TagLength = 16, HeaderLength = 4 + NonceLength + TagLength;
    private readonly string directory, path, lockPath;
    private readonly byte[] key, context;
    private readonly Lock keyLock = new();
    private bool disposed;

    internal VariableFile(string directory, string agentId, byte[] key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32)
            throw new ArgumentException("Supply an external 32-byte encryption key.", nameof(key));
        if (agentId.Length > 256 || agentId.Trim() != agentId || agentId is "." or ".." ||
            agentId.Any(c => char.IsControl(c) || c is '/' or '\\'))
            throw new ArgumentException("Choose a valid agent identifier.", nameof(agentId));
        if (!AesGcm.IsSupported)
            throw new PlatformNotSupportedException("The private variable store requires AES-GCM.");

        this.directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (Path.GetPathRoot(this.directory) == this.directory || new Uri(this.directory).IsUnc)
            throw new ArgumentException("Use a dedicated local private directory.", nameof(directory));
        byte[] identity = SHA256.HashData(new UTF8Encoding(false, true).GetBytes(agentId));
        string id = Convert.ToHexStringLower(identity);
        path = Path.Combine(this.directory, id + ".qpv");
        lockPath = Path.Combine(this.directory, id + ".lock");
        CheckDirectory(allowMissing: true);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(this.directory);
        else Directory.CreateDirectory(this.directory, PrivateDirectory);
        CheckDirectory();
        context = Encoding.ASCII.GetBytes("QwenPaw.Variables/QPV1/" + id);
        this.key = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, identity, context);
    }

    internal async Task<T> AccessAsync<T>(long? expectedRevision, Func<VariableState, T> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var cipher = Cipher();
        using var lease = await AcquireAsync(token).ConfigureAwait(false);
        using var state = await LoadAsync(cipher, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (expectedRevision != null && expectedRevision != state.Revision)
            throw new InvalidOperationException("The variable list changed. Reload the current revision.");
        T result = action(state);
        if (state.Changed)
        {
            byte[] data = Seal(cipher, state);
            await SaveAsync(data, token).ConfigureAwait(false);
        }
        return result;
    }

    private AesGcm Cipher()
    {
        lock (keyLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return new AesGcm(key, TagLength);
        }
    }

    private byte[] Seal(AesGcm cipher, VariableState state)
    {
        byte[] plain = state.Encode();
        try
        {
            var data = new byte[HeaderLength + plain.Length];
            Magic.CopyTo(data);
            Span<byte> nonce = data.AsSpan(Magic.Length, NonceLength);
            RandomNumberGenerator.Fill(nonce);
            cipher.Encrypt(nonce, plain, data.AsSpan(HeaderLength),
                data.AsSpan(HeaderLength - TagLength, TagLength), context);
            return data;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private async Task<VariableState> LoadAsync(AesGcm cipher, CancellationToken token)
    {
        CheckDirectory();
        if (!CheckFile(path)) return new(0);
        long length = new FileInfo(path).Length;
        if (length < HeaderLength + 10 || length > HeaderLength + VariablePolicy.MaxStoredBytes)
            throw InvalidStore();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, useAsync: true);
        if (!file.CanSeek || file.Length != length) throw InvalidStore();
        var data = new byte[checked((int)length)];
        await file.ReadExactlyAsync(data, token).ConfigureAwait(false);
        if (file.Position != file.Length || !data.AsSpan().StartsWith(Magic)) throw InvalidStore();
        byte[] plain = new byte[data.Length - HeaderLength];
        try
        {
            cipher.Decrypt(data.AsSpan(Magic.Length, NonceLength), data.AsSpan(HeaderLength),
                data.AsSpan(HeaderLength - TagLength, TagLength), plain, context);
            return VariableState.Decode(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException or ArgumentException)
        {
            throw InvalidStore();
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static InvalidDataException InvalidStore() =>
        new("The variable store is damaged or cannot be opened with this agent and key.");

    private async Task<FileStream> AcquireAsync(CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            CheckDirectory();
            if (CheckFile(lockPath) && new FileInfo(lockPath).Length != 0) throw InvalidStore();
            FileStream lease;
            try
            {
                lease = CreatePrivate(lockPath, FileMode.OpenOrCreate);
            }
            catch (IOException) when (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(20, token).ConfigureAwait(false);
                continue;
            }
            try
            {
                if (!lease.CanSeek || lease.Length != 0 || !CheckFile(lockPath)) throw InvalidStore();
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
    }

    private async Task SaveAsync(byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckDirectory();
        string temporary = Path.Combine(directory, Path.GetRandomFileName());
        var output = CreatePrivate(temporary, FileMode.CreateNew);
        try
        {
            using (output)
            {
                await output.WriteAsync(data, token).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            CheckDirectory();
            CheckFile(path);
            if (!CheckFile(temporary)) throw InvalidStore();
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            CheckDirectory();
            if (CheckFile(temporary)) File.Delete(temporary);
            throw;
        }
    }

    private static FileStream CreatePrivate(string path, FileMode mode)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 1,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
        return new FileStream(path, options);
    }

    private void CheckDirectory(bool allowMissing = false)
    {
        for (var item = new DirectoryInfo(directory); item != null; item = item.Parent)
        {
            var flags = Attributes(item.FullName);
            if (flags == null && allowMissing) continue;
            if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new UnauthorizedAccessException("Use a private directory without symbolic links.");
        }
        if (!OperatingSystem.IsWindows() && Directory.Exists(directory) &&
            (File.GetUnixFileMode(directory) & ~PrivateDirectory) != 0)
            throw new UnauthorizedAccessException("Use a private variable directory with owner-only permissions.");
    }

    private static bool CheckFile(string path)
    {
        var flags = Attributes(path);
        if (flags == null) return false;
        if ((flags & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0 ||
            !OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & ~PrivateFile) != 0)
            throw new UnauthorizedAccessException("The private variable file is unsafe.");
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
        lock (keyLock)
        {
            disposed = true;
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
