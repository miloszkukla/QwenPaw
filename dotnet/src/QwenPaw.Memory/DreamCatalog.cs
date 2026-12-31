using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using QwenPaw.Workspace;
using static QwenPaw.Memory.MemoryMarkdown;

namespace QwenPaw.Memory;

public sealed partial class MemoryService
{
    private static readonly JsonSerializerOptions DreamJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
        Converters = { new JsonStringEnumConverter<DreamAction>(JsonNamingPolicy.SnakeCaseUpper, false) }
    };

    private const string DreamOpen = "<!-- dream:auto -->";
    private const string DreamClose = "<!-- /dream:auto -->";
    private const string DreamCatalog = "<!-- dream:catalog ";
    private const string DreamReferences = "<!-- dream:references -->";

    private sealed record CatalogEntry(DreamEvidence[] Evidence, DreamLink[] Relations);
    private sealed record Node(MemoryDocument Note, string Category, string Body, CatalogEntry Entry);

    private static bool Category(string value) => value is "personal" or "procedure" or "wiki";

    private static bool Linkable(string path) => !path.Any(char.IsControl) &&
        path.IndexOfAny(['\\', '[', ']', '|', '#', '<', '>', ':']) == -1 &&
        path.Split('/').All(p => p.Length != 0 && !p.StartsWith('.') && p == p.Trim());

    private static bool IsDigest(string path, string? category = null)
    {
        var parts = path.Split('/');
        return parts.Length == 3 && parts[0] == "digest" && Category(parts[1]) &&
            (category == null || category == parts[1]) && parts[2].EndsWith(".md", StringComparison.OrdinalIgnoreCase) &&
            Linkable(path);
    }

    private static bool IsDaily(string path)
    {
        if (!path.StartsWith("memory/", StringComparison.Ordinal) ||
            !path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || !Linkable(path)) return false;
        var parts = path.Split('/');
        var name = parts.Length == 2 ? parts[1][..^3] : parts[1];
        return DateOnly.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    private static string TopicPath(string name, string category)
    {
        if (!Category(category)) throw new ArgumentException("Choose personal, procedure or wiki.");
        ValidateLabel(name, 180);
        var slug = Regex.Replace(name.Trim().ToLowerInvariant(), @"[^\p{L}\p{N}]+", "-").Trim('-');
        if (slug.Length is 0 or > 96)
            throw new ArgumentException("Choose a short topic with letters or digits.");
        return $"digest/{category}/{slug}.md";
    }

    private static bool UnsafeMarkup(string text) => text.Contains("](", StringComparison.Ordinal) ||
        Regex.IsMatch(text, @"<\s*(?:/?[A-Za-z][^>]*|![^>]+)>", RegexOptions.NonBacktracking);

    private static void ValidateLabel(string text, int limit)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > limit || text.Any(char.IsControl) || UnsafeMarkup(text) ||
            text.Contains("[[", StringComparison.Ordinal) || text.Contains("<!--", StringComparison.Ordinal) ||
            text.Contains("qwenpaw://", StringComparison.OrdinalIgnoreCase) || WorkspaceService.ContainsCredentials(text))
            throw new InvalidDataException("A digest label is invalid or contains sensitive information.");
    }

    private static Node ReadNode(MemoryDocument note)
    {
        var category = note.Path.Split('/')[1];
        var lines = Lines(note.Content);
        int start = Array.IndexOf(lines, DreamOpen);
        int end = Array.IndexOf(lines, DreamClose);
        if (!note.Content.Contains(DreamOpen, StringComparison.Ordinal) &&
            !note.Content.Contains(DreamClose, StringComparison.Ordinal))
            return new(note, category, "", new([], []));

        int references = Array.IndexOf(lines, DreamReferences);
        if (start < 0 || references < start + 2 || end <= references ||
            Array.LastIndexOf(lines, DreamOpen) != start || Array.LastIndexOf(lines, DreamClose) != end ||
            Array.LastIndexOf(lines, DreamReferences) != references)
            throw new InvalidDataException("Incomplete or duplicate Auto-Dream markers.");

        string data = lines[start + 1];
        if (!data.StartsWith(DreamCatalog, StringComparison.Ordinal) || !data.EndsWith(" -->", StringComparison.Ordinal))
            throw new InvalidDataException("Missing Auto-Dream catalog entry.");
        var entry = JsonSerializer.Deserialize<CatalogEntry>(data[DreamCatalog.Length..^4], DreamJson)
            ?? throw new InvalidDataException("Invalid Auto-Dream catalog entry.");
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in entry.Evidence)
        {
            if (source == null || !IsDaily(source.Path) || !paths.Add(source.Path) || source.Revision.Length != 64 ||
                !source.Revision.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Invalid evidence in a digest.");
            ValidateLabel(source.Name, 220);
        }
        foreach (var link in entry.Relations)
        {
            if (link == null || !IsDigest(link.Path) || link.Path == note.Path ||
                link.Relation is not ("relates_to" or "depends_on"))
                throw new InvalidDataException("Invalid relation in a digest.");
            ValidateLabel(link.Context, 320);
        }
        var body = string.Join('\n', lines[(start + 2)..references]).Trim();
        return new(note, category, body, entry);
    }

    private async Task<Dictionary<string, Node>> DigestNodesAsync(CancellationToken token)
    {
        var files = await Task.Run(workspace.ListMemory, token).ConfigureAwait(false);
        var catalog = new Dictionary<string, Node>(StringComparer.Ordinal);
        long total = 0;
        foreach (var file in files.Where(e => IsDigest(e.Path)))
        {
            token.ThrowIfCancellationRequested();
            if (file.Size > MaxNoteBytes) continue;
            if ((total += file.Size) > MaxCorpusBytes)
                throw new InvalidDataException("The digest exceeds the Auto-Dream scan budget.");
            try
            {
                var note = await TryLoadAsync(file.Path, token).ConfigureAwait(false);
                if (note == null || WorkspaceService.ContainsCredentials(note.Content) ||
                    WorkspaceService.ContainsCredentials(note.Path)) continue;
                catalog.Add(note.Path, ReadNode(note));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidDataException or JsonException)
            {
                // Inaccessible or malformed files cannot be candidates. SaveAsync also guards target collisions.
            }
        }
        return catalog;
    }

    /// <summary>Read the daily source paths and revisions recorded in one digest, without opening any source.</summary>
    public async Task<IReadOnlyList<DreamEvidence>> DreamEvidenceAsync(string path,
        CancellationToken cancellationToken = default)
    {
        if (!IsDigest(path)) throw new ArgumentException("Choose a personal, procedure or wiki digest.");
        return ReadNode(await LoadAsync(path, cancellationToken).ConfigureAwait(false)).Entry.Evidence;
    }

    /// <summary>Follow an accepted source link only while its reviewed revision is still available.</summary>
    public async Task<MemoryDocument> ResolveDreamEvidenceAsync(string digestPath, string sourcePath,
        CancellationToken cancellationToken = default)
    {
        if (!IsDaily(sourcePath)) throw new ArgumentException("Choose a daily memory note.");
        var sources = await DreamEvidenceAsync(digestPath, cancellationToken).ConfigureAwait(false);
        var evidence = sources.SingleOrDefault(e => e.Path == sourcePath)
            ?? throw new KeyNotFoundException("This daily note is outside the digest's evidence.");
        var note = await LoadAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        if (note.Revision != evidence.Revision) throw new MemoryConflictException(sourcePath);
        return note;
    }

    private static string RenderNode(string name, string body, CatalogEntry entry, Node? previous)
    {
        var region = new StringBuilder(DreamCatalog).Append(JsonSerializer.Serialize(entry, DreamJson)).AppendLine(" -->");
        if (body.Length > 0) region.AppendLine().AppendLine(body).AppendLine();
        region.AppendLine(DreamReferences);
        foreach (var relation in entry.Relations)
            region.AppendLine($"{relation.Relation}:: [[{relation.Path}]] — {relation.Context}");
        region.AppendLine().AppendLine("## Sources").AppendLine();
        foreach (var source in entry.Evidence)
            region.AppendLine($"- [[{source.Path}]] — {source.Name}");
        return ManagedBlock(previous?.Note.Content ?? $"# {name}", "dream", region.ToString());
    }
}
