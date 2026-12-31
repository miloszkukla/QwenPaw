using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Workspace;
using static QwenPaw.Memory.MemoryMarkdown;
using static QwenPaw.Memory.ResourceSource;

namespace QwenPaw.Memory;

public sealed partial class MemoryService
{
    private const string ResourceStart = "<!-- resource:auto -->";
    private const string ResourceEnd = "<!-- /resource:auto -->";
    private const string ReceiptPrefix = "<!-- resource-v1 ";
    private static readonly JsonSerializerOptions ReceiptOptions = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8
    };

    private sealed record Receipt(string Path, string Input, ResourceEvidence[] Evidence);
    private sealed record ResourceNote(MemoryDocument? Original, Receipt? Receipt);

    /// <summary>Inspect the source receipt without fetching or opening any URLs.</summary>
    public async Task<IReadOnlyList<ResourceEvidence>> ResourceEvidenceAsync(string path,
        CancellationToken cancellationToken = default)
    {
        var note = await LoadAsync(path, cancellationToken).ConfigureAwait(false);
        return ReadReceipt(note).Evidence;
    }

    private static string DailyFolder(DateOnly day) => $"memory/{DateKey(day)}";
    private static string PaperPath(DateOnly day, string id) => $"{DailyFolder(day)}/paper-{id}.md";
    private static string BriefPath(DateOnly day) => $"{DailyFolder(day)}/daily-paper-brief.md";
    private static string FinancePath(DateOnly day) => $"{DailyFolder(day)}/auto_fin.md";
    private static string PdfPath(string id) => $"resource/papers/{id}.pdf";
    private static string Fingerprint(object input) => ResourceText.Hash(JsonSerializer.SerializeToUtf8Bytes(input));

    private async Task<ResourceNote> PreviousResourceAsync(string path, CancellationToken token)
    {
        var previous = await TryLoadAsync(path, token).ConfigureAwait(false);
        return new(previous, previous == null ? null : ReadReceipt(previous));
    }

    private static Receipt ReadReceipt(MemoryDocument note)
    {
        string[] lines = Lines(note.Content);
        int start = Array.IndexOf(lines, ResourceStart);
        int end = Array.IndexOf(lines, ResourceEnd);
        if (start < 0 || end <= start + 2 || start != Array.LastIndexOf(lines, ResourceStart) ||
            end != Array.LastIndexOf(lines, ResourceEnd) ||
            !lines[start + 1].StartsWith(ReceiptPrefix, StringComparison.Ordinal) ||
            !lines[start + 1].EndsWith(" -->", StringComparison.Ordinal))
            throw new MemoryConflictException(note.Path);
        // Bind the receipt to the generated portion only. Preserve edits outside the block.
        string header = lines[start + 1][ReceiptPrefix.Length..^4];
        int separator = header.IndexOf(' ');
        string body = string.Join('\n', lines[(start + 2)..end]);
        if (separator != 64 || header.Length > 192 * 1024 ||
            header[..64] != Revision(header[65..] + "\n" + body))
            throw new MemoryConflictException(note.Path);
        try
        {
            var receipt = JsonSerializer.Deserialize<Receipt>(Convert.FromBase64String(header[65..]), ReceiptOptions);
            if (receipt == null || receipt.Path != note.Path || receipt.Evidence.Length is < 1 or > 50 ||
                !ValidHash(receipt.Input) || !ConsistentReceipt(receipt))
                throw new InvalidDataException("This Auto Resource receipt is invalid.");
            return receipt;
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            throw new InvalidDataException("This Auto Resource receipt is malformed.", ex);
        }
    }

    private static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);

    private static bool ConsistentReceipt(Receipt receipt)
    {
        string[] parts = receipt.Path.Split('/');
        if (parts.Length != 3 || !DateOnly.TryParseExact(parts[1], "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day))
            return false;
        bool finance = receipt.Path == FinancePath(day);
        bool brief = receipt.Path == BriefPath(day);
        if (!finance && receipt.Evidence.Length > (brief ? 3 : 1)) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in receipt.Evidence)
        {
            if (e == null || e.Id == null || e.Title == null || !ResourceText.SafeTitle(e.Title) ||
                !seen.Add(e.Id) || !ValidHash(e.Sha256))
                return false;
            if (finance)
            {
                if (!ResourceText.NewsId.IsMatch(e.Id) || e.NotePath != receipt.Path || e.PdfPath != null ||
                    e.PublishedAt == null || e.SourceUrl != $"{Cls}/detail/{e.Id}" || e.CatalogUrl != $"{Cls}/telegraph")
                    return false;
            }
            else if (!ResourceText.PaperId.IsMatch(e.Id) || e.NotePath != PaperPath(day, e.Id) ||
                !brief && receipt.Path != e.NotePath || e.PdfPath != PdfPath(e.Id) ||
                e.SourceUrl != $"{Arxiv}/abs/{e.Id}" ||
                e.CatalogUrl != $"{Hub}/papers/{e.Id}" && e.CatalogUrl != $"{Mirror}/papers/{e.Id}")
                return false;
        }
        return true;
    }

    private async Task<MemoryDocument> SaveResourceAsync(ResourceNote previous, string frontMatter, string body,
        Receipt receipt, List<MemoryDocument> changes, CancellationToken token)
    {
        if (!ConsistentReceipt(receipt) || WorkspaceService.ContainsCredentials(body))
            throw new InvalidDataException("Unsafe Auto Resource evidence.");
        string data = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(receipt, ReceiptOptions));
        body = body.ReplaceLineEndings("\n").TrimEnd();
        string checksum = Revision(data + "\n" + body);
        string managed = $"{ReceiptPrefix}{checksum} {data} -->\n{body}";
        string content = ManagedBlock(previous.Original?.Content ?? frontMatter, "resource", managed);
        var saved = await SaveAsync(receipt.Path, content, previous.Original?.Revision, token).ConfigureAwait(false);
        if (saved.Revision != previous.Original?.Revision) changes.Add(saved);
        return saved;
    }
}
