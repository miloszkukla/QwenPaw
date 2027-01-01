using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Harness;

public sealed partial class CodexLoop
{
    internal sealed class CodexEvents
    {
        private const int MaxLine = 2 * 1024 * 1024;
        private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 48 };

        private int _count;
        private bool _started, _completed, _failed, _error, _overflow, _hasOutput;
        private string? _answer;
        private TokenUsage? _usage;

        public async Task ReadAsync(Stream stream, Action closing, CancellationToken token)
        {
            var buffer = new byte[16384];
            using var line = new MemoryStream();
            var remaining = 16 * 1024 * 1024;
            int count;
            while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                if ((remaining -= count) < 0) throw new InvalidDataException();
                var start = 0;
                while (start < count)
                {
                    int end = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                    int length = (end == -1 ? count : end) - start;
                    if (line.Length + length > MaxLine) throw new InvalidDataException();
                    line.Write(buffer, start, length);
                    if (end == -1) break;
                    ReadLine(line, closing);
                    line.SetLength(0);
                    start = end + 1;
                }
            }
            if (line.Length != 0) ReadLine(line, closing);
        }

        private void ReadLine(MemoryStream line, Action closing)
        {
            var bytes = line.GetBuffer().AsMemory(0, (int)line.Length);
            if (_count == 0 && bytes.Span.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
            if (bytes.Span.TrimEnd((byte)'\r').IsEmpty) return;
            if (++_count > 8192 || _completed || _failed) throw new InvalidDataException();
            using var document = JsonDocument.Parse(bytes, Strict);
            var root = document.RootElement;
            var type = String(root, "type");
            if (_error && type != "turn.failed") throw new InvalidDataException();
            switch (type)
            {
                case "thread.started" when _count == 1:
                    break;
                case "turn.started" when !_started && !_hasOutput:
                    _started = true;
                    break;
                case "item.started" or "item.updated" or "item.completed":
                    if (!root.TryGetProperty("item", out var item)) throw new InvalidDataException();
                    Item(item, type == "item.completed");
                    break;
                case "turn.completed":
                    if (_answer == null) throw new InvalidDataException();
                    _completed = true;
                    if (root.TryGetProperty("usage", out var usage) && usage.ValueKind != JsonValueKind.Null)
                    {
                        int Count(string name) => !usage.TryGetProperty(name, out var n) ? 0
                            : n.TryGetInt32(out var v) && v >= 0 ? v : throw new InvalidDataException();
                        _usage = new(Count("input_tokens"), Count("output_tokens"), Count("cached_input_tokens"));
                    }
                    closing();
                    break;
                case "error":
                    _error = true;
                    _overflow = IsOverflow(root);
                    closing();
                    break;
                case "turn.failed":
                    _failed = true;
                    _overflow = (!_error || _overflow) && root.TryGetProperty("error", out var reason) && IsOverflow(reason);
                    closing();
                    break;
                default:
                    throw new InvalidDataException();
            }
        }

        private void Item(JsonElement item, bool completed)
        {
            switch (String(item, "type"))
            {
                case "reasoning" or "error" or "todo_list":
                    // CLI warnings are non-fatal error items, distinct from top-level errors.
                    return;
                case "agent_message":
                    if (!completed)
                    {
                        if (item.TryGetProperty("text", out var content) && !string.IsNullOrEmpty(content.GetString()))
                            _hasOutput = true;
                        return;
                    }
                    _hasOutput = true;
                    var phase = item.TryGetProperty("phase", out var p) ? p.GetString() : null;
                    if (phase == "commentary") return;
                    if (_answer != null || phase is not (null or "final_answer")) throw new InvalidDataException();
                    _answer = String(item, "text");
                    return;
                default:
                    // The CLI has no permission to carry out native tool actions in this mode.
                    throw new InvalidDataException();
            }
        }

        public StepResult? Complete(int exitCode, bool sent)
        {
            if (_overflow && !_hasOutput && (_failed || (_error && exitCode != 0))) return null;
            if (!_completed || exitCode != 0 || !sent || _answer == null) throw new InvalidOperationException();
            using var document = JsonDocument.Parse(_answer, Strict);
            var value = document.RootElement;
            if (value.EnumerateObject().Count() != 3) throw new InvalidDataException();
            var answer = String(value, "answer");
            var tool = String(value, "tool");
            var arguments = String(value, "arguments");
            if (answer.Length > 1024 * 1024 || tool.Length > 256 || arguments.Length > 512 * 1024)
                throw new InvalidDataException();
            if (tool.Length != 0)
            {
                if (string.IsNullOrWhiteSpace(tool) || !string.IsNullOrWhiteSpace(answer)) throw new InvalidDataException();
                using var args = JsonDocument.Parse(arguments, Strict);
                if (args.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            }
            else if (!string.IsNullOrWhiteSpace(arguments) && arguments != "{}") throw new InvalidDataException();
            return new(answer, tool, arguments, _usage);
        }

        private static string String(JsonElement element, string name) =>
            element.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
                ? field.GetString()! : throw new InvalidDataException();

        private static bool IsOverflow(JsonElement error)
        {
            if (error.ValueKind != JsonValueKind.Object) return false;
            foreach (var name in new[] { "code", "codex_error_info", "codexErrorInfo" })
                if (error.TryGetProperty(name, out var code) && code.ValueKind != JsonValueKind.Null)
                    return code.ValueKind == JsonValueKind.String && code.GetString() is
                        "context_length_exceeded" or "context_window_exceeded" or "contextWindowExceeded" or "ContextWindowExceeded";
            if (!error.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.String)
                return false;
            var text = message.GetString()!.Trim().TrimEnd('.');
            const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
            return text.StartsWith("Codex ran out of room in the model's context window", comparison)
                || text.StartsWith("Your input exceeds the context window of this model", comparison)
                || text.StartsWith("This model's maximum context length is ", comparison) && text.Contains(" tokens", comparison)
                || text.Equals("context_length_exceeded", comparison) || text.Equals("context length exceeded", comparison)
                || text.Equals("context_window_exceeded", comparison) || text.Equals("context window exceeded", comparison);
        }
    }
}
