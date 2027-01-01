using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.ModelChecks;

internal static class SyntheticProbe
{
    // Upstream multimodal_prober.py fixture, a uniform 32 × 32 RGB PNG. The filename gives away no colour.
    private const string Image =
        "iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAAJ0lEQVR42u3NsQkAAAjA" +
        "sP7/tF7hIASyp6lTCQQCgUAgEAgEgi/BAjLD/C5w/SM9AAAAAElFTkSuQmCC";

    // Upstream _PROBE_VIDEO_B64. Ten uniform frames, 64 × 64 H.264, no audio or external URL.
    internal const string VideoMime = "video/mp4";
    private const string Video =
        "AAAAIGZ0eXBpc29tAAACAGlzb21pc28yYXZjMW1wNDEAAAAIZnJlZQAAA2VtZGF0AAACrgYF//+q3EXpvebZSLeWLNgg" +
        "2SPu73gyNjQgLSBjb3JlIDE2NCByMzEwOCAzMWUxOWY5IC0gSC4yNjQvTVBFRy00IEFWQyBjb2RlYyAtIENvcHlsZWZ0" +
        "IDIwMDMtMjAyMyAtIGh0dHA6Ly93d3cudmlkZW9sYW4ub3JnL3gyNjQuaHRtbCAtIG9wdGlvbnM6IGNhYmFjPTEgcmVm" +
        "PTMgZGVibG9jaz0xOjA6MCBhbmFseXNlPTB4MzoweDExMyBtZT1oZXggc3VibWU9NyBwc3k9MSBwc3lfcmQ9MS4wMDow" +
        "LjAwIG1peGVkX3JlZj0xIG1lX3JhbmdlPTE2IGNocm9tYV9tZT0xIHRyZWxsaXM9MSA4eDhkY3Q9MSBjcW09MCBkZWFk" +
        "em9uZT0yMSwxMSBmYXN0X3Bza2lwPTEgY2hyb21hX3FwX29mZnNldD0tMiB0aHJlYWRzPTIgbG9va2FoZWFkX3RocmVh" +
        "ZHM9MSBzbGljZWRfdGhyZWFkcz0wIG5yPTAgZGVjaW1hdGU9MSBpbnRlcmxhY2VkPTAgYmx1cmF5X2NvbXBhdD0wIGNv" +
        "bnN0cmFpbmVkX2ludHJhPTAgYmZyYW1lcz0zIGJfcHlyYW1pZD0yIGJfYWRhcHQ9MSBiX2JpYXM9MCBkaXJlY3Q9MSB3" +
        "ZWlnaHRiPTEgb3Blbl9nb3A9MCB3ZWlnaHRwPTIga2V5aW50PTI1MCBrZXlpbnRfbWluPTEwIHNjZW5lY3V0PTQwIGlu" +
        "dHJhX3JlZnJlc2g9MCByY19sb29rYWhlYWQ9NDAgcmM9Y3JmIG1idHJlZT0xIGNyZj0yMy4wIHFjb21wPTAuNjAgcXBt" +
        "aW49MCBxcG1heD02OSBxcHN0ZXA9NCBpcF9yYXRpbz0xLjQwIGFxPTE6MS4wMACAAAAAJ2WIhAAR//7n4/wKbYEB8Tpk" +
        "2PtANbXcqLo1x7YozakvH3bhD2xGfwAAAApBmiRsQQ/+qlfeAAAACEGeQniHfwW9AAAACAGeYXRDfwd8AAAACAGeY2pD" +
        "fwd9AAAAEEGaaEmoQWiZTAh3//6pnTUAAAAKQZ6GRREsO/8FvQAAAAgBnqV0Q38HfQAAAAgBnqdqQ38HfAAAABBBmqlJ" +
        "qEFsmUwIb//+p4+IAAADoG1vb3YAAABsbXZoZAAAAAAAAAAAAAAAAAAAA+gAAAPoAAEAAAEAAAAAAAAAAAAAAAABAAAA" +
        "AAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIAAALLdHJhawAA" +
        "AFx0a2hkAAAAAwAAAAAAAAAAAAAAAQAAAAAAAAPoAAAAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAQAAAAAA" +
        "AAAAAAAAAAAAQAAAAABAAAAAQAAAAAAAJGVkdHMAAAAcZWxzdAAAAAAAAAABAAAD6AAACAAAAQAAAAACQ21kaWEAAAAg" +
        "bWRoZAAAAAAAAAAAAAAAAAAAKAAAACgAVcQAAAAAAC1oZGxyAAAAAAAAAAB2aWRlAAAAAAAAAAAAAAAAVmlkZW9IYW5k" +
        "bGVyAAAAAe5taW5mAAAAFHZtaGQAAAABAAAAAAAAAAAAAAAkZGluZgAAABxkcmVmAAAAAAAAAAEAAAAMdXJsIAAAAAEA" +
        "AAGuc3RibAAAAK5zdHNkAAAAAAAAAAEAAACeYXZjMQAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAABAAEAASAAAAEgAAAAA" +
        "AAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABj//wAAADRhdmNDAWQACv/hABdnZAAKrNlEJoQAAAMA" +
        "BAAAAwBQPEiWWAEABmjr48siwP34+AAAAAAUYnRydAAAAAAAAE4gAAAa6AAAABhzdHRzAAAAAAAAAAEAAAAKAAAEAAAA" +
        "ABRzdHNzAAAAAAAAAAEAAAABAAAAYGN0dHMAAAAAAAAACgAAAAEAAAgAAAAAAQAAFAAAAAABAAAIAAAAAAEAAAAAAAAA" +
        "AQAABAAAAAABAAAUAAAAAAEAAAgAAAAAAQAAAAAAAAABAAAEAAAAAAEAAAgAAAAAHHN0c2MAAAAAAAAAAQAAAAEAAAAK" +
        "AAAAAQAAADxzdHN6AAAAAAAAAAAAAAAKAAAC3QAAAA4AAAAMAAAADAAAAAwAAAAUAAAADgAAAAwAAAAMAAAAFAAAABRz" +
        "dGNvAAAAAAAAAAEAAAAwAAAAYXVkdGEAAABZbWV0YQAAAAAAAAAhaGRscgAAAAAAAAAAbWRpcmFwcGwAAAAAAAAAAAAA" +
        "AAAsaWxzdAAAACSpdG9vAAAAHGRhdGEAAAABAAAAAExhdmY2MS43LjEwMA==";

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
            ModelProbe.Video => "What is the single dominant color of this video? Reply with only the color name.",
            ModelProbe.Structured => """Reply with only the JSON object {"code":"PAW_42","count":2}. No markdown or explanation.""",
            _ => throw new ArgumentOutOfRangeException(nameof(probe))
        };
        var user = new ChatMessage(Role.User, prompt, Attachments: probe switch
        {
            ModelProbe.Image => [new("probe.png", "image/png", Image)],
            ModelProbe.Video => [new("probe.mp4", VideoMime, Video)],
            _ => null
        });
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
        ModelProbe.Video => answer.Trim().TrimEnd('.', '!', '。', '！').ToLowerInvariant() is
            "blue" or "navy" or "azure" or "cobalt" or "cyan" or "indigo" or "蓝" or "蓝色" or "藍" or "藍色",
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