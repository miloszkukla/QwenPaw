using System.Text;
using QwenPaw.Workspace;
using static QwenPaw.Memory.MemoryMarkdown;

namespace QwenPaw.Memory;

public sealed partial class MemoryService
{
    private sealed record Update(string Path, string Content, string? ExpectedRevision,
        IReadOnlyDictionary<string, string> Dependencies);

    private static Update PrepareUpdate(MemoryDocument source, DreamPlan plan, Dictionary<string, Node> catalog,
        IReadOnlyList<DreamCandidate> candidates)
    {
        if (!Enum.IsDefined(plan.Action) || !Category(plan.Category))
            throw new InvalidDataException("Unknown action or digest category.");
        ValidateLabel(plan.Name, 180);
        var available = candidates.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        var path = plan.TargetPath ?? TopicPath(plan.Name, plan.Category);
        if (!IsDigest(path, plan.Category)) throw new InvalidDataException("Invalid digest target.");

        var previous = catalog.GetValueOrDefault(path);
        if (plan.Action == DreamAction.Create)
        {
            if (previous != null || path != TopicPath(plan.Name, plan.Category) ||
                catalog.Values.Any(n => n.Category == plan.Category &&
                    n.Note.Name.Equals(plan.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("This digest topic already exists or has an invalid target.");
        }
        else if (previous == null || !available.Contains(path) ||
                 !previous.Note.Name.Equals(plan.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only a selected existing topic can be updated.");

        if (catalog.Any(n => n.Key != path && n.Value.Entry.Evidence.Any(e => e.Path == source.Path)))
            throw new InvalidDataException("This source already belongs to a different topic.");

        var conclusion = previous?.Body ?? "";
        if (plan.Action == DreamAction.Corroborate)
        {
            if (!string.IsNullOrWhiteSpace(plan.Content))
                throw new InvalidDataException("Corroboration cannot change the conclusion.");
        }
        else
        {
            var text = plan.Content?.Trim();
            if (string.IsNullOrWhiteSpace(text) || text.Length > 12000 || WorkspaceService.ContainsCredentials(text) ||
                text.Contains("[[", StringComparison.Ordinal) || text.Contains("<!--", StringComparison.Ordinal) ||
                UnsafeMarkup(text) || text.Contains("qwenpaw://", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("## Sources", StringComparison.OrdinalIgnoreCase) ||
                text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) ||
                Lines(text).Count(line => IsFence(line.Trim())) % 2 != 0)
                throw new InvalidDataException("Unsafe or empty digest conclusion.");
            conclusion = plan.Action == DreamAction.Refine && conclusion.Length != 0
                ? conclusion + "\n\n" + text : text;
        }

        var links = new Dictionary<string, DreamLink>(StringComparer.Ordinal);
        if (previous != null && (plan.Action != DreamAction.Correct || plan.Relations == null))
            foreach (var link in previous.Entry.Relations.Where(l => catalog.ContainsKey(l.Path)))
                links[link.Path] = link;
        if (plan.Relations is { Length: > 12 }) throw new InvalidDataException("Too many proposed links.");
        foreach (var link in plan.Relations ?? [])
        {
            if (link == null || link.Path == path || !available.Contains(link.Path) ||
                link.Relation is not ("relates_to" or "depends_on"))
                throw new InvalidDataException("Choose a related digest from the candidate list.");
            ValidateLabel(link.Context, 320);
            links[link.Path] = link;
        }
        var receipts = (previous?.Entry.Evidence ?? []).Where(e => e.Path != source.Path)
            .Append(new DreamEvidence(source.Path, source.Revision, plan.Action, SafeLine(source.Name)))
            .OrderBy(e => e.Path, StringComparer.Ordinal).ToArray();
        var entry = new CatalogEntry(receipts, links.Values.OrderBy(l => l.Path, StringComparer.Ordinal).ToArray());
        var document = RenderNode(plan.Name, conclusion, entry, previous);
        if (Encoding.UTF8.GetByteCount(document) > MaxNoteBytes)
            throw new InvalidDataException("Digest content exceeds the note size limit.");
        // Validate the exact representation before writing, including evidence and marker structure.
        var rendered = Parse(path, document);
        ReadNode(rendered);
        if (entry.Evidence.Any(e => !rendered.Links.Contains(e.Path)) ||
            entry.Relations.Any(l => !rendered.Links.Contains(l.Path)))
            throw new InvalidDataException("A digest reference could not be rendered.");
        return new(path, document, previous?.Note.Revision,
            links.Keys.ToDictionary(key => key, key => catalog[key].Note.Revision, StringComparer.Ordinal));
    }

    private Task<(Node Node, bool Committed)> CommitAsync(MemoryDocument source, Update update, CancellationToken token)
    {
        // Serialize only the short recheck and commit, including across CLI and desktop hosts.
        // A named mutex is thread-affine. Run that part on its own thread, never the UI or a model callback.
        return Task.Factory.StartNew(() =>
        {
            using var gate = new Mutex(false, "QwenPaw.AutoDream." + Revision(Root), Core.ProfileSynchronization.Scope);
            try
            {
                while (!gate.WaitOne(100)) token.ThrowIfCancellationRequested();
            }
            catch (AbandonedMutexException) { }
            try { return CommitLockedAsync(source, update, token).GetAwaiter().GetResult(); }
            finally { gate.ReleaseMutex(); }
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private async Task<(Node Node, bool Committed)> CommitLockedAsync(MemoryDocument source, Update update,
        CancellationToken token)
    {
        var current = await DigestNodesAsync(token).ConfigureAwait(false);
        var owner = current.Values.FirstOrDefault(node => node.Entry.Evidence.Any(e => e.Path == source.Path));
        if (owner?.Entry.Evidence.Any(e => e.Path == source.Path && e.Revision == source.Revision) == true)
            return (owner, false);
        if (owner != null && owner.Note.Path != update.Path) throw new MemoryConflictException(source.Path);
        foreach (var dependency in update.Dependencies)
            if (current.GetValueOrDefault(dependency.Key)?.Note.Revision != dependency.Value)
                throw new MemoryConflictException(dependency.Key);
        if ((await LoadAsync(source.Path, token).ConfigureAwait(false)).Revision != source.Revision)
            throw new MemoryConflictException(source.Path);
        token.ThrowIfCancellationRequested();
        var result = await SaveAsync(update.Path, update.Content, update.ExpectedRevision, token).ConfigureAwait(false);
        return (ReadNode(result), true);
    }
}
