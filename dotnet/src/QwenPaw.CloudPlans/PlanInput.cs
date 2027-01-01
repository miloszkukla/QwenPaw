using System.Text;
using System.Text.Json;

namespace QwenPaw.CloudPlans;

internal static class PlanInput
{
    internal const int MaxBytes = 192 * 1024;
    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    internal static JsonElement Parse(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > MaxBytes || Encoding.UTF8.GetByteCount(input) > MaxBytes)
            throw new ArgumentException("Supply nonempty JSON up to 192 KiB.");
        try { return JsonElement.Parse(input, Options); }
        catch (JsonException ex) { throw new ArgumentException("Supply valid JSON with unique keys.", ex); }
    }

    internal static JsonElement Decode(this JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? Parse(value.GetString()!) : value;

    internal static void Fields(this JsonElement value, params ReadOnlySpan<string> allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected a JSON object.");
        foreach (var field in value.EnumerateObject())
            if (!allowed.Contains(field.Name))
                throw new ArgumentException($"Unsupported field. Allowed fields are {string.Join(", ", allowed)}.");
    }

    internal static JsonElement Required(this JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out var item))
            throw new ArgumentException($"Missing {name}.");
        return item;
    }

    internal static string Read(this JsonElement value, string name, int maximum, bool blank = false, bool multiline = false)
    {
        if (value.ValueKind != JsonValueKind.String) throw new ArgumentException($"Expected a string for {name}.");
        return Check(value.GetString(), name, maximum, blank, multiline);
    }

    internal static string Check(string? input, string name, int maximum, bool blank = false, bool multiline = false)
    {
        if (input == null || input.Length > maximum || !blank && string.IsNullOrWhiteSpace(input))
            throw new ArgumentException($"Supply {name} up to {maximum} characters.");
        foreach (char c in input)
            if (char.IsControl(c) && !(multiline && c is '\r' or '\n' or '\t') ||
                c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')
                throw new ArgumentException($"Remove control characters from {name}.");
        return input.Trim();
    }

    internal static string? OptionalNotes(string? value)
    {
        if (value == null) return null;
        var trimmed = Check(value, "notes", 2000, blank: true, multiline: true);
        return trimmed.Length == 0 ? null : trimmed;
    }

    internal static void Array(this JsonElement value, string name, int min, int max)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < min || value.GetArrayLength() > max)
            throw new ArgumentException($"Supply {min} to {max} items in {name}.");
    }
}
