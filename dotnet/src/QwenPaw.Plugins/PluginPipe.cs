using System.Globalization;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Plugins;

/// <summary>One launch line followed by QwenPaw's strict Content-Length JSON-RPC frames.</summary>
internal sealed class PluginPipe(Stream input, Stream output)
{
    private const int MaxBody = 1024 * 1024;
    private const int MaxHeader = 8192;
    private readonly BufferedStream reader = new(input, 8192);
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal async Task WriteAsync(object message, CancellationToken token, bool launch = false)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message, Wire);
        if (body.Length > MaxBody)
            throw new InvalidDataException("Worker message exceeds 1 MiB.");
        if (!launch)
            await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"), token).ConfigureAwait(false);
        await output.WriteAsync(body, token).ConfigureAwait(false);
        if (launch)
            await output.WriteAsync("\n"u8.ToArray(), token).ConfigureAwait(false);
        await output.FlushAsync(token).ConfigureAwait(false);
    }

    internal async Task<JsonElement> ReadAsync(CancellationToken token, bool launch = false)
    {
        int maximum = launch ? MaxBody : MaxHeader;
        using var buffer = new MemoryStream();
        byte[] single = new byte[1];
        while (true)
        {
            await reader.ReadExactlyAsync(single, token).ConfigureAwait(false);
            buffer.WriteByte(single[0]);
            int length = (int)buffer.Length;
            if (length > maximum)
                throw new InvalidDataException("Worker message header is too large.");
            if (launch && single[0] == '\n' || !launch && length >= 4 &&
                buffer.GetBuffer().AsSpan(length - 4, 4).SequenceEqual("\r\n\r\n"u8))
                break;
        }

        byte[] body;
        if (launch)
        {
            body = buffer.ToArray();
        }
        else
        {
            string header = Encoding.ASCII.GetString(buffer.GetBuffer(), 0, (int)buffer.Length - 4);
            const string prefix = "Content-Length:";
            if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || header.Length == prefix.Length ||
                header[prefix.Length] is not (' ' or '\t'))
                throw new InvalidDataException("Invalid Content-Length header.");
            string number = header[prefix.Length..].Trim(' ', '\t');
            if (number.Length == 0 || number[0] == '0' || !number.All(char.IsAsciiDigit) ||
                !int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int size) || size > MaxBody)
                throw new InvalidDataException("Invalid worker frame length.");
            body = new byte[size];
            await reader.ReadExactlyAsync(body, token).ConfigureAwait(false);
        }
        using var document = JsonDocument.Parse(body, PluginJson.Options);
        var root = document.RootElement;
        if (!launch && root.Optional("jsonrpc") != "2.0")
            throw new InvalidDataException("Unsupported JSON-RPC envelope.");
        return root.Clone();
    }

    internal Task RequestAsync(string id, string method, object parameters, CancellationToken token) =>
        WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, token);

    internal Task ReplyAsync(JsonElement id, object result, CancellationToken token) =>
        WriteAsync(new { jsonrpc = "2.0", id, result }, token);

    internal Task NotifyAsync(string method, object parameters, CancellationToken token) =>
        WriteAsync(new { jsonrpc = "2.0", method, @params = parameters }, token);

    internal static JsonElement Request(JsonElement frame, string? method = null)
    {
        frame.Exact("jsonrpc", "id", "method", "params");
        string actual = frame.Required("method", 128);
        var id = frame.Field("id");
        bool validId = id.ValueKind == JsonValueKind.String && id.GetString()!.Length is > 0 and <= 256 ||
            id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out _);
        if (!validId || method != null && actual != method || frame.Field("params").ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Invalid worker request.");
        return frame.Field("params");
    }

    internal static JsonElement Response(JsonElement frame, string id)
    {
        if (frame.Optional("id") != id)
            throw new InvalidDataException("Unexpected worker response ID.");
        if (frame.TryGetProperty("error", out _))
        {
            frame.Exact("jsonrpc", "id", "error");
            throw new InvalidDataException("The worker rejected the request.");
        }
        frame.Exact("jsonrpc", "id", "result");
        return frame.Field("result");
    }
}

internal sealed record WorkerIdentity(string PluginId, string InstanceId, long Generation)
{
    internal static WorkerIdentity Read(JsonElement value)
    {
        if (value.Field("generation").ValueKind != JsonValueKind.Number ||
            !value.Field("generation").TryGetInt64(out long generation) || generation <= 0)
            throw new InvalidDataException("Missing worker generation.");
        return new(value.Required("plugin_id"), value.Required("instance_id"), generation);
    }

    internal void Match(JsonElement value)
    {
        if (Read(value) != this)
            throw new InvalidDataException("The worker identity changed.");
    }
}
