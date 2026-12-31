using System.Text;
using System.Text.Json;

namespace QwenPaw.ComputerUse;

internal static partial class ToolAdapter
{
    internal static ToolCommand Parse(JsonElement input)
    {
        try
        {
            var fields = new Arguments(input);
            string action = fields.String("action", 32);
            string method = action;
            int deadline = action is "wait" or "stop" ? 10000 : fields.Integer("timeout_ms", 100, 30000, 10000);
            int cost = 1;
            Dictionary<string, object> parameters = new(StringComparer.Ordinal);

            switch (action)
            {
                case "wait":
                    parameters["wait_ms"] = fields.Integer("wait_ms", 0, 30000, 500);
                    break;
                case "list_apps":
                case "stop":
                case "close_window":
                    break;
                case "list_windows" when !fields.Has("app"):
                    break;
                case "list_windows":
                case "launch_app":
                    string app = fields.String("app", 4096);
                    if (app != app.Trim() || app.Any(char.IsControl)) throw InvalidRequest();
                    parameters["app"] = app;
                    break;
                case "observe_window":
                    parameters["window_id"] = fields.Id("window_id");
                    break;
                case "click":
                case "double_click":
                case "right_click":
                    method = "click";
                    if (fields.Has("element_id"))
                        parameters["element_id"] = fields.Id("element_id");
                    else
                        AddPoint(fields, parameters);
                    string button = action == "right_click" ? "right" :
                        fields.Has("button") ? fields.String("button", 6) : "left";
                    if (button is not ("left" or "right" or "middle")) throw InvalidRequest();
                    parameters["button"] = button;
                    parameters["count"] = action == "double_click" ? 2 : fields.Integer("count", 1, 3, 1);
                    break;
                case "scroll":
                    AddPoint(fields, parameters);
                    int delta = fields.Integer("delta_y", -1200, 1200);
                    if (delta == 0) throw InvalidRequest();
                    parameters["delta_y"] = delta;
                    break;
                case "drag":
                    if (fields.Has("source_element_id"))
                    {
                        parameters["source_element_id"] = fields.Id("source_element_id");
                        parameters["target_element_id"] = fields.Id("target_element_id");
                    }
                    else
                    {
                        parameters["screenshot_id"] = fields.Id("screenshot_id");
                        foreach (var name in new[] { "start_x", "start_y", "end_x", "end_y" })
                            parameters[name] = fields.Coordinate(name);
                    }
                    break;
                case "type":
                    method = "type_text";
                    parameters["text"] = fields.Text("text");
                    break;
                case "press_key":
                    parameters["key"] = fields.Key();
                    break;
                case "sequence":
                    var steps = Steps(fields.Take("steps"));
                    cost = steps.Count;
                    parameters["steps"] = steps;
                    break;
                case "invoke":
                case "begin_text_edit":
                case "set_value":
                    method = action == "set_value" ? "set_value" : "invoke_element";
                    parameters["element_id"] = fields.Id("element_id");
                    if (action == "begin_text_edit") parameters["expects_text_input"] = true;
                    if (action == "set_value") parameters["value"] = fields.Text("value", allowEmpty: true);
                    break;
                default:
                    throw InvalidRequest();
            }

            fields.Finish();
            bool observed = method is not ("wait" or "stop" or "list_apps" or "list_windows" or "launch_app" or "observe_window");
            return new ToolCommand(action, method, JsonSerializer.SerializeToElement(parameters), deadline, cost, observed);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw InvalidRequest();
        }
    }

    private static void AddPoint(Arguments fields, Dictionary<string, object> parameters)
    {
        parameters["screenshot_id"] = fields.Id("screenshot_id");
        parameters["x"] = fields.Coordinate("x");
        parameters["y"] = fields.Coordinate("y");
    }

    private static List<object> Steps(JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.String)
        {
            string encoded = input.GetString()!;
            if (encoded.Length > 16384) throw InvalidRequest();
            using var document = JsonDocument.Parse(encoded, new JsonDocumentOptions
            {
                MaxDepth = 3, AllowDuplicateProperties = false
            });
            input = document.RootElement.Clone();
        }
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() is < 1 or > 20)
            throw InvalidRequest();

        int characters = 0;
        List<object> steps = [];
        foreach (var item in input.EnumerateArray())
        {
            var fields = new Arguments(item);
            string action = fields.String("action", 16);
            if (action == "type")
            {
                string text = fields.Text("text");
                characters += text.EnumerateRunes().Count();
                if (characters > 512) throw InvalidRequest();
                steps.Add(new { action, text });
            }
            else if (action == "press_key")
                steps.Add(new { action, key = fields.Key() });
            else
                throw InvalidRequest();
            fields.Finish();
        }
        return steps;
    }

    private static bool ValidId(string value) =>
        value.Length is > 0 and <= 128 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.');

    private static ComputerUseException InvalidRequest() => new("invalid_request");

    // Consume a field once and reject leftovers, including private host metadata and mixed target modes.
    private sealed class Arguments
    {
        private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

        internal Arguments(JsonElement input)
        {
            if (input.ValueKind != JsonValueKind.Object) throw InvalidRequest();
            foreach (var property in input.EnumerateObject())
            {
                if (_values.Count >= 8 || property.Name.Length > 32 || !_values.TryAdd(property.Name, property.Value))
                    throw InvalidRequest();
            }
        }

        internal bool Has(string name) => _values.ContainsKey(name);

        internal JsonElement Take(string name) =>
            _values.Remove(name, out var item) ? item : throw InvalidRequest();

        internal void Finish()
        {
            if (_values.Count != 0) throw InvalidRequest();
        }

        internal int Integer(string name, int min, int max, int? fallback = null)
        {
            if (fallback.HasValue && !Has(name)) return fallback.Value;
            var value = Take(name);
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number) ||
                number < min || number > max)
                throw InvalidRequest();
            return number;
        }

        // Native screenshots have a longest edge of 1,600 pixels. The helper also checks actual dimensions.
        internal int Coordinate(string name) => Integer(name, 0, 1599);

        internal string String(string name, int max, bool allowEmpty = false)
        {
            var value = Take(name);
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text ||
                text.Length > max || (!allowEmpty && text.Length == 0))
                throw InvalidRequest();
            return text;
        }

        internal string Id(string name)
        {
            string value = String(name, 128);
            return ValidId(value) ? value : throw InvalidRequest();
        }

        internal string Text(string name, bool allowEmpty = false)
        {
            string value = String(name, 16384, allowEmpty);
            if (value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
                throw InvalidRequest();
            return value;
        }

        internal string Key()
        {
            string key = String("key", 64);
            string[] chord = key.Split('+', StringSplitOptions.TrimEntries);
            if (chord.Length > 4 || key.Any(char.IsControl) ||
                chord.Any(k => k.Length == 0 || !k.All(char.IsAsciiLetterOrDigit)))
                throw InvalidRequest();
            return string.Join('+', chord);
        }
    }
}
