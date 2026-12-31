using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Batch;

internal sealed class Execution(BatchPlan plan, ExecuteTool dispatch)
{
    private readonly References _scope = new(plan.Inputs, plan.Steps.Length);
    private readonly List<JsonElement> _results = [];
    private readonly List<Attachment> _files = [];
    private int _attachmentBytes = 8 * 1024 * 1024;
    private int _resultBytes = 2 * 1024 * 1024;
    private int _completed;
    private string? _firstError;

    internal async Task<ChatMessage> RunAsync(string id, CancellationToken token)
    {
        int position = 0;
        var remainingWait = TimeSpan.FromMinutes(5);
        while (position < plan.Steps.Length)
        {
            token.ThrowIfCancellationRequested();
            int index = position++;
            var step = plan.Steps[index];
            bool fatal = false;
            JsonElement result;
            try
            {
                if (_results.Count >= plan.Limit)
                    throw new BatchError($"Exceeded maximum execution steps ({plan.Limit}).", fatal: true);
                if (step.Wait > remainingWait)
                    throw new BatchError("Batch wait budget exhausted.", fatal: true);
                result = await ExecuteStepAsync(step, index, token).ConfigureAwait(false);
                int bytes = Encoding.UTF8.GetByteCount(result.GetRawText());
                if (bytes > BatchPlan.MaxBytes || (_resultBytes -= bytes) < 0)
                    throw new BatchError("Batch result size limit exceeded.", fatal: true);
                if (step.Name == "goto" && result.GetProperty("jumped").GetBoolean())
                    position = plan.Labels[result.GetProperty("label").GetString()!];
            }
            catch (BatchError ex)
            {
                fatal = ex.Fatal;
                result = Error(index, step.Name, ex.Message);
            }
            catch (ArithmeticException ex)
            {
                result = Error(index, step.Name, ex is DivideByZeroException
                    ? "Division by zero in expression." : "Numeric expression is outside the supported range.");
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
            {
                result = Error(index, step.Name, "Invalid JSON value, expression or nesting depth.");
            }
            token.ThrowIfCancellationRequested();
            _results.Add(result);
            _scope.Latest[index] = result;
            if (result.GetProperty("ok").GetBoolean()) _completed++;
            else
            {
                _firstError ??= result.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                    ? error.GetString() : "Tool call failed.";
                if (fatal || step.Stop) break;
            }
            if (step.Wait > TimeSpan.Zero)
            {
                remainingWait -= step.Wait;
                await Task.Delay(step.Wait, token).ConfigureAwait(false);
            }
        }

        token.ThrowIfCancellationRequested();
        var summary = new Dictionary<string, object?>
        {
            ["ok"] = _firstError == null,
            ["total"] = plan.Steps.Length,
            ["completed"] = _completed
        };
        if (plan.LastOnly) summary["last_step_result"] = _results[^1];
        else summary["results"] = _results;
        if (_firstError != null) summary["error"] = _firstError;
        return new(Role.Tool, JsonSerializer.Serialize(summary), ToolCallId: id, ToolName: ToolBatch.Name,
            Attachments: _files.Count == 0 ? null : _files.ToArray(), IsError: _firstError != null);
    }

    private async Task<JsonElement> ExecuteStepAsync(BatchStep action, int step, CancellationToken token)
    {
        string tool = action.Name;
        switch (tool)
        {
            case "label":
                return JsonSerializer.SerializeToElement(new
                {
                    step,
                    tool_name = tool,
                    ok = true,
                    label = action.Arguments.GetProperty("name").GetString()!.Trim()
                });
            case "goto":
                return JsonSerializer.SerializeToElement(new
                {
                    step,
                    tool_name = tool,
                    ok = true,
                    label = action.Arguments.GetProperty("label").GetString()!.Trim(),
                    jumped = Expression.Condition(action.Arguments, _scope)
                });
            case "set_var":
                var (name, value) = Expression.Assign(action.Arguments.GetProperty("expr").GetString()!, _scope);
                _scope.Variables[name] = value;
                return JsonSerializer.SerializeToElement(new { step, tool_name = tool, ok = true, name, value });
            default:
                string arguments = _scope.Expand(action.Arguments);
                var response = await ToolBatch.InvokeAsync(tool, arguments, dispatch, token).ConfigureAwait(false);
                return Normalize(response, step, tool);
        }
    }

    private JsonElement Normalize(ChatMessage reply, int step, string tool)
    {
        var fields = new Dictionary<string, object?> { ["step"] = step, ["tool_name"] = tool };
        bool ok = !reply.IsError;
        try
        {
            var json = JsonElement.Parse(reply.Text, BatchPlan.Json);
            if (json.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in json.EnumerateObject())
                    if (field.Name is not ("step" or "tool_name" or "ok" or "_raw_blocks"))
                        fields[field.Name] = field.Value;
                ok &= json.TryGetProperty("ok", out var flag) ? flag.ValueKind == JsonValueKind.True : !fields.ContainsKey("error");
            }
            else fields["value"] = json;
        }
        catch (JsonException)
        {
            ok &= !reply.Text.StartsWith("error:", StringComparison.OrdinalIgnoreCase) &&
                !reply.Text.StartsWith("command failed ", StringComparison.OrdinalIgnoreCase);
            fields[ok ? "text" : "error"] = reply.Text;
        }
        fields["ok"] = ok;
        if (!ok) fields.TryAdd("error", "Tool call failed.");
        if (reply.Attachments is { Length: > 0 } files)
        {
            if (files.Length > 16 - _files.Count || files.Any(file => file?.Name is not { Length: <= 256 } ||
                file.MediaType is not { Length: <= 128 } || file.DataBase64 == null ||
                (_attachmentBytes -= file.DataBase64.Length) < 0))
                throw new BatchError("Invalid attachments or attachment budget exhausted.", fatal: true);
            _files.AddRange(files);
            fields["files"] = files.Select(file => new { name = file.Name, media_type = file.MediaType });
        }
        return JsonSerializer.SerializeToElement(fields);
    }

    private static JsonElement Error(int step, string tool, string error) =>
        JsonSerializer.SerializeToElement(new { step, tool_name = tool, ok = false, error });
}
