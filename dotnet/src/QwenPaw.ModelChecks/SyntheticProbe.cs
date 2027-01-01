using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.ModelChecks;

internal static class SyntheticProbe
{
    // Upstream multimodal_prober.py fixture, a uniform 32 × 32 RGB PNG. The filename gives away no colour.
    private const string Image =
        "iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAAJ0lEQVR42u3NsQkAAAjA" +
        "sP7/tF7hIASyp6lTCQQCgUAgEAgEgi/BAjLD/C5w/SM9AAAAAElFTkSuQmCC";

    private const string ToolName = "qwenpaw_probe";
    private const string Code = "PAW_42";
    private static readonly ToolDefinition Definition = new(ToolName,
        "An in-memory diagnostic that acknowledges a fixed test code. It has no side effects.",
        """
        {
          "type": "object",
          "properties": {"code": {"type": "string", "enum": ["PAW_42"]}},
          "required": ["code"],
          "additionalProperties": false
        }
        """);

    internal static TurnRequest Create(ProviderProfile profile, string? agentId, ModelProbe probe)
    {
        string prompt = probe switch
        {
            ModelProbe.Text => "Reply with only the word OK.",
            ModelProbe.Tools => "Call qwenpaw_probe exactly once with the code PAW_42. Do not write a text response.",
            ModelProbe.Image => "What is the single dominant color of this image? Reply with only the color name.",
            ModelProbe.Structured => """Reply with only the JSON object {"code":"PAW_42","count":2}. No markdown or explanation.""",
            _ => throw new ArgumentOutOfRangeException(nameof(probe))
        };
        var user = new ChatMessage(Role.User, prompt,
            Attachments: probe == ModelProbe.Image ? [new("probe.png", "image/png", Image)] : null);
        // Both native loops enforce their step limit before publishing a tool request. The reader stops at
        // the first assistant call, before the next iterator step can invoke anything or ask for another turn.
        return new(profile, [user], probe == ModelProbe.Tools ? [Definition] : [],
            MaxSteps: probe == ModelProbe.Tools ? 2 : 1, AgentId: agentId);
    }

    internal static bool IsExpected(ToolCall? call)
    {
        return call is { Name: ToolName, Id.Length: > 0 and <= 256, Arguments.Length: > 0 and <= 1024 }
            && !string.IsNullOrWhiteSpace(call.Id) && ExactObject(call.Arguments, false);
    }

    internal static ChatMessage Receipt(string? id, bool valid) => new(Role.Tool,
        valid ? """{"received":true,"code":"PAW_42"}""" : """{"received":false}""",
        ToolCallId: id, ToolName: ToolName, IsError: !valid);

    internal static bool Matches(ModelProbe probe, string answer, bool validCall) => probe switch
    {
        ModelProbe.Text => !string.IsNullOrWhiteSpace(answer),
        ModelProbe.Tools => validCall,
        ModelProbe.Image => answer.Trim().TrimEnd('.', '!', '。', '！').ToLowerInvariant() is
            "red" or "scarlet" or "crimson" or "vermilion" or "maroon" or "红" or "红色" or "紅" or "紅色",
        ModelProbe.Structured => ExactObject(answer, true),
        _ => false
    };

    private static bool ExactObject(string text, bool structured)
    {
        try
        {
            var obj = JsonElement.Parse(text, new JsonDocumentOptions { MaxDepth = 1, AllowDuplicateProperties = false });
            return obj.ValueKind == JsonValueKind.Object && obj.EnumerateObject().Count() == (structured ? 2 : 1)
                && obj.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String && code.GetString() == Code
                && (!structured || obj.TryGetProperty("count", out var count) && count.ValueKind == JsonValueKind.Number &&
                    count.TryGetInt32(out int n) && n == 2);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}