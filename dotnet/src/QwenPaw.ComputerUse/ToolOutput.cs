using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace QwenPaw.ComputerUse;

internal static partial class ToolAdapter
{
    private const int MaxImageBytes = 16 * 1024 * 1024;
    private const int MaxOutputBytes = 1024 * 1024;
    private const string Attached = "<image delivered as a separate attachment>";

    internal static ComputerUseResult Format(ToolCommand command, JsonElement result)
    {
        try
        {
            ValidateObject(result);
            bool success = !result.TryGetProperty("error", out var error);
            if (result.TryGetProperty("ok", out var ok)) success &= ok.GetBoolean();
            if (command.Action == "sequence" && result.TryGetProperty("completed_steps", out var count))
            {
                if (!count.TryGetInt32(out int completed) || completed < 0 || completed > command.Cost)
                    throw InvalidFrame();
                success &= completed == command.Cost;
            }

            // Project the known receipt fields. Never serialize an arbitrary helper object into model text.
            var buffer = new ArrayBufferWriter<byte>();
            using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            writer.WriteStartObject();
            writer.WriteBoolean("ok", success);
            writer.WriteString("action", command.Action);
            Scalars(writer, result, "waited_ms", "closed", "launched", "app_id", "applied", "dispatched", "effect",
                "requires_observe", "next_action", "completed_steps", "text_length", "key", "input_method",
                "native_action", "value", "confirmation_required", "transient_editor", "transient_text_ready",
                "accessibility_changed");
            if (error.ValueKind != JsonValueKind.Undefined)
                Summary(writer, "error", error, "code", "message", "outcome", "step_index");
            if (result.TryGetProperty("pending_action", out var pending))
                Summary(writer, "pending_action", pending, "status", "required_action", "expected_value");
            if (result.TryGetProperty("viewport", out var viewport))
                Summary(writer, "viewport", viewport, "width", "height");
            if (result.TryGetProperty("visual", out var visual))
                Summary(writer, "visual", visual, "available", "requested", "reason", "related_surface_count");
            if (result.TryGetProperty("window", out var window))
                Summary(writer, "window", window, "id", "app_id", "title");
            if (result.TryGetProperty("apps", out var apps))
            {
                writer.WriteStartArray("apps");
                foreach (var app in Items(apps, 4096))
                {
                    ValidateObject(app);
                    writer.WriteStartObject();
                    Scalars(writer, app, "id", "display_name", "is_running");
                    Windows(writer, app);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            Windows(writer, result);
            if (result.TryGetProperty("accessibility", out var tree))
                Accessibility(writer, tree);

            List<ComputerUseImage> images = [];
            if (success && command.Action == "observe_window" && result.TryGetProperty("screenshots", out var frames))
                Screenshots(writer, frames, images);
            writer.WriteEndObject();
            writer.Flush();
            if (buffer.WrittenCount > MaxOutputBytes) throw InvalidFrame();
            return new ComputerUseResult(success, Encoding.UTF8.GetString(buffer.WrittenSpan), images.AsReadOnly());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw InvalidFrame();
        }
    }

    private static ComputerUseException InvalidFrame() => new("invalid_frame");

    private static void ValidateObject(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw InvalidFrame();
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
            if (names.Count >= 64 || property.Name.Length > 128 || !names.Add(property.Name))
                throw InvalidFrame();
    }

    private static JsonElement.ArrayEnumerator Items(JsonElement array, int max)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > max) throw InvalidFrame();
        return array.EnumerateArray();
    }

    private static string PublicText(string value)
    {
        if (value.Contains("data:image/", StringComparison.OrdinalIgnoreCase)) return "[image omitted]";
        return value.Length <= 65536 ? value : throw InvalidFrame();
    }

    private static void Scalars(Utf8JsonWriter writer, JsonElement obj, params ReadOnlySpan<string> fields)
    {
        foreach (var name in fields)
        {
            if (!obj.TryGetProperty(name, out var item)) continue;
            switch (item.ValueKind)
            {
                case JsonValueKind.String:
                    writer.WriteString(name, PublicText(item.GetString()!));
                    break;
                case JsonValueKind.Number when item.TryGetInt64(out long number):
                    writer.WriteNumber(name, number);
                    break;
                case JsonValueKind.True:
                case JsonValueKind.False:
                    writer.WriteBoolean(name, item.GetBoolean());
                    break;
                case JsonValueKind.Null:
                    writer.WriteNull(name);
                    break;
                default:
                    throw InvalidFrame();
            }
        }
        if (writer.BytesCommitted + writer.BytesPending > MaxOutputBytes) throw InvalidFrame();
    }

