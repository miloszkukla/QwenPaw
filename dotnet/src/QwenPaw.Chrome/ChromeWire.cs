using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Chrome;

internal static class ChromeWire
{
    internal const int Version = 2;
    internal const int Limit = 16 * 1024;
    internal static readonly string[] Actions = ["current_surface", "scroll_up", "scroll_down", "read_selection"];

    internal static async Task<JsonElement> ReadAsync(Stream stream, CancellationToken token)
    {
        byte[] prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (size is < 2 or > Limit)
            throw Invalid();
        byte[] payload = new byte[size];
        try
        {
            await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
            var json = JsonElement.Parse(payload, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            return json.ValueKind == JsonValueKind.Object ? json : throw Invalid();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    internal static async Task WriteAsync(Stream stream, object message, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        try
        {
            if (bytes.Length > Limit)
                throw Invalid();
            byte[] prefix = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(prefix, bytes.Length);
            await stream.WriteAsync(prefix, token).ConfigureAwait(false);
            await stream.WriteAsync(bytes, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static InvalidDataException Invalid() => new("Unexpected Chrome bridge frame.");

    internal static JsonElement Get(this JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    internal static string Text(this JsonElement item, string key) =>
        item.Get(key) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : throw Invalid();

    internal static int Number(this JsonElement item, string key) =>
        item.Get(key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out int n) ? n : throw Invalid();

    internal static void Require(this JsonElement item, params string[] names)
    {
        if (item.ValueKind != JsonValueKind.Object || item.GetPropertyCount() != names.Length ||
            names.Any(n => !item.TryGetProperty(n, out _)))
            throw Invalid();
    }

    internal static string Encode(byte[] key) => Convert.ToBase64String(key).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] Decode(string code)
    {
        if (code.Length != 43 || code.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw Invalid();
        byte[] key = Convert.FromBase64String(code.Replace('-', '+').Replace('_', '/') + "=");
        if (Encode(key) != code)
        {
            CryptographicOperations.ZeroMemory(key);
            throw Invalid();
        }
        return key;
    }

    internal static string LocalName(byte[] key) =>
        "qpc-" + Convert.ToHexStringLower(SHA256.HashData(key).AsSpan(0, 16));

    internal static UnixDomainSocketEndPoint Endpoint(byte[] key)
    {
        string path = Path.Combine(Path.GetTempPath(), LocalName(key));
        if (!Socket.OSSupportsUnixDomainSockets || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || Encoding.UTF8.GetByteCount(path) > 103)
            throw new PlatformNotSupportedException("A short local temporary path and Unix-domain sockets are required.");
        return new(path);
    }

    internal static Socket LocalSocket() => new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

    internal static bool IsWireFailure(Exception error) => error is IOException or SocketException or JsonException
        or InvalidDataException or ArgumentException or FormatException or InvalidOperationException
        or OperationCanceledException or NotSupportedException or UnauthorizedAccessException
        or TimeoutException or System.Security.SecurityException or System.ComponentModel.Win32Exception;
}