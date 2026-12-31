using System.Globalization;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Batch;

internal sealed class References(JsonElement inputs, int actions)
{
    internal JsonElement[] Latest { get; } = new JsonElement[actions];
    internal Dictionary<string, JsonElement> Variables { get; } = new(StringComparer.Ordinal);
    private int _remaining = 8192;
    private int _argumentBytes = 8 * 1024 * 1024;

    private readonly record struct Reference(int Start, int End, string[] Path);

    internal static void ValidateInputs(JsonElement payload, JsonElement args)
    {
        int count = 0;
        void Walk(JsonElement item)
        {
            switch (item.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var field in item.EnumerateObject()) Walk(field.Value);
                    break;
                case JsonValueKind.Array:
                    foreach (var child in item.EnumerateArray()) Walk(child);
                    break;
                case JsonValueKind.String:
                    string text = item.GetString()!;
                    int position = 0;
                    while (Next(text, position) is { } reference)
                    {
                        if (++count > 1024) throw new BatchError("Too many references in an action.");
                        if (reference.Path[0] == "args") Lookup(args, reference.Path, 1);
                        position = reference.End;
                    }
                    break;
            }
        }
        Walk(payload);
    }

    private static Reference? Next(string text, int offset)
    {
        while (text.IndexOf("${", offset, StringComparison.Ordinal) is int start && start >= 0)
        {
            offset = start + 2;
            var tail = text.AsSpan(offset);
            if (!tail.StartsWith("steps.", StringComparison.Ordinal) && !tail.StartsWith("args.", StringComparison.Ordinal) &&
                !tail.StartsWith("vars.", StringComparison.Ordinal)) continue;
            int end = text.IndexOf('}', offset);
            if (end < 0 || end - offset > 512) throw new BatchError("Invalid batch reference.");
            var path = text[offset..end].Split('.');
            if (path.Length > 26 || path.Any(p => p.Length == 0 ||
                p.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))))
                throw new BatchError("Invalid batch reference path.");
            return new(start, end + 1, path);
        }
        return null;
    }

    internal JsonElement Operand(string text, ref int position)
    {
        if (Next(text, position) is not { } reference || reference.Start != position)
            throw new BatchError("Invalid expression reference.");
        position = reference.End;
        return Resolve(reference);
    }

    private JsonElement Resolve(Reference reference)
    {
        if (--_remaining < 0) throw new BatchError("Batch reference budget exhausted.", fatal: true);
        string[] path = reference.Path;
        if (path[0] == "args") return Lookup(inputs, path, 1);
        if (path[0] == "vars")
        {
            if (!Variables.TryGetValue(path[1], out var value)) throw new BatchError($"Missing variable {path[1]}.");
            return Lookup(value, path, 2);
        }
        if (!Index(path[1], Latest.Length, out int index) || Latest[index].ValueKind == JsonValueKind.Undefined)
            throw new BatchError($"Step reference has no result for action {path[1]}.");
        return Lookup(Latest[index], path, 2);
    }

    private static bool Index(string part, int length, out int index) =>
        int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index >= 0 && index < length;

    private static JsonElement Lookup(JsonElement item, string[] path, int first)
    {
        for (int i = first; i < path.Length; i++)
        {
            if (item.ValueKind == JsonValueKind.Array)
            {
                if (!Index(path[i], item.GetArrayLength(), out int index)) throw new BatchError("Invalid reference list index.");
                item = item[index];
            }
            else if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty(path[i], out var field)) item = field;
            else throw new BatchError($"Missing {path[0]} reference field {path[i]}.");
        }
        return item;
    }

    internal string Expand(JsonElement arguments)
    {
        using var buffer = new MemoryStream();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = 48 });
        void Write(JsonElement item)
        {
            switch (item.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var field in item.EnumerateObject())
                    {
                        writer.WritePropertyName(field.Name);
                        Write(field.Value);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var child in item.EnumerateArray()) Write(child);
                    writer.WriteEndArray();
                    break;
                case JsonValueKind.String:
                    WriteString(writer, item.GetString()!);
                    break;
                default:
                    item.WriteTo(writer);
                    break;
            }
            if (writer.BytesCommitted + writer.BytesPending > BatchPlan.MaxBytes)
                throw new BatchError("Resolved arguments exceed 256 KiB.", fatal: true);
        }
        Write(arguments);
        writer.Flush();
        if ((_argumentBytes -= (int)buffer.Length) < 0)
            throw new BatchError("Batch argument budget exhausted.", fatal: true);
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private void WriteString(Utf8JsonWriter writer, string text)
    {
        if (Next(text, 0) is not { } reference)
        {
            writer.WriteStringValue(text);
            return;
        }
        if (reference.Start == 0 && reference.End == text.Length)
        {
            Resolve(reference).WriteTo(writer);
            return;
        }

        // Scan only the original template. A substituted value is never a second template.
        var rendered = new StringBuilder();
        int offset = 0;
        while (true)
        {
            rendered.Append(text, offset, reference.Start - offset);
            var value = Resolve(reference);
            rendered.Append(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText());
            if (rendered.Length > BatchPlan.MaxBytes)
                throw new BatchError("Resolved string exceeds the argument limit.", fatal: true);
            offset = reference.End;
            if (Next(text, offset) is not { } next) break;
            reference = next;
        }
        rendered.Append(text, offset, text.Length - offset);
        writer.WriteStringValue(rendered.ToString());
    }
}