    private static void Summary(Utf8JsonWriter writer, string name, JsonElement obj, params ReadOnlySpan<string> fields)
    {
        ValidateObject(obj);
        writer.WriteStartObject(name);
        Scalars(writer, obj, fields);
        writer.WriteEndObject();
    }

    private static void Windows(Utf8JsonWriter writer, JsonElement obj)
    {
        if (!obj.TryGetProperty("windows", out var windows)) return;
        writer.WriteStartArray("windows");
        foreach (var window in Items(windows, 4096))
        {
            ValidateObject(window);
            writer.WriteStartObject();
            Scalars(writer, window, "id", "app_id", "title");
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void Screenshots(Utf8JsonWriter writer, JsonElement frames, List<ComputerUseImage> images)
    {
        writer.WriteStartArray("screenshots");
        int remaining = MaxImageBytes;
        foreach (var frame in Items(frames, 4))
        {
            ValidateObject(frame);
            if (!frame.TryGetProperty("id", out var identifier) || identifier.GetString() is not { } id ||
                !ValidId(id) || images.Any(image => image.Id == id) ||
                !frame.TryGetProperty("url", out var source) || source.GetString() is not { } url)
                throw InvalidFrame();

            int comma = url.IndexOf(',');
            if (comma is < 0 or > 32) throw InvalidFrame();
            string mediaType = url[..comma] switch
            {
                "data:image/jpeg;base64" => "image/jpeg",
                "data:image/png;base64" => "image/png",
                "data:image/bmp;base64" => "image/bmp",
                _ => throw InvalidFrame()
            };
            var encoded = url.AsSpan(comma + 1);
            if (encoded.IsEmpty || encoded.Length > (remaining + 2) / 3 * 4 || encoded.Length % 4 != 0)
                throw InvalidFrame();
            byte[] data = Convert.FromBase64String(encoded.ToString());
            if (data.Length > remaining || !encoded.SequenceEqual(Convert.ToBase64String(data))) throw InvalidFrame();
            remaining -= data.Length;
            images.Add(new ComputerUseImage(id, mediaType, data));
            writer.WriteStartObject();
            writer.WriteString("id", id);
            writer.WriteString("url", Attached);
            Scalars(writer, frame, "width", "height", "origin_x", "origin_y", "z_index", "kind");
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void Accessibility(Utf8JsonWriter writer, JsonElement tree)
    {
        ValidateObject(tree);
        writer.WriteStartObject("accessibility");
        Scalars(writer, tree, "available", "reason", "document_text", "focused_element");
        if (tree.TryGetProperty("elements", out var elements))
        {
            var lines = new StringBuilder();
            foreach (var element in Items(elements, 300))
            {
                ValidateObject(element);
                if (lines.Length != 0) lines.Append('\n');
                ElementLine(lines, element);
                if (lines.Length > MaxOutputBytes) throw InvalidFrame();
            }
            writer.WriteString("elements", lines.ToString());
        }
        writer.WriteEndObject();
    }

    private static void ElementLine(StringBuilder line, JsonElement element)
    {
        string? Value(string name) =>
            element.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String &&
                item.GetString() is { Length: > 0 } text ? SingleLine(text) : null;

        if (element.TryGetProperty("depth", out var depth) && depth.ValueKind == JsonValueKind.Number &&
            depth.TryGetInt32(out int level) && level > 0)
            line.Append(' ', 2 * Math.Min(level, 40));
        line.Append(Value("id") ?? "?").Append(' ').Append(Value("control_type_name") ?? Value("role") ?? "?")
            .Append(" \"").Append(Value("name")).Append('"');
        if (Value("value") is { } value) line.Append(" =").Append(value);
        if ((Value("identifier") ?? Value("automation_id")) is { } identifier)
            line.Append(" [identifier=").Append(identifier).Append(']');
        if (element.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False)
            line.Append(" [disabled]");
        foreach (string flag in new[] { "offscreen", "selected", "settable", "resource_backed" })
            if (element.TryGetProperty(flag, out var state) && state.ValueKind == JsonValueKind.True)
                line.Append(" [").Append(flag.Replace('_', '-')).Append(']');
        if (element.TryGetProperty("actions", out var actions))
        {
            var names = Items(actions, 32).Select(item => item.GetString()).OfType<string>()
                .Where(name => name.Length > 0).Select(SingleLine).ToArray();
            if (names.Length != 0) line.Append(" [actions=").AppendJoin(',', names).Append(']');
        }
    }

    private static string SingleLine(string value) =>
        PublicText(value).ReplaceLineEndings(" ").Replace("\"", "\\\"");
}
