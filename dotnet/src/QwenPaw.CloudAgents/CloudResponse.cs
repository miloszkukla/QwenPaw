using System.Text;
using System.Text.Json;

namespace QwenPaw.CloudAgents;

/// <summary>Project only text and task status. Remote tool arguments, reasoning and attachments remain private.</summary>
internal sealed class CloudResponse(string? initialContext, string? secret, Action<CloudProgress>? progress)
{
    private const int MaxText = 65536;
    private readonly Dictionary<string, int> _artifacts = new(StringComparer.Ordinal);
    private readonly List<StringBuilder> _answer = [];
    private readonly StringBuilder _status = new();
    private readonly StringBuilder _rawText = new();
    private string _context = initialContext ?? "";
    private string _task = "";
    private string _state = "";
    private int _events;
    private bool _conclusive;
    internal bool Done { get; set; }

    internal void Accept(JsonElement packet)
    {
        if (++_events > 1024)
            throw CloudAgentException.Limit();
        if (packet.Field("error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            packet.Field("jsonrpc").ValueKind != JsonValueKind.Undefined && packet.Text("jsonrpc") != "2.0" ||
            packet.Field("id") is { ValueKind: not JsonValueKind.Undefined } id &&
                (id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out int n) || n != 1))
            throw CloudAgentException.Invalid();

        var data = packet.Field("result");
        if (data.ValueKind == JsonValueKind.Undefined) data = packet;
        if (data.Field("error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw CloudAgentException.Invalid();
        string? kind = null;
        foreach (string key in new[] { "task", "message", "statusUpdate", "artifactUpdate" })
        {
            var value = data.Field(key);
            if (value.ValueKind == JsonValueKind.Undefined) continue;
            if (kind != null || value.ValueKind != JsonValueKind.Object)
                throw CloudAgentException.Invalid();
            Identify(value.Text("contextId", 512), ref _context);
            Identify(value.Text(key == "task" ? "id" : "taskId", 512), ref _task);
            switch (key)
            {
                case "message":
                    Add(value, "");
                    _conclusive = true;
                    kind = "message";
                    break;
                case "artifactUpdate":
                    var artifact = value.Field("artifact");
                    if (artifact.ValueKind != JsonValueKind.Object) throw CloudAgentException.Invalid();
                    Add(artifact, artifact.Text("artifactId", 512), value.Field("append").ValueKind != JsonValueKind.False);
                    _conclusive = value.Flag("lastChunk");
                    kind = "artifact_update";
                    break;
                case "task":
                    Status(value.Field("status"), true);
                    foreach (var item in value.Items("artifacts", 128))
                        Add(item, item.Text("artifactId", 512), false);
                    kind = "task";
                    break;
                default:
                    var metadata = value.Field("metadata");
                    kind = metadata.Text("message_type", 64) switch
                    {
                        "thinking" => "thinking",
                        "tool_use" => "tool_started",
                        "tool_result" => metadata.Flag("is_error") ? "tool_error" : "tool_done",
                        _ => "status_update"
                    };
                    Status(value.Field("status"), kind == "status_update");
                    _conclusive |= value.Flag("final");
                    break;
            }
        }
        if (kind == null) throw CloudAgentException.Invalid();
        if (progress != null)
            progress(new(kind, _state, _events, Preview()));
    }

    private void Identify(string candidate, ref string current)
    {
        if (candidate == "") return;
        if (current != "" && candidate != current || candidate.Any(c =>
            !char.IsAsciiLetterOrDigit(c) && c is not ('.' or ':' or '-' or '_' or '/' or '@' or '=' or '+')))
            throw CloudAgentException.Invalid();
        current = Guard(candidate);
    }

    private void Status(JsonElement status, bool visible)
    {
        string state = status.Text("state", 64);
        if (state.Length > 0)
        {
            string code = Normalize(state);
            _conclusive = code switch
            {
                "COMPLETED" or "FAILED" or "CANCELED" or "CANCELLED" or "REJECTED" or "INPUT_REQUIRED" or "AUTH_REQUIRED" => true,
                "SUBMITTED" or "WORKING" or "UNSPECIFIED" or "UNKNOWN" => false,
                _ => throw CloudAgentException.Invalid()
            };
            _state = Guard(state);
        }
        if (!visible) return;
        string text = Parts(status.Field("message"));
        if (text == "") return;
        if (_status.Length > 0) _status.Append('\n');
        if (_status.Length + text.Length > MaxText) throw CloudAgentException.Limit();
        _status.Append(text);
    }

    private string Parts(JsonElement value)
    {
        string text = string.Concat(value.Items("parts", 128).Select(part => part.Text("text", MaxText)));
        if (_rawText.Length + text.Length > MaxText)
            throw CloudAgentException.Limit();
        if (text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw CloudAgentException.Invalid();
        _rawText.Append(text);
        if (secret != null && text.Length != 0)
        {
            int from = Math.Max(0, _rawText.Length - text.Length - secret.Length);
            Guard(_rawText.ToString(from, _rawText.Length - from));
        }
        return text;
    }

    private void Add(JsonElement block, string id, bool append = true)
    {
        string text = Parts(block);
        if (text == "") return;
        if (id == "" || !_artifacts.TryGetValue(id, out int index))
        {
            index = _answer.Count;
            if (id != "") _artifacts.Add(id, index);
            _answer.Add(new());
        }
        if (!append) _answer[index].Clear();
        _answer[index].Append(text);
    }

    private string Answer() => Guard(_answer.Count == 0 ? _status.ToString() : string.Concat(_answer));

    private string Guard(string text)
    {
        if (secret != null && text.Contains(secret, StringComparison.Ordinal))
            throw CloudAgentException.Secret();
        return text;
    }

    private string Preview()
    {
        string text = Answer();
        int count = Math.Min(4096, text.Length);
        if (count > 0 && char.IsHighSurrogate(text[count - 1])) count--;
        // A bearer echoed over multiple events must never be exposed one piece at a time.
        if (secret != null)
            for (int i = Math.Max(0, count - secret.Length + 1); i < count; i++)
                if (secret.AsSpan().StartsWith(text.AsSpan(i, count - i), StringComparison.Ordinal))
                {
                    count = i;
                    break;
                }
        return text[..count];
    }

    internal CloudResult Finish(bool streaming)
    {
        if (_events == 0 || streaming && !Done && !_conclusive)
            throw new CloudAgentException("The cloud agent stream ended without a final result. Check status before retrying.");
        string text = Answer();
        if (text == "" && _state == "") throw CloudAgentException.Invalid();
        return new(text.Length > 0 ? text : "[" + _state + "]", _task, _context, _state, _events);
    }

    internal static string Normalize(string state)
    {
        string value = state.Replace('-', '_').ToUpperInvariant();
        return value.StartsWith("TASK_STATE_", StringComparison.Ordinal) ? value[11..] : value;
    }
}