using System.Text.Json;

namespace QwenPaw.Plugins;

internal static class PluginJson
{
    internal static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 32 };

    internal static JsonElement Parse(string input)
    {
        using var document = JsonDocument.Parse(input, Options);
        return document.RootElement.Clone();
    }

    internal static JsonElement Field(this JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var field) ? field : default;

    internal static string? Optional(this JsonElement item, string key)
    {
        var value = item.Field(key);
        return value.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => null,
            JsonValueKind.String => value.GetString(),
            _ => throw new InvalidDataException($"Expected a string for {key}.")
        };
    }

    internal static string Required(this JsonElement item, string key, int limit = 256)
    {
        string? value = item.Optional(key);
        if (string.IsNullOrWhiteSpace(value) || value.Length > limit || value.Any(c => c == '\0'))
            throw new InvalidDataException($"Missing or invalid {key}.");
        return value;
    }

    internal static string[] Names(this JsonElement item, string key)
    {
        var list = item.Field(key);
        if (list.ValueKind == JsonValueKind.Undefined)
            return [];
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 100)
            throw new InvalidDataException($"Expected a list of names for {key}.");
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in list.EnumerateArray())
        {
            if (member.ValueKind != JsonValueKind.String || member.GetString() is not { Length: > 0 and <= 128 } text ||
                text.Any(char.IsControl) || !values.Add(text))
                throw new InvalidDataException($"Invalid or duplicate name in {key}.");
        }
        return values.ToArray();
    }

    internal static void Exact(this JsonElement item, params string[] fields)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.EnumerateObject().Select(x => x.Name).ToHashSet().SetEquals(fields))
            throw new InvalidDataException("The worker sent unexpected fields.");
    }

    internal static bool IsId(string id) => id.Length is > 0 and <= 96 && char.IsAsciiLetterOrDigit(id[0]) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}
