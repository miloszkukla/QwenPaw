using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace QwenPaw.RemoteAccess;

/// <summary>Connector proofs use the same compact, sorted JSON fields as remote_access/identity.py.</summary>
internal static class PlatformProof
{
    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly Lazy<Sodium> Crypto = new(() => new Sodium());

    internal static Dictionary<string, string> PublicJwk(byte[] seed)
    {
        byte[] secret = new byte[64];
        try { return Derive(seed, secret); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private static Dictionary<string, string> Derive(byte[] seed, byte[] secret)
    {
        ArgumentNullException.ThrowIfNull(seed);
        if (seed.Length != 32) throw new ArgumentException("Expected a 32-byte Ed25519 seed.", nameof(seed));
        var publicKey = new byte[32];
        if (Crypto.Value.Pair(publicKey, secret, seed) != 0)
            throw new CryptographicException("Ed25519 key generation failed.");
        return new(StringComparer.Ordinal)
        {
            ["crv"] = "Ed25519", ["kty"] = "OKP", ["x"] = Base64Url.EncodeToString(publicKey)
        };
    }

    internal static string Thumbprint(byte[] seed) =>
        Base64Url.EncodeToString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(PublicJwk(seed), Compact)));

    internal static string Create(byte[] seed, string method, Uri target, string token, string nonce, DateTimeOffset now) =>
        Create(seed, method, target, token, nonce, now, Guid.NewGuid());

    internal static string Create(byte[] seed, string method, Uri target, string token, string nonce,
        DateTimeOffset now, Guid proofId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentException.ThrowIfNullOrEmpty(token);
        ArgumentException.ThrowIfNullOrEmpty(nonce);
        string url = CanonicalTarget(target);
        byte[] secret = new byte[64];
        byte[] tokenBytes = Encoding.UTF8.GetBytes(token);
        try
        {
            var header = new { alg = "EdDSA", jwk = Derive(seed, secret), typ = "dpop+jwt" };
            var payload = new
            {
                ath = Base64Url.EncodeToString(SHA256.HashData(tokenBytes)),
                htm = method.ToUpperInvariant(), htu = url, iat = now.ToUnixTimeSeconds(),
                jti = proofId.ToString("D"), nonce
            };
            string input = Encode(header) + "." + Encode(payload);
            byte[] signature = new byte[64];
            if (Crypto.Value.Sign(signature, out ulong size, Encoding.ASCII.GetBytes(input),
                (ulong)input.Length, secret) != 0 || size != 64)
                throw new CryptographicException("Ed25519 signing failed.");
            return input + "." + Base64Url.EncodeToString(signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tokenBytes);
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static string Encode<T>(T value)
    {
        // Python json.dumps emits non-ASCII UTF-16 code units as lowercase Unicode escapes.
        // Leave escaped backslashes intact, including a literal "\u" in a server nonce.
        string json = JsonSerializer.Serialize(value, Compact);
        var ascii = new StringBuilder(json.Length);
        for (int i = 0; i < json.Length; i++)
        {
            char c = json[i];
            if (c > '~')
                ascii.Append($"\\u{(int)c:x4}");
            else if (c == '\\')
            {
                ascii.Append(c).Append(json[++i]);
                if (json[i] == 'u')
                    for (int j = 0; j < 4; j++) ascii.Append(char.ToLowerInvariant(json[++i]));
            }
            else ascii.Append(c);
        }
        return Base64Url.EncodeToString(Encoding.ASCII.GetBytes(ascii.ToString()));
    }

    private static string CanonicalTarget(Uri target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!target.IsAbsoluteUri || target.Scheme is not ("http" or "https" or "ws" or "wss") ||
            target.Host.Length == 0 || target.UserInfo.Length != 0 || target.Fragment.Length != 0 ||
            !target.IsWellFormedOriginalString())
            throw new ArgumentException("Invalid proof target.", nameof(target));

        // Uri.AbsolutePath unescapes some octets. Preserve the signed path as supplied, dropping the query.
        string raw = target.OriginalString;
        int offset = raw.IndexOf("://", StringComparison.Ordinal) + 3;
        int end = raw.IndexOfAny(['/', '?'], offset);
        string path = end < 0 || raw[end] == '?' ? "/" : raw[end..].Split('?', 2)[0];
        string port = target.IsDefaultPort ? "" : ":" + target.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"{target.Scheme}://{target.Host.ToLowerInvariant()}{port}{path}";
    }

    // Resolve only the standard Ed25519 entry points. Never change algorithms on a missing native dependency.
    private sealed class Sodium
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Initialize();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int KeyPair([Out] byte[] publicKey, [Out] byte[] privateKey, byte[] seed);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Detached([Out] byte[] signature, out ulong size, byte[] message, ulong length, byte[] key);

        internal readonly KeyPair Pair;
        internal readonly Detached Sign;

        internal Sodium()
        {
            string[] names = OperatingSystem.IsWindows() ? ["libsodium.dll"] :
                OperatingSystem.IsMacOS() ? ["libsodium.dylib"] :
                ["libsodium.so.23", "libsodium.so.26", "libsodium.so"];
            foreach (string name in names)
            {
                if (!NativeLibrary.TryLoad(name, typeof(PlatformProof).Assembly, DllImportSearchPath.SafeDirectories,
                    out nint library)) continue;
                try
                {
                    T Resolve<T>(string export) where T : Delegate =>
                        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, export));
                    if (Resolve<Initialize>("sodium_init")() < 0)
                        throw new CryptographicException("libsodium initialization failed.");
                    Pair = Resolve<KeyPair>("crypto_sign_ed25519_seed_keypair");
                    Sign = Resolve<Detached>("crypto_sign_ed25519_detached");
                    return;
                }
                catch
                {
                    NativeLibrary.Free(library);
                    throw;
                }
            }
            throw new PlatformNotSupportedException("Remote access requires libsodium with Ed25519 support.");
        }
    }
}
