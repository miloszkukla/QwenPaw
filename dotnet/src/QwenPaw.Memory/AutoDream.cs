using System.Globalization;
using System.Text;
using System.Text.Json;
using QwenPaw.Workspace;
using static QwenPaw.Memory.MemoryMarkdown;

namespace QwenPaw.Memory;

public sealed partial class MemoryService
{
    /// <summary>Integrate up to five daily notes modified on the given workspace date or the day before.</summary>
    public Task<DreamReport> AutoDreamAsync(DateOnly day, string? hint = null, CancellationToken cancellationToken = default)
        => AutoDreamWithAsync(day, PlanAsync, hint, cancellationToken);

    /// <summary>Use a caller-supplied proposal function. The service validates evidence and owns all writes.</summary>
    public async Task<DreamReport> AutoDreamWithAsync(DateOnly day, DreamPlanner planner, string? hint = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(planner);
        cancellationToken.ThrowIfCancellationRequested();
        if (hint != null && (hint.Length > 1000 || WorkspaceService.ContainsCredentials(hint)))
            throw new ArgumentException("Supply a short hint without credentials.");
        var changes = new List<DreamChange>();
        var failures = new List<DreamFailure>();
        var files = await Task.Run(workspace.ListMemory, cancellationToken).ConfigureAwait(false);
        var catalog = await DigestNodesAsync(cancellationToken).ConfigureAwait(false);
        int skipped = 0, units = 0;
        long bytes = 0;
        foreach (var file in files.Where(e => IsDaily(e.Path)).OrderBy(e => e.ModifiedAt).ThenBy(e => e.Path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var modified = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(file.ModifiedAt, timeZone).DateTime);
            if (day.DayNumber - modified.DayNumber is not (0 or 1)) continue;
            if (units >= 5) break;
            if (WorkspaceService.ContainsCredentials(file.Path))
            {
                failures.Add(new("[protected note]", "This note path appears to contain credentials."));
                continue;
            }
            if (file.Size > MaxNoteBytes)
            {
                failures.Add(new(file.Path, "This daily note exceeds the note size limit."));
                continue;
            }
            if (bytes + file.Size > MaxCorpusBytes) break;
            bytes += file.Size;
            try
            {
                var note = await LoadAsync(file.Path, cancellationToken).ConfigureAwait(false);
                if (note.Content.Contains("<!-- notes:auto -->", StringComparison.Ordinal) ||
                    Applied(catalog, note))
                {
                    skipped++;
                    continue;
                }
                if (WorkspaceService.ContainsCredentials(note.Content))
                    throw new InvalidDataException("This input appears to contain credentials.");
                var source = Extract(note);
                if (source.Text.Length == 0)
                {
                    skipped++;
                    continue;
                }
                units++;
                var candidates = Candidates(catalog, source, hint, cancellationToken);
                var input = new DreamInput(source, Array.AsReadOnly(candidates), hint);
                var plan = await planner(input, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (plan == null)
                {
                    skipped++;
                    continue;
                }

                var pending = PrepareUpdate(note, plan, catalog, candidates);
                var (updated, committed) = await CommitAsync(note, pending, cancellationToken).ConfigureAwait(false);
                catalog[updated.Note.Path] = updated;
                if (committed)
                    changes.Add(new(plan.Action, updated.Note.Path, file.Path, updated.Note.Revision, updated.Entry.Evidence.Length));
                else skipped++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var message = ex switch
                {
                    MemoryConflictException => "The source or digest changed. Retry with current evidence.",
                    UnauthorizedAccessException or IOException => "A guarded note is unavailable.",
                    JsonException => "The planner returned invalid JSON.",
                    InvalidDataException or ArgumentException => "The evidence or proposed update failed validation.",
                    _ => "The planner could not complete this update."
                };
                failures.Add(new(file.Path, message));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(changes, failures, skipped);
    }

    private static bool Applied(Dictionary<string, Node> catalog, MemoryDocument note) =>
        catalog.Values.Any(node => node.Entry.Evidence.Any(e => e.Path == note.Path && e.Revision == note.Revision));

    private static DreamSource Extract(MemoryDocument note)
    {
        var lines = Lines(Evidence(note.Content)).Where(line =>
            !line.StartsWith("## ", StringComparison.Ordinal) || !TimeOnly.TryParseExact(line[3..], "HH:mm",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
        var text = string.Join('\n', lines).Trim();
        // Capture appends new evidence at the end of a daily file. Keep the recent entries in a bounded prompt.
        if (text.Length > 12000)
        {
            int tail = text.Length - 9600;
            if (char.IsLowSurrogate(text[tail])) tail++;
            text = Clip(text, 2396) + "\n…\n" + text[tail..];
        }
        return new(note.Path, note.Revision, SafeLine(note.Name), text, note.Tags.Take(32).ToArray());
    }

    private static DreamCandidate[] Candidates(Dictionary<string, Node> catalog, DreamSource source, string? hint,
        CancellationToken token)
    {
        var rows = catalog.Values.Select(node =>
        {
            var content = node.Body.Length > 0 ? node.Body : Evidence(node.Note.Content);
            var related = node.Entry.Evidence.Any(e => e.Path == source.Path) ||
                node.Note.Name.Equals(source.Name, StringComparison.OrdinalIgnoreCase);
            var limit = related ? 12000 : 2400;
            return new Passage(node.Note, 1, 1, Clip(content, limit), node.Note.Name + "\n" + Clip(content, 3000));
        }).ToArray();
        if (rows.Length == 0) return [];
        var query = $"{source.Name} {hint} {string.Join(' ', source.Tags)} {Clip(source.Text, 1500)}";
        var ranks = KeywordRanks(query, rows, token);
        return rows.Select(row =>
            {
                var node = catalog[row.Note.Path];
                var same = node.Entry.Evidence.Any(e => e.Path == source.Path);
                var candidate = new DreamCandidate(row.Note.Path, row.Note.Name, node.Category,
                    row.Text, node.Entry.Evidence.Length, same);
                return (Candidate: candidate, Rank: ranks.GetValueOrDefault(row, int.MaxValue));
            })
            .Where(item => item.Candidate.SameSource || item.Rank != int.MaxValue)
            .OrderByDescending(item => item.Candidate.SameSource)
            .ThenByDescending(item => string.Equals(item.Candidate.Name, source.Name, StringComparison.OrdinalIgnoreCase))
            .ThenBy(item => item.Rank).ThenBy(item => item.Candidate.Path, StringComparer.Ordinal)
            .Take(8).Select(item => item.Candidate).ToArray();
    }
}
