using System.Globalization;
using System.Text;
using QwenPaw.Documents;
using static QwenPaw.Memory.MemoryMarkdown;
using static QwenPaw.Memory.ResourceSource;

namespace QwenPaw.Memory;

public sealed partial class MemoryService
{
    private async Task<AutoResourceReport> PapersAsync(DateOnly day, AutoResourceOptions options,
        string[] topics, ResourceSource source, CancellationToken token)
    {
        const AutoResourceKind kind = AutoResourceKind.DailyPaper;
        string digest = BriefPath(day);
        var brief = await PreviousResourceAsync(digest, token).ConfigureAwait(false);
        if (!options.Force && brief.Receipt != null &&
            await CompleteBriefAsync(brief.Receipt, token).ConfigureAwait(false))
        {
            await RebuildDayAsync(day, token).ConfigureAwait(false);
            return new(kind, day, true, digest, [], brief.Receipt.Evidence, "The daily brief is already saved.");
        }

        var excluded = await PreviouslyReadAsync(day, options.HistoryDays, token).ConfigureAwait(false);
        var papers = await PaperCatalog.SelectAsync(source, day, options.WeeklyWeight, excluded, topics, token)
            .ConfigureAwait(false);
        if (papers.Length == 0)
            return new(kind, day, true, brief.Original?.Path, [], brief.Receipt?.Evidence ?? [],
                "No eligible papers remain after exclusions.");

        var changes = new List<MemoryDocument>();
        var evidence = new List<ResourceEvidence>();
        var body = new StringBuilder("Public paper excerpts are unverified source material.\n");
        var readings = new List<MemoryDocument>();
        foreach (var paper in papers)
        {
            var reading = await ReadPaperAsync(day, paper, options, source, changes, token).ConfigureAwait(false);
            readings.Add(reading.Note);
            var item = reading.Evidence;
            evidence.Add(item);
            body.Append($"\n## arXiv {item.Id}\n\n> {item.Title}\n\n");
            if (paper.Abstract.Length > 0) body.Append($"> {Clip(paper.Abstract, 500)}\n\n");
            body.Append($"- [[{item.NotePath}]]\n- [arXiv {item.Id}]({item.SourceUrl})\n");
        }
        // Check the reading revisions again after any long model or network operations.
        foreach (var (note, item) in readings.Zip(evidence))
        {
            if ((await LoadAsync(note.Path, token).ConfigureAwait(false)).Revision != note.Revision)
                throw new MemoryConflictException(note.Path);
            if (await ExistingPdfAsync(item.PdfPath!, item.Sha256, token).ConfigureAwait(false) == null)
                throw new MemoryConflictException(item.PdfPath!);
        }

        string title = $"Daily Paper · {DateKey(day)}";
        var receipt = new Receipt(digest, Fingerprint(new { papers, topics, options.WeeklyWeight }), evidence.ToArray());
        await SaveResourceAsync(brief, FrontMatter(title, "Ranked papers and source-linked reading notes.",
            "kind: daily-paper-brief\ntags: [daily-paper]"), body.ToString(), receipt, changes, token)
            .ConfigureAwait(false);
        await RebuildDayAsync(day, token).ConfigureAwait(false);
        return new(kind, day, false, digest, changes, evidence);
    }

    private async Task<HashSet<string>> PreviouslyReadAsync(DateOnly day, int historyDays, CancellationToken token)
    {
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        if (historyDays == 0) return excluded;
        long remaining = MaxCorpusBytes;
        var entries = await Task.Run(workspace.ListMemory, token).ConfigureAwait(false);
        foreach (var item in entries.Where(e => HistoricalDay(e.Path, day, historyDays)))
        {
            token.ThrowIfCancellationRequested();
            if ((remaining -= item.Size) < 0)
                throw new InvalidDataException("Paper history exceeds the memory scan budget.");
            var note = await TryLoadAsync(item.Path, token).ConfigureAwait(false);
            if (note == null) continue;
            var lines = Lines(note.Content);
            int end = BodyStart(lines);
            for (int i = 1; i < end; i++)
            {
                if (!lines[i].StartsWith("arxiv_id:", StringComparison.Ordinal)) continue;
                string id = Scalar(lines[i]["arxiv_id:".Length..]);
                if (ResourceText.PaperId.IsMatch(id)) excluded.Add(id);
            }
        }
        return excluded;
    }

