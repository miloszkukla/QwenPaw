using System.Text.Json;

namespace QwenPaw.PowerContext;

internal sealed record MemoryHit(
    double Score, string Text, string Family, string ArtifactId, long Revision, string EntryId, string EntryVersionId)
{
    internal static IReadOnlyList<MemoryHit> Parse(JsonElement root, int limit, string? token)
    {
        if (!root.TryGetProperty("hits", out var items) || items.ValueKind != JsonValueKind.Array ||
            items.GetArrayLength() > limit) throw new JsonException();

        static JsonElement Field(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var item) ? item : throw new JsonException();

        string Read(JsonElement obj, string name, bool identifier = true)
        {
            string value = Field(obj, name).GetString() ?? throw new JsonException();
            if (identifier && (value.Length is < 1 or > 128 || value.Any(c => c is < '!' or > '~')) ||
                !identifier && value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) ||
                token != null && value.Contains(token, StringComparison.Ordinal))
                throw new JsonException();
            return value;
        }

        var hits = new List<MemoryHit>(items.GetArrayLength());
        foreach (var hit in items.EnumerateArray())
        {
            if (hit.EnumerateObject().Count() != 4 ||
                !Field(hit, "score").TryGetDouble(out double score) || !double.IsFinite(score) || score is < 0 or > 1)
                throw new JsonException();
            var matches = Field(hit, "matched_by");
            if (matches.GetArrayLength() > 2 || matches.EnumerateArray().Any(v => v.GetString() is not ("fts" or "vector")))
                throw new JsonException();
            var citation = Field(hit, "citation");
            var reference = Field(citation, "memory_ref");
            if (citation.EnumerateObject().Count() != 3 || reference.EnumerateObject().Count() != 3 ||
                !Field(reference, "revision").TryGetInt64(out long revision) || revision < 1)
                throw new JsonException();
            hits.Add(new(score, Read(hit, "text", false), Read(reference, "family"), Read(reference, "artifact_id"),
                revision, Read(citation, "entry_id"), Read(citation, "entry_version_id")));
        }
        return hits;
    }
}
