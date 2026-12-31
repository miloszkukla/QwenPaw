using System.Text.Json;

namespace QwenPaw.Providers;

internal static class WireJson
{
    internal static JsonElement Field(this JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) ? item : default;

    internal static string? Text(this JsonElement value, string name)
        => value.Field(name) is { ValueKind: JsonValueKind.String } item ? item.GetString() : null;

    internal static int? Number(this JsonElement value, string name)
        => value.Field(name) is { ValueKind: JsonValueKind.Number } item && item.TryGetInt32(out var number)
            && number >= 0 ? number : null;

    internal static IEnumerable<JsonElement> Items(this JsonElement value, string name)
        => value.Field(name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    internal static JsonElement Object(string json)
    {
        try
        {
            var value = JsonElement.Parse(json, new() { AllowDuplicateProperties = false });
            if (value.ValueKind == JsonValueKind.Object)
                return value;
        }
        catch (JsonException)
        {
            // Do not surface raw schema text or tool arguments in a provider error.
        }
        throw new ProviderException("Expected a complete JSON object for tool arguments or schema.");
    }

    internal static async Task<JsonElement> ReadAsync(HttpContent content, CancellationToken token)
    {
        await content.LoadIntoBufferAsync(16 * 1024 * 1024, token).ConfigureAwait(false);
        var bytes = await content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        return JsonElement.Parse(bytes);
    }
}
