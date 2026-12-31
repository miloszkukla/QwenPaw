using System.Text.Json;

namespace QwenPaw.ComputerUse;

internal static class NativeMessages
{
    internal static bool RequiresApproval(string method) => method switch
    {
        "list_apps" or "list_windows" or "end_turn" => false,
        "observe_window" or "click" or "close_window" or "drag" or "invoke_element" or
            "press_key" or "scroll" or "sequence" or "set_value" or "type_text" => true,
        _ => throw new ComputerUseException("unsupported_operation")
    };

    internal static string ReverseId(JsonElement frame)
    {
        if (Text(frame, "method") != "request_app_approval" ||
            Text(frame, "request_id") is not { Length: > 0 and <= 128 } id ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.' and not ':'))
            throw Invalid();
        return id;
    }

    internal static NativeApproval Approval(JsonElement frame, string id, string session, string turn, int deadline)
    {
        Version(frame);
        if (frame.GetPropertyCount() != 5 || !Object(frame, "meta", out var meta) ||
            meta.GetPropertyCount() != 3 || Text(meta, "session_id") != session || Text(meta, "turn_id") != turn ||
            !Integer(meta, "deadline_ms", deadline) || !Object(frame, "params", out var parameters) ||
            parameters.GetPropertyCount() != 5 || !Object(parameters, "identity_evidence", out var evidence) ||
            evidence.GetPropertyCount() != 1)
            throw Invalid();

        var path = Text(evidence, "path");
        var app = Text(parameters, "canonical_app_id");
        var display = Text(parameters, "display_name");
        var risk = Text(parameters, "risk");
        var warning = Text(parameters, "warning");
        if (path == null || app == null || !MatchesPath(app, path) ||
            string.IsNullOrWhiteSpace(display) || display.Length > 512 || UnsafeText(display) ||
            risk is not ("low" or "medium" or "high" or "unknown") ||
            warning == null || warning.Length > 2048 || UnsafeText(warning))
            throw Invalid();
        return new NativeApproval(id, app, display, path, risk, warning);
    }

    // Verify the exact helper evidence lexically. Never resolve a path on the host's filesystem.
    private static bool MatchesPath(string app, string path)
    {
        if (path.Length is 0 or > 4096 || UnsafeText(path))
            return false;
        if (app == "app:" + path)
            return path.StartsWith('/') && path.EndsWith(".app", StringComparison.OrdinalIgnoreCase) &&
                !path.Contains('\\') && path[1..].Split('/').All(p => p is not ("" or "." or ".."));
        if (app != "process:" + path || path.Length < 4 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != '\\' || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;
        return path[3..].Split('\\').All(p => p.Length != 0 && !p.EndsWith('.') && !p.EndsWith(' ') &&
            p.IndexOfAny(['/', ':', '<', '>', '"', '|', '?', '*']) < 0);
    }

    private static bool UnsafeText(string value) =>
        value.Any(c => char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069');

    internal static string? Response(JsonElement frame, string requestId, out JsonElement result)
    {
        result = default;
        if (frame.TryGetProperty("protocol_version", out _))
            Version(frame);
        if (Text(frame, "request_id") != requestId || !frame.TryGetProperty("ok", out var ok) ||
            frame.GetPropertyCount() != (frame.TryGetProperty("protocol_version", out _) ? 4 : 3))
            throw Invalid();
        if (ok.ValueKind == JsonValueKind.True && Object(frame, "result", out result))
            return null;
        if (ok.ValueKind != JsonValueKind.False || !Object(frame, "error", out var error) ||
            Text(error, "code") is not { Length: > 0 } code)
            throw Invalid();
        return SafeCode(code);
    }

    internal static void Version(JsonElement value)
    {
        if (!Integer(value, "protocol_version", 2))
            throw new ComputerUseException("protocol_mismatch");
    }

    private static bool Object(JsonElement obj, string name, out JsonElement item) =>
        obj.TryGetProperty(name, out item) && item.ValueKind == JsonValueKind.Object;

    private static string? Text(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static bool Integer(JsonElement obj, string name, int expected) =>
        obj.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number &&
        item.TryGetInt32(out int actual) && actual == expected;

    internal static ComputerUseException Invalid() => new("invalid_frame");

    // The Rust helper's diagnostics can contain paths, window titles, text or operating-system errors.
    private static string SafeCode(string code) => code switch
    {
        "accessibility_permission_required" or "action_failed" or "app_denied" or "app_forbidden" or
        "app_not_found" or "authentication_failed" or "capture_failed" or "desktop_busy" or "desktop_locked" or
        "element_not_found" or "element_unavailable" or "focus_failed" or "focus_not_editable" or
        "input_failed" or "invalid_request" or "pending_action_changed" or "pending_action_mismatch" or
        "pending_action_unavailable" or "point_outside_viewport" or "postcondition_failed" or
        "postcondition_unavailable" or "protocol_mismatch" or "runtime_disconnected" or "runtime_unavailable" or
        "screen_recording_permission_required" or "semantic_edit_required" or "stale_observation" or
        "stale_window" or "target_not_at_point" or "unknown_screenshot" or "unsupported_operation" or
        "user_intervention" or "visual_unavailable" or "window_not_capturable" or "window_not_found" => code,
        _ => "native_error"
    };
}
