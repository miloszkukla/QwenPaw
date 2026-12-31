using System.Security.Cryptography;
using System.Text.Json;

namespace QwenPaw.RemoteAccess;

/// <summary>One encrypted binding per private host directory. The caller retains ownership of its key.</summary>
internal sealed partial class BindingVault : IDisposable
{
    private const string Name = "binding.bin";
    private const byte Version = 1;
    private const int NonceLength = 12, TagLength = 16, HeaderLength = 1 + NonceLength + TagLength;
    private const int MaxSize = 1024 * 1024;
    private readonly Lock _gate = new();
    private readonly Storage _storage;
    private readonly AesGcm _cipher;
    private readonly byte[] _scope;
    private bool _disposed;

    internal BindingVault(string directory, string profileId, Uri platform, Uri relay, ReadOnlySpan<byte> key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        if (key.Length != 32) throw new ArgumentException("Expected a 32-byte binding key.", nameof(key));
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (path == Path.GetPathRoot(path)) throw new ArgumentException("Expected a private directory.", nameof(directory));
        _scope = JsonSerializer.SerializeToUtf8Bytes(new
        {
            purpose = "QwenPaw.RemoteAccess", version = Version, profileId,
            platform = Origin(platform), relay = Origin(relay)
        });
        _cipher = new AesGcm(key, TagLength);
        try { _storage = OperatingSystem.IsLinux() ? new LinuxStorage(path) : new PortableStorage(path); }
        catch
        {
            _cipher.Dispose();
            throw;
        }
    }

    private static string Origin(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("https" or "wss" or "http" or "ws") ||
            endpoint.Host.Length == 0 || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0)
            throw new ArgumentException("Invalid binding origin.", nameof(endpoint));
        return endpoint.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
    }

    internal byte[]? Read()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var file = _storage.OpenRead();
            if (file == null) return null;
            long length = file.Length;
            if (length is < HeaderLength or > HeaderLength + MaxSize)
                throw new InvalidDataException("Invalid remote binding size.");
            var bytes = new byte[(int)length];
            file.ReadExactly(bytes);
            if (bytes[0] != Version || file.ReadByte() != -1)
                throw new InvalidDataException("Invalid remote binding envelope.");
            var plaintext = new byte[bytes.Length - HeaderLength];
            try
            {
                _cipher.Decrypt(bytes.AsSpan(1, NonceLength), bytes.AsSpan(HeaderLength),
                    bytes.AsSpan(1 + NonceLength, TagLength), plaintext, _scope);
                return plaintext;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(plaintext);
                throw;
            }
        }
    }

    internal void Write(ReadOnlySpan<byte> plaintext)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (plaintext.Length > MaxSize) throw new ArgumentOutOfRangeException(nameof(plaintext));
            AuthenticateExisting();
            var bytes = new byte[HeaderLength + plaintext.Length];
            bytes[0] = Version;
            Span<byte> nonce = bytes.AsSpan(1, NonceLength);
            RandomNumberGenerator.Fill(nonce);
            _cipher.Encrypt(nonce, plaintext, bytes.AsSpan(HeaderLength),
                bytes.AsSpan(1 + NonceLength, TagLength), _scope);
            string staging = $".binding-{Guid.NewGuid():N}.tmp";
            var file = _storage.Create(staging);
            bool replaced = false;
            try
            {
                using (file)
                {
                    file.Write(bytes);
                    file.Flush(flushToDisk: true);
                }
                _storage.Replace(staging);
                replaced = true;
                _storage.Sync();
            }
            finally
            {
                if (!replaced) _storage.Remove(staging);
            }
        }
    }

    private bool AuthenticateExisting()
    {
        if (Read() is not { } prior) return false;
        CryptographicOperations.ZeroMemory(prior);
        return true;
    }

    internal void Delete()
    {
        lock (_gate)
        {
            if (!AuthenticateExisting()) return;
            _storage.Remove(Name);
            _storage.Sync();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _cipher.Dispose(); }
            finally { _storage.Dispose(); }
        }
    }

    private abstract class Storage : IDisposable
    {
        internal abstract FileStream? OpenRead();
        internal abstract FileStream Create(string staging);
        internal abstract void Replace(string staging);
        internal abstract void Remove(string name);
        internal virtual void Sync() { }
        public abstract void Dispose();
    }
}
