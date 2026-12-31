using System.Globalization;
using System.Text.Json;

namespace QwenPaw.Teams;

internal sealed class ToolArguments
{
    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 12 };
    private readonly JsonElement _input;

    internal ToolArguments(string json, IReadOnlyCollection<string> fields) : this(Parse(json), fields) { }

    internal ToolArguments(JsonElement input, IReadOnlyCollection<string> fields)
    {
        if (input.ValueKind != JsonValueKind.Object || input.EnumerateObject().Any(p => !fields.Contains(p.Name)))
            throw new ArgumentException("Expected an object with only the documented tool fields.");
        _input = input;
    }

    private static JsonElement Parse(string json)
    {
        if (json.Length > 1_200_000) throw new ArgumentException("Tool input is too large.");
        using var doc = JsonDocument.Parse(json, Options);
        return doc.RootElement.Clone();
    }

    internal JsonElement? Get(string name) =>
        _input.TryGetProperty(name, out var item) && item.ValueKind != JsonValueKind.Null ? item : null;

    internal string? Optional(string name) => Get(name) switch
    {
        null => null,
        { ValueKind: JsonValueKind.String } text => text.GetString(),
        _ => throw new ArgumentException($"Expected text for {name}.")
    };

    internal string Required(string name) => Optional(name) is { } text && !string.IsNullOrWhiteSpace(text)
        ? text : throw new ArgumentException($"Missing {name}.");

    internal double? Number(string name)
    {
        if (Get(name) is not { } item) return null;
        if (item.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
            double.TryParse(item.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
            double.IsFinite(number)) return number;
        throw new ArgumentException($"Expected a number for {name}.");
    }

    internal int Integer(string name, int fallback)
    {
        if (Number(name) is not { } value) return fallback;
        return value is >= 0 and <= int.MaxValue && value == Math.Truncate(value)
            ? (int)value : throw new ArgumentException($"Expected a non-negative integer for {name}.");
    }

    internal bool Flag(string name)
    {
        if (Get(name) is not { } item) return false;
        return item.ToString().Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" => true,
            "0" or "false" or "no" => false,
            _ => throw new ArgumentException($"Expected true or false for {name}.")
        };
    }

    internal JsonElement[]? Array(string name)
    {
        if (Get(name) is not { } item) return null;
        if (item.ValueKind == JsonValueKind.String) item = Parse(item.GetString()!);
        if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() > 128)
            throw new ArgumentException($"Expected an array of up to 128 items for {name}.");
        return item.EnumerateArray().ToArray();
    }

    internal string[]? Names(string name) => Array(name)?.Select(item => item.ValueKind == JsonValueKind.String
        ? item.GetString()! : throw new ArgumentException($"Expected strings for {name}.")).ToArray();

    internal SubagentRequest Worker() => new(Required("task"), Flag("fork"), Number("timeout"),
        Names("allowed_tools"), Names("skills"), Optional("client_request_id"));
}