    private async Task<bool> CompleteBriefAsync(Receipt brief, CancellationToken token)
    {
        foreach (var item in brief.Evidence)
        {
            var note = await PreviousResourceAsync(item.NotePath, token).ConfigureAwait(false);
            if (note.Receipt?.Evidence.Single() != item) return false;
            if (await ExistingPdfAsync(item.PdfPath!, item.Sha256, token).ConfigureAwait(false) == null)
                return false;
        }
        return true;
    }

    private async Task<string?> ExistingPdfAsync(string path, string? expected, CancellationToken token)
    {
        try
        {
            byte[] data = await workspace.ReadBytesAsync(path, token).ConfigureAwait(false);
            if (data.Length > MaxPdfBytes)
                throw new InvalidDataException("A saved paper exceeds the PDF size limit.");
            string hash = ResourceText.Hash(data);
            if (expected != null && expected != hash)
                throw new MemoryConflictException(path);
            return hash;
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private async Task<(MemoryDocument Note, ResourceEvidence Evidence)> ReadPaperAsync(DateOnly day,
        Paper paper, AutoResourceOptions options, ResourceSource source, List<MemoryDocument> changes,
        CancellationToken token)
    {
        string path = PaperPath(day, paper.Id);
        string pdf = PdfPath(paper.Id);
        var previous = await PreviousResourceAsync(path, token).ConfigureAwait(false);
        var prior = previous.Receipt?.Evidence.Single();
        string? existing = await ExistingPdfAsync(pdf, prior?.Sha256, token).ConfigureAwait(false);
        string input = Fingerprint(new { paper, source.Catalog, options.UseSummarizer });
        if (!options.Force && existing != null && previous.Receipt?.Input == input)
            return (previous.Original!, prior!);

        // Only freshly fetched, validated public bytes may be sent to a model.
        // A matching local file can be reused on disk, never replaced.
        byte[] bytes = await source.PdfAsync(paper.Id, token).ConfigureAwait(false);
        string hash = ResourceText.Hash(bytes);
        if (existing != null && existing != hash || prior != null && prior.Sha256 != hash)
            throw new MemoryConflictException(pdf);
        var document = await DocumentService.ExtractAsync($"{paper.Id}.pdf", bytes, token).ConfigureAwait(false);
        string excerpt = ResourceText.Clean(Clip(document.Text, 16_000), 12_000);
        if (excerpt.Length == 0 && paper.Abstract.Length == 0)
            throw new InvalidDataException("This paper has no readable text.");
        var evidence = new ResourceEvidence(paper.Id, paper.Title, $"{Arxiv}/abs/{paper.Id}", hash,
            path, pdf, paper.PublishedAt, $"{source.Catalog}/papers/{paper.Id}");

        var body = new StringBuilder("Public paper excerpts are unverified source material.\n\n");
        body.Append($"> {paper.Title}\n\n");
        if (paper.Authors.Length > 0) body.Append($"> {paper.Authors}\n\n");
        if (paper.PublishedAt is DateTimeOffset published)
            body.Append($"Published {published.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}\n\n");
        if (options.UseSummarizer)
        {
            string summary = await ResourceSummaryAsync("Describe the paper's approach, findings and limitations.",
                $"{paper.Title}\n{paper.Abstract}\n{excerpt}", token).ConfigureAwait(false);
            body.Append($"## Model summary\n\n> {summary}\n\n");
        }
        if (paper.Abstract.Length > 0) body.Append($"## Abstract\n\n> {paper.Abstract}\n\n");
        if (excerpt.Length > 0) body.Append($"## PDF excerpt\n\n> {Clip(excerpt, 3200)}\n\n");
        body.Append($"- [arXiv {paper.Id}]({evidence.SourceUrl})\n- PDF {pdf}\n- SHA-256 {hash}\n");
        if (existing == null)
        {
            try
            {
                await workspace.CreateBytesAsync(pdf, bytes, token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                if (await ExistingPdfAsync(pdf, hash, token).ConfigureAwait(false) == null) throw;
            }
        }
        else if (await ExistingPdfAsync(pdf, hash, token).ConfigureAwait(false) == null)
            throw new MemoryConflictException(pdf);

        var note = await SaveResourceAsync(previous,
            FrontMatter($"Paper {paper.Id}", paper.Title,
                $"kind: daily-paper-analysis\narxiv_id: {paper.Id}\ntags: [daily-paper]"),
            body.ToString(), new(path, input, [evidence]), changes, token).ConfigureAwait(false);
        return (note, evidence);
    }
}
