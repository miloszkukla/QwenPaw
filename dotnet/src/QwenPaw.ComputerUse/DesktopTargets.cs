using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QwenPaw.ComputerUse;

internal static class AppIdentity
{
    internal static bool Valid(string? id, string? name = null)
    {
        if (id is not { Length: > 4 and <= 4096 } || Unsafe(id) ||
            name != null && (string.IsNullOrWhiteSpace(name) || name.Length > 512 || Unsafe(name)))
            return false;
        if (id.StartsWith("app:/", StringComparison.Ordinal))
            return id.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && !id.Contains('\\') &&
                id[5..].Split('/').All(p => p is not ("" or "." or ".."));
        if (!id.StartsWith("process:", StringComparison.Ordinal) || id.Length < 15 ||
            !char.IsAsciiLetter(id[8]) || id[9] != ':' || id[10] != '\\' ||
            !id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        return id[11..].Split('\\').All(p => p.Length != 0 && !p.EndsWith('.') && !p.EndsWith(' ') &&
            p.IndexOfAny(['/', ':', '*', '?', '"', '<', '>', '|']) < 0);
    }

    private static bool Unsafe(string text) => text.Any(c => char.IsControl(c) ||
        char.GetUnicodeCategory(c) == UnicodeCategory.Format) ||
        text.Contains("qwenpaw", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("keychain access", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("windows security", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Private to a single serialized turn. No native handle supplied by the caller is trusted.</summary>
internal sealed class DesktopTargets
{
    private readonly Dictionary<string, string> _apps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _windows = new(StringComparer.Ordinal);
    private Observation? _current;

    private sealed record Observation(string Id, string Window, string App)
    {
        internal readonly Dictionary<string, string> Elements = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, string> Screens = new(StringComparer.Ordinal);
    }

    private static ComputerUseException Invalid() => new("invalid_frame");

    internal void Clear()
    {
        _current = null;
        _apps.Clear();
        _windows.Clear();
    }

    internal AppApproval Launch(DesktopChat chat, string requested)
    {
        _current = null;
        if (!_apps.TryGetValue(requested, out var name))
            throw new ComputerUseException("app_not_found");
        return new(chat, "launch_app", requested, name, requested[(requested.IndexOf(':') + 1)..],
            "high", "Start this application on the local desktop.");
    }

    private static string? Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Window titles may contain document text. Discovery discloses only identities and selection IDs.
    private JsonElement Discover(JsonElement result, bool apps)
    {
        _windows.Clear();
        List<object> Windows(JsonElement container, string? expected)
        {
            if (!container.TryGetProperty("windows", out var windows) || windows.ValueKind != JsonValueKind.Array ||
                windows.GetArrayLength() > 4096) throw Invalid();
            var safe = new List<object>();
            foreach (var window in windows.EnumerateArray())
            {
                string? app = Field(window, "app_id");
                if (app == null || !AppIdentity.Valid(app) || expected != null && app != expected) continue;
                if (Field(window, "id") is not { Length: > 0 and <= 128 } id ||
                    id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_') ||
                    _windows.Count >= 4096 || !_windows.TryAdd(id, app)) throw Invalid();
                safe.Add(new { id, app_id = app });
            }
            return safe;
        }

        if (!apps) return JsonSerializer.SerializeToElement(new { windows = Windows(result, null) });
        _apps.Clear();
        if (!result.TryGetProperty("apps", out var list) || list.ValueKind != JsonValueKind.Array ||
            list.GetArrayLength() > 4096) throw Invalid();
        var catalog = new List<object>();
        foreach (var item in list.EnumerateArray())
        {
            string? id = Field(item, "id"), name = Field(item, "display_name");
            if (id == null || name == null || !AppIdentity.Valid(id, name)) continue;
            if (!_apps.TryAdd(id, name)) throw Invalid();
            var windows = Windows(item, id);
            catalog.Add(new { id, display_name = name, is_running = windows.Count > 0, windows });
        }
        return JsonSerializer.SerializeToElement(new { apps = catalog });
    }

    internal (JsonElement Parameters, string? App, string? Window) Prepare(ToolCommand command)
    {
        var parameters = command.Parameters;
        if (command.Method == "observe_window")
        {
            _current = null;
            string window = parameters.GetProperty("window_id").GetString()!;
            if (!_windows.TryGetValue(window, out var app))
                throw new ComputerUseException("window_not_found");
            return (parameters, app, window);
        }
        if (!command.RequiresObservation) return (parameters, null, null);
        var previous = _current ?? throw new ComputerUseException("observation_required");
        _current = null;
        var body = JsonObject.Create(parameters)!;
        body["observation_id"] = previous.Id;
        foreach (var property in parameters.EnumerateObject())
        {
            if (property.Name is "element_id" or "source_element_id" or "target_element_id" or "screenshot_id")
            {
                bool image = property.Name == "screenshot_id";
                var ids = image ? previous.Screens : previous.Elements;
                if (!ids.TryGetValue(property.Value.GetString()!, out var native))
                    throw new ComputerUseException(image ? "unknown_screenshot" : "stale_element");
                body[property.Name] = native;
            }
        }
        return (JsonSerializer.SerializeToElement(body), previous.App, previous.Window);
    }

    internal ComputerUseResult Accept(ToolCommand command, JsonElement result, string? app, string? window)
    {
        if (result.ValueKind != JsonValueKind.Object) throw Invalid();
        if (command.Method is "list_apps" or "list_windows")
            return ToolAdapter.Format(command, Discover(result, command.Method == "list_apps"));
        if (app == null || window == null) throw Invalid();
        if (!result.TryGetProperty("observation_id", out _))
        {
            if (command.Method == "observe_window" || result.TryGetProperty("screenshots", out _) ||
                result.TryGetProperty("accessibility", out _)) throw Invalid();
            // The helper may report a different window at handoff. Require discovery and approval anew.
            if (result.TryGetProperty("window", out _))
            {
                _windows.Clear();
                var receipt = JsonObject.Create(result)!;
                receipt.Remove("window");
                receipt["next_action"] = "list_windows";
                result = JsonSerializer.SerializeToElement(receipt);
            }
            return ToolAdapter.Format(command, result);
        }
        if (Field(result, "observation_id") is not { Length: > 0 and <= 256 } token ||
            !result.TryGetProperty("window", out var surface) || Field(surface, "app_id") != app ||
            Field(surface, "id") != window) throw Invalid();

        var current = new Observation(token, window, app);
        var payload = JsonObject.Create(result)!;
        payload.Remove("observation_id");
        // Upstream reuses e.g. ax-0 in different snapshots. Mint fresh references for each observation.
        string prefix = Guid.NewGuid().ToString("N")[..16];
        Alias(payload["accessibility"]?["elements"], current.Elements, "e", 300);
        if (payload["accessibility"] is JsonObject tree && tree["focused_element"] is JsonValue focused)
        {
            string line = focused.GetValue<string>();
            int split = line.IndexOf(' ');
            string? reference = split <= 0 ? null : current.Elements.FirstOrDefault(p => p.Value == line[..split]).Key;
            if (reference == null) tree.Remove("focused_element");
            else tree["focused_element"] = reference + line[split..];
        }
        if (command.Method == "observe_window") Alias(payload["screenshots"], current.Screens, "s", 4);
        var response = ToolAdapter.Format(command, JsonSerializer.SerializeToElement(payload));
        if (response.Success) _current = current;
        return response;

        void Alias(JsonNode? list, Dictionary<string, string> map, string kind, int limit)
        {
            if (list == null) return;
            if (list is not JsonArray array || array.Count > limit) throw Invalid();
            foreach (var entry in array)
            {
                if (entry?["id"]?.GetValue<string>() is not { Length: > 0 and <= 128 } id) throw Invalid();
                string alias = $"{kind}-{prefix}-{map.Count}";
                map.Add(alias, id);
                entry["id"] = alias;
            }
        }
    }
}
