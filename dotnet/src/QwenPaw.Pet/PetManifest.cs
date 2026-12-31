using System.Globalization;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Pet;

internal sealed record PetManifest(string Id, string DisplayName, string Description, string Sheet)
{
    internal static PetManifest Parse(byte[] bytes, string fallback)
    {
        try
        {
            _ = new UTF8Encoding(false, true).GetCharCount(bytes);
            var json = bytes.AsMemory();
            if (json.Span.StartsWith(Encoding.UTF8.Preamble))
                json = json[Encoding.UTF8.Preamble.Length..];
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 8
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Invalid();
            var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in root.EnumerateObject())
            {
                if (fields.Count >= 32 || !fields.Add(item.Name) || item.Name.Length > 64)
                    throw Invalid();
            }
            var id = Text(root, "id", 128) ?? fallback;
            ValidateName(id);
            var name = Text(root, "displayName", 128) ?? Text(root, "name", 128) ?? id;
            var description = Text(root, "description", 512, allowEmpty: true) ?? "";
            var sheet = Text(root, "spritesheetPath", 256) ?? throw Invalid();
            ValidateRelative(sheet);
            if (Path.GetExtension(sheet).ToLowerInvariant() is not (".webp" or ".png"))
                throw new InvalidDataException("Expected a static WebP or PNG pet sheet.");
            return new(id, name, description, sheet);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            throw Invalid();
        }
    }

    private static string? Text(JsonElement root, string property, int limit, bool allowEmpty = false)
    {
        if (!root.TryGetProperty(property, out var item))
            return null;
        if (item.ValueKind != JsonValueKind.String)
            throw Invalid();
        var text = item.GetString()!;
        if (text.Length > limit || (!allowEmpty && string.IsNullOrWhiteSpace(text)) ||
            text.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            throw Invalid();
        return text;
    }

    internal static void ValidateRelative(string path)
    {
        if (path.Length is 0 or > 256)
            throw Invalid();
        var parts = path.Split('/');
        if (parts.Length > 5)
            throw Invalid();
        foreach (var part in parts)
            ValidateName(part);
    }

    private static void ValidateName(string name)
    {
        if (name.Length is 0 or > 128 || !char.IsAsciiLetterOrDigit(name[0]) || name[^1] == '.' ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw Invalid();
        var stem = name.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "NUL" or "PRN" or "AUX" ||
            (stem.Length == 4 && stem[..3] is "COM" or "LPT" && char.IsAsciiDigit(stem[3])))
            throw Invalid();
    }

    private static InvalidDataException Invalid() => new("Invalid pet manifest, identifier or relative asset path.");
}
