using System.Buffers.Text;
using System.Text;

namespace QwenPaw.Mcp;

public sealed partial class McpConnection
{
    public const int MaxContentBytes = 1024 * 1024;
    public const int MaxContentBlocks = 128;
    public const int MaxArgumentBytes = 64 * 1024;

    private sealed class Budget
    {
        private int _remaining = MaxContentBytes;

        private void Spend(int bytes)
        {
            if (bytes > _remaining)
                throw new InvalidDataException("MCP content exceeds the 1 MiB limit.");
            _remaining -= bytes;
        }

        internal string Text(string? text)
        {
            if (text == null || text.Length > _remaining)
                throw new InvalidDataException("MCP text is missing or exceeds the content limit.");
            Spend(Encoding.UTF8.GetByteCount(text));
            return text;
        }

        internal string Binary(ReadOnlyMemory<byte> data)
        {
            var bytes = data.Span;
            if (bytes.Length > ((_remaining + 2) / 3) * 4 || bytes.ContainsAnyInRange((byte)0, (byte)' ') ||
                !Base64.IsValid(bytes, out int decoded))
                throw new InvalidDataException("MCP returned invalid or oversized base64 content.");
            Spend(decoded);
            return Encoding.ASCII.GetString(bytes);
        }

        internal string Identifier(string? value, int maxBytes = 512)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > maxBytes || value.Trim() != value ||
                value.Any(char.IsControl) || value.Any(Hidden) || Encoding.UTF8.GetByteCount(value) > maxBytes)
                throw new InvalidDataException("MCP returned an invalid or oversized identifier.");
            return Text(value);
        }

        internal string ResourceUri(string? value)
        {
            string id = Identifier(value, 4096);
            if (!Uri.TryCreate(id, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
                id.Contains('\\') || id.Any(char.IsWhiteSpace) || id.Contains('{') || id.Contains('}') ||
                !id.StartsWith(uri.Scheme + ":", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("MCP returned an invalid concrete resource URI.");
            // Preserve the wire spelling. A URI is an opaque server key and never a local fetch instruction.
            return id;
        }

        internal string? Metadata(string? value, int maxBytes = 16384)
        {
            if (value == null)
                return null;
            if (value.Length > maxBytes || value.Any(c => Hidden(c) ||
                    char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ||
                Encoding.UTF8.GetByteCount(value) > maxBytes)
                throw new InvalidDataException("MCP returned unsafe or oversized descriptive metadata.");
            return Text(value);
        }

        internal string? MimeType(string? value) => value == null ? null : Identifier(value, 256);

        private static bool Hidden(char c) =>
            c is '\u200B' or '\u200E' or '\u200F' or '\u2028' or '\u2029' or '\uFEFF' or
                >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069';
    }
}
