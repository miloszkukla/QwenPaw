using System.Globalization;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Batch;

internal sealed class BatchError(string message, bool fatal = false) : Exception(message)
{
    internal bool Fatal { get; } = fatal;
}

internal sealed record BatchStep(string Name, JsonElement Arguments, bool Stop, TimeSpan Wait);

internal sealed record BatchPlan(BatchStep[] Steps, Dictionary<string, int> Labels, JsonElement Inputs,
    bool LastOnly, int Limit)
{
    internal const int MaxBytes = 256 * 1024;
    internal static readonly JsonDocumentOptions Json = new() { AllowDuplicateProperties = false, MaxDepth = 24 };
    private static readonly JsonElement Empty = JsonElement.Parse("{}");

    internal static async Task<BatchPlan> ReadAsync(string json, ExecuteTool dispatch, CancellationToken token)
    {
        JsonElement request = Parse(json);
        Only(request, "actions", "file_path", "args", "stop_on_error", "last_only", "maxstep");
        bool stop = Flag(request, "stop_on_error", true);
        bool lastOnly = Flag(request, "last_only", false);
        int limit = ToolBatch.MaxSteps;
        if (request.TryGetProperty("maxstep", out var count) &&
            (!int.TryParse(count.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out limit) ||
             limit is < 1 or > ToolBatch.MaxSteps))
            throw new BatchError($"maxstep must be a positive integer up to {ToolBatch.MaxSteps}.");

        var inputs = request.TryGetProperty("args", out var args) ? Unwrap(args) : Empty;
        if (inputs.ValueKind != JsonValueKind.Object) throw new BatchError("args must be an object or JSON object string.");
        var actions = request.TryGetProperty("actions", out var inline) ? Unwrap(inline) : default;
        if (request.TryGetProperty("file_path", out var file))
        {
            if (actions.ValueKind != JsonValueKind.Undefined)
                throw new BatchError("Provide either actions or file_path.");
            actions = await ReadFileAsync(file, dispatch, token).ConfigureAwait(false);
        }
        if (actions.ValueKind != JsonValueKind.Array || actions.GetArrayLength() is < 1 or > ToolBatch.MaxActions)
            throw new BatchError($"Provide an array of 1 to {ToolBatch.MaxActions} actions.");

        var steps = new List<BatchStep>();
        var labels = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var action in actions.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            Only(action, "tool_name", "tool", "arguments", "args", "stop_on_error", "wait");
            string name = Name(Alias(action, "tool_name", "tool"), "tool_name");
            if (name.Equals(ToolBatch.Name, StringComparison.OrdinalIgnoreCase))
                throw new BatchError("Recursive run_tool_batch is not allowed.");
            var payload = Alias(action, "arguments", "args");
            if (payload.ValueKind == JsonValueKind.Undefined) payload = Empty;
            if (payload.ValueKind != JsonValueKind.Object) throw new BatchError("Action arguments must be an object.");
            switch (name)
            {
                case "label":
                    Only(payload, "name");
                    string label = Name(Required(payload, "name"), "label name");
                    if (!labels.TryAdd(label, steps.Count)) throw new BatchError($"Duplicate label {label}.");
                    break;
                case "goto":
                    Only(payload, "label", "condition");
                    Name(Required(payload, "label"), "goto label");
                    break;
                case "set_var":
                    Only(payload, "expr");
                    if (Required(payload, "expr").ValueKind != JsonValueKind.String)
                        throw new BatchError("set_var requires a string expr.");
                    break;
            }
            References.ValidateInputs(payload, inputs);
            steps.Add(new(name, payload, Flag(action, "stop_on_error", stop), WaitTime(action)));
        }
        foreach (var step in steps.Where(s => s.Name == "goto"))
        {
            string target = step.Arguments.GetProperty("label").GetString()!.Trim();
            if (!labels.ContainsKey(target)) throw new BatchError($"Unknown label {target}.");
        }
        return new(steps.ToArray(), labels, inputs, lastOnly, limit);
    }

    private static async Task<JsonElement> ReadFileAsync(JsonElement file, ExecuteTool dispatch, CancellationToken token)
    {
        if (file.ValueKind != JsonValueKind.String) throw new BatchError("file_path must be a string.");
        string path = file.GetString()!.Replace('\\', '/');
        if (path.Length > 1024 || path.Any(char.IsControl) || path.Contains(':') ||
            path.Split('/').Any(s => s is "" or "." or ".." || s.Trim() != s) ||
            !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new BatchError("Use a workspace-relative .json file_path.");
        var reply = await ToolBatch.InvokeAsync("read_file", JsonSerializer.Serialize(new { file_path = path }),
            dispatch, token).ConfigureAwait(false);
        if (reply.IsError) throw new BatchError("The host could not read the batch file.");
        var document = Parse(reply.Text);
        if (document.ValueKind == JsonValueKind.Array) return document;
        if (document.ValueKind == JsonValueKind.Object && document.TryGetProperty("actions", out var actions)) return actions;
        throw new BatchError("A batch file must contain an array or an object with an actions array.");
    }

    private static JsonElement Unwrap(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? Parse(value.GetString()!) : value;

    private static JsonElement Parse(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxBytes || Encoding.UTF8.GetByteCount(value) > MaxBytes)
            throw new BatchError("Batch input must contain JSON up to 256 KiB.");
        return JsonElement.Parse(value, Json);
    }

    private static string Name(JsonElement value, string field)
    {
        string? text = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(text) || text.Length > 128 ||
            text.Any(c => char.IsControl(c) || c is '$' or '{' or '}'))
            throw new BatchError($"Provide a static {field} up to 128 characters.");
        return text;
    }

    private static JsonElement Required(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) ? value : throw new BatchError($"Missing {key}.");

    private static JsonElement Alias(JsonElement obj, string key, string alias)
    {
        bool named = obj.TryGetProperty(key, out var value);
        if (!obj.TryGetProperty(alias, out var other)) return value;
        if (named) throw new BatchError($"Provide either {key} or {alias}.");
        return other;
    }

    private static bool Flag(JsonElement obj, string key, bool fallback)
    {
        if (!obj.TryGetProperty(key, out var flag)) return fallback;
        return flag.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? flag.GetBoolean() : throw new BatchError($"{key} must be a boolean.");
    }

    private static TimeSpan WaitTime(JsonElement obj)
    {
        if (!obj.TryGetProperty("wait", out var wait)) return TimeSpan.Zero;
        if (!double.TryParse(wait.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds) || seconds is < 0 or > 60)
            throw new BatchError("wait must be from 0 to 60 seconds.");
        return TimeSpan.FromSeconds(seconds);
    }

    private static void Only(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object || obj.EnumerateObject().Any(p => !names.Contains(p.Name)))
            throw new BatchError("Expected an object with supported batch fields.");
    }
}
