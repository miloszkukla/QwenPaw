using System.Buffers.Binary;
using System.Text.Json;

namespace QwenPaw.RemoteAccess;

internal readonly record struct RelayFrame(string Type, string? Stream, string? Request,
    ReadOnlyMemory<byte> Payload, bool Supported)
{
    internal const int MaxHeader = 64 * 1024;
    internal const int MaxChunk = 64 * 1024;
    internal const int MaxWire = sizeof(int) + MaxHeader + MaxChunk;

    internal static RelayFrame Decode(ReadOnlyMemory<byte> wire)
    {
        if (wire.Length < sizeof(int))
            throw new JsonException();
        int length = BinaryPrimitives.ReadInt32BigEndian(wire.Span);
        if (length is <= 0 or > MaxHeader || length > wire.Length - sizeof(int))
            throw new JsonException();
        var body = wire[(sizeof(int) + length)..];
        if (body.Length > MaxChunk)
            throw new JsonException();

        using var doc = JsonDocument.Parse(wire.Slice(sizeof(int), length),
            new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
        var header = doc.RootElement;
        if (header.ValueKind != JsonValueKind.Object || !header.TryGetProperty("v", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int v) || v != 1)
            throw new JsonException();
        if (header.TryGetProperty("sequence", out var sequence) &&
            (sequence.ValueKind != JsonValueKind.Number || !sequence.TryGetInt64(out long n) || n < 0))
            throw new JsonException();
        if (header.TryGetProperty("metadata", out var meta) && meta.ValueKind != JsonValueKind.Object)
            throw new JsonException();

        string type = Identifier(header, "type") ?? throw new JsonException();
        string? stream = Identifier(header, "stream_id");
        string? request = Identifier(header, "request_id");
        if (type != "data" && !body.IsEmpty)
            throw new JsonException();

        switch (type)
        {
            case "hello" or "ping" or "pong" when stream == null && request == null:
                break;
            case "open" when stream != null && request != null && meta.ValueKind == JsonValueKind.Object:
                bool supported = Identifier(meta, "operation_id") == "console.request" &&
                    meta.TryGetProperty("schema_version", out var schema) && schema.ValueKind == JsonValueKind.Number &&
                    schema.TryGetInt32(out int value) && value == 1;
                return new(type, stream, request, body, supported);
            case "data" or "end" or "cancel" or "window_update" or "error" when stream != null:
                break;
            default:
                throw new JsonException();
        }
        // The payload is a view into the socket receive buffer and must be consumed before the next read.
        return new(type, stream, request, body, true);
    }

    private static string? Identifier(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var item))
            return null;
        if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 256 } value ||
            string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
            throw new JsonException();
        return value;
    }

    internal static byte[] Encode(string type, string? stream, string? request, object? metadata,
        ReadOnlyMemory<byte> body)
    {
        var header = new Dictionary<string, object> { ["v"] = 1, ["type"] = type };
        if (stream != null)
            header["stream_id"] = stream;
        if (request != null)
            header["request_id"] = request;
        if (metadata != null)
            header["metadata"] = metadata;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(header);
        if (bytes.Length > MaxHeader || body.Length > MaxChunk)
            throw new InvalidDataException("Relay frame exceeds wire limits.");

        var wire = new byte[sizeof(int) + bytes.Length + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(wire, bytes.Length);
        bytes.CopyTo(wire.AsSpan(sizeof(int)));
        body.Span.CopyTo(wire.AsSpan(sizeof(int) + bytes.Length));
        return wire;
    }
}
