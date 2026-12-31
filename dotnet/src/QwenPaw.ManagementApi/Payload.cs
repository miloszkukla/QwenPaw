using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace QwenPaw.ManagementApi;

public sealed partial class DesktopApi
{
    private sealed class Payload(JsonElement root)
    {
        internal static Payload Empty { get; } = new(JsonSerializer.SerializeToElement(new { }));

        internal static async Task<Payload> ReadAsync(HttpContext context)
        {
            const int limit = 256 * 1024;
            var request = context.Request;
            if (request.ContentLength == 0) return Empty;
            if (request.ContentLength > limit) throw new Rejected(413, "Request body exceeds 256 KiB.");
            var buffer = new byte[limit + 1];
            int count = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, context.RequestAborted);
            if (count == 0) return Empty;
            if (count > limit) throw new Rejected(413, "Request body exceeds 256 KiB.");
            if (!request.HasJsonContentType()) throw new Rejected(415, "Send application/json.");
            var value = JsonElement.Parse(buffer.AsSpan(0, count),
                new JsonDocumentOptions { MaxDepth = 20, AllowDuplicateProperties = false });
            if (value.ValueKind != JsonValueKind.Object) throw new Rejected(400, "Send a JSON object.");
            return new Payload(value);
        }

        internal void Only(params string[] names)
        {
            if (root.EnumerateObject().Any(item => !names.Contains(item.Name, StringComparer.Ordinal)))
                throw new Rejected(400, "Unsupported field for this operation.");
        }

        internal bool Has(string name) => root.TryGetProperty(name, out _);

        private JsonElement? Item(string name) =>
            root.TryGetProperty(name, out var item) && item.ValueKind != JsonValueKind.Null ? item : null;

        private static Rejected Invalid(string name) => new(400, $"Invalid {name}.");

        internal string? Text(string name, int maximum = 512) => Item(name) is not { } item ? null :
            item.ValueKind == JsonValueKind.String && item.GetString() is { } text && text.Length <= maximum
                ? text : throw Invalid(name);

        internal string Need(string name, int maximum = 512) =>
            Text(name, maximum) is { } text && !string.IsNullOrWhiteSpace(text) ? text : throw Invalid(name);

        internal bool? Flag(string name) => Item(name)?.ValueKind switch
        {
            null => null,
            JsonValueKind.False => false,
            JsonValueKind.True => true,
            _ => throw Invalid(name)
        };

        internal int? Number(string name) => Item(name) is not { } item ? null :
            item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int value) ? value : throw Invalid(name);

        internal long? Long(string name) => Item(name) is not { } item ? null :
            item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out long value) ? value : throw Invalid(name);

        internal double? Real(string name) => Item(name) is not { } item ? null :
            item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double value) && double.IsFinite(value)
                ? value : throw Invalid(name);

        internal Payload? Object(string name) => Item(name) is not { } item ? null :
            item.ValueKind == JsonValueKind.Object ? new Payload(item) : throw Invalid(name);

        internal string Prompt()
        {
            const int limit = 64000;
            var input = Item("input");
            if (input is { ValueKind: JsonValueKind.String }) return Need("input", limit);
            if (input is not { ValueKind: JsonValueKind.Array } array || array.GetArrayLength() is 0 or > 32)
                throw Invalid("input");
            var parts = new List<string>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw Invalid("input");
                var message = new Payload(item);
                message.Only("role", "content");
                if (message.Text("role") != "user") throw Invalid("role");
                var content = message.Item("content");
                if (content is { ValueKind: JsonValueKind.String })
                {
                    parts.Add(message.Need("content", limit));
                    continue;
                }
                if (content is not { ValueKind: JsonValueKind.Array } blocks || blocks.GetArrayLength() is 0 or > 64)
                    throw Invalid("content");
                foreach (var block in blocks.EnumerateArray())
                {
                    if (block.ValueKind != JsonValueKind.Object) throw Invalid("content");
                    var part = new Payload(block);
                    part.Only("type", "text");
                    if (part.Text("type") != "text") throw Invalid("type");
                    parts.Add(part.Need("text", limit));
                }
            }
            var prompt = string.Join("\n", parts);
            return prompt.Length <= limit ? prompt : throw Invalid("input");
        }

        internal string[] Strings(string name)
        {
            if (Item(name) is not { ValueKind: JsonValueKind.Array } array || array.GetArrayLength() is 0 or > 1000)
                throw Invalid(name);
            return array.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String &&
                item.GetString() is { Length: > 0 and <= 2048 } text ? text : throw Invalid(name)).ToArray();
        }
    }
}
