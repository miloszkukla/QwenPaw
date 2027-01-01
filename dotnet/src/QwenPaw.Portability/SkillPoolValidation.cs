using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Market;
using QwenPaw.Workspace;

namespace QwenPaw.Portability;

internal static partial class SkillPoolTransfer
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Strict = new(Transfer.Json)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    private sealed record Catalog(
        [property: JsonPropertyName("schema_version")] string Schema,
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("skills")] Dictionary<string, Entry> Skills);

    private sealed record Entry(
        [property: JsonPropertyName("enabled")] bool Enabled,
        [property: JsonPropertyName("source")] string Source,
        [property: JsonPropertyName("channels")] string[] Channels,
        [property: JsonPropertyName("package")] SkillOrigin Package);

    private sealed record SavedSkill(string Revision, SkillOrigin Origin, string Markdown, DateTimeOffset CapturedUtc);

    private sealed record HistoryFile(
        int Schema, string Scope, string Name, Guid Generation, string? Head, string? Previous, SavedSkill[] Entries);

    internal static PoolInventory? Validate(Stage stage, string? scope, string? destination, CancellationToken token)
    {
        if (scope == null) return null;
        token.ThrowIfCancellationRequested();
        try { return Inspect(stage, scope, destination, token); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or
            UnauthorizedAccessException or FormatException)
        {
            throw new InvalidDataException("The shared skill pool could not be verified.", ex);
        }
    }

    private static PoolInventory Inspect(Stage stage, string scope, string? destination, CancellationToken token)
    {
        var root = Path.Combine(stage.Content, Area);
        var path = Path.Combine(root, "skill.json");
        if (!File.Exists(path))
        {
            if (Directory.EnumerateFileSystemEntries(root).Any())
                throw new InvalidDataException("Missing shared skill catalog.");
            return new(scope, 0, 0);
        }

        var catalog = JsonSerializer.Deserialize<Catalog>(File.ReadAllBytes(path), Strict);
        if (catalog is not { Schema: "workspace-skill-manifest.v1", Version: > 0, Skills.Count: <= 256 } ||
            catalog.Skills.Keys.Any(name => !SkillName(name)) ||
            catalog.Skills.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != catalog.Skills.Count)
            throw new InvalidDataException("Invalid shared skill catalog.");

        var skills = Path.Combine(root, "skills");
        var folders = Directory.Exists(skills)
            ? Directory.EnumerateDirectories(skills).Select(Path.GetFileName).Take(257).ToHashSet(StringComparer.Ordinal)
            : [];
        if (!folders.SetEquals(catalog.Skills.Keys))
            throw new InvalidDataException("Shared skill folders do not match the catalog.");
        var installed = new SkillPool(stage.Content).List();
        if (installed.Count != catalog.Skills.Count || installed.Any(item => !item.Managed || item.Modified || item.Enabled))
            throw new InvalidDataException("Shared skills must be unmodified, disabled packages.");

        // Preview against an empty workspace, so an older version can be validated without
        // applying an update or repeatedly loading all of the other installed packages.
        var parser = new SkillMarket(new WorkspaceService(Path.Combine(stage.Scratch, "skill-review")));
        var packaged = new SkillPool(stage.Scratch);
        var pending = catalog.Skills.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var (name, entry) in catalog.Skills)
        {
            token.ThrowIfCancellationRequested();
            if (entry is not { Enabled: false, Source: "customized", Channels: ["all"] })
                throw new InvalidDataException("Unexpected shared skill permissions.");
            var markdown = Utf8.GetString(File.ReadAllBytes(Path.Combine(skills, name, "SKILL.md")));
            CheckPackage(parser, packaged, name, entry.Package, markdown);
        }

        int revisions = 0, changes = 0;
        var history = Path.Combine(stage.Content, HistoryArea);
        var newScope = destination == null ? null : Scope(destination);
        if (Directory.Exists(history))
        {
            foreach (var file in Directory.EnumerateFiles(history))
            {
                token.ThrowIfCancellationRequested();
                var record = JsonSerializer.Deserialize<HistoryFile>(File.ReadAllBytes(file), Strict);
                if (record is not { Schema: 1, Entries.Length: <= 5 } || record.Scope != scope ||
                    record.Generation == Guid.Empty || !SkillName(record.Name) ||
                    Path.GetFileName(file) != Digest(record.Name) + ".json")
                    throw new InvalidDataException("Invalid shared skill history identity.");
                var current = catalog.Skills.GetValueOrDefault(record.Name)?.Package.PackageRevision;
                if (record.Head != current || current == null && record.Entries.Length == 0 ||
                    record.Previous != null && record.Entries.FirstOrDefault()?.Revision != record.Previous)
                    throw new InvalidDataException("Shared skill history disagrees with the published catalog.");
                pending.Remove(record.Name);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in record.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (item == null || item.CapturedUtc == default || !seen.Add(item.Revision) ||
                        item.Revision == current || item.Revision != item.Origin.PackageRevision)
                        throw new InvalidDataException("Invalid shared skill revision.");
                    CheckPackage(parser, packaged, record.Name, item.Origin, item.Markdown);
                }
                revisions += record.Entries.Length;
                changes += record.Entries.Length + 1;
                if (newScope != null && newScope != scope)
                {
                    // Rewrite only in the unpublished private staging directory.
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(record with { Scope = newScope }, Strict);
                    if (bytes.Length > FileLimit(HistoryArea + "/" + Path.GetFileName(file)))
                        throw new InvalidDataException("Shared skill history exceeds 8 MiB.");
                    File.WriteAllBytes(file, bytes);
                }
            }
        }
        if (changes == 0 || pending.Count != 0 || catalog.Version < changes)
            throw new InvalidDataException("The shared skill catalog is incomplete or stale.");
        return new(scope, installed.Count, revisions);
    }

    private static void CheckPackage(SkillMarket parser, SkillPool packaged, string name, SkillOrigin origin, string markdown)
    {
        if (origin.Source != "local" || origin.Slug != name || !IsDigest(origin.Sha256) ||
            origin.Revision != Digest(markdown))
            throw new InvalidDataException("The shared skill does not match its provenance.");
        var preview = parser.PreviewMarkdown(markdown);
        if (preview.Name != name || preview.Version != origin.Version || preview.Markdown != markdown || preview.Scan.Blocked)
            throw new InvalidDataException("The shared skill failed package review.");

        if (name.StartsWith("builtin-en-", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("builtin-zh-", StringComparison.OrdinalIgnoreCase))
        {
            // An older bundle may have supplied a different version. The current version
            // must agree with the packaged text before the UI can present it as a built-in.
            var bundled = packaged.PreviewBuiltIn(name["builtin-en-".Length..], name.Substring("builtin-".Length, 2));
            if (bundled.Name != name || origin.Sha256 != origin.Revision ||
                bundled.Version == origin.Version && bundled.Markdown.ReplaceLineEndings("\n") != markdown.ReplaceLineEndings("\n"))
                throw new InvalidDataException("The shared skill does not match the packaged built-in.");
        }
    }
}
