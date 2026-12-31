using System.Collections.Concurrent;
using System.Text;
using QwenPaw.Core;
using QwenPaw.Workspace;
using static QwenPaw.Memory.MemoryMarkdown;

namespace QwenPaw.Memory;

/// <summary>One knowledge base per workspace. Markdown files remain authoritative.</summary>
public sealed partial class MemoryService : IWorkspace
{
    private const int MaxNoteBytes = 512 * 1024;
    private const int MaxCorpusBytes = 16 * 1024 * 1024;
    private readonly WorkspaceService workspace;
    private readonly MemorySummarizer? summarize;
    private readonly MemoryEmbedder? embed;
    private readonly TimeZoneInfo timeZone;
    private readonly ConcurrentDictionary<string, IndexedNote> index = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, float[]> vectors = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim embeddingGate = new(1, 1);

    public MemoryService(WorkspaceService workspace, MemorySummarizer? summarize = null, MemoryEmbedder? embed = null,
        TimeZoneInfo? timeZone = null)
    {
        this.workspace = workspace;
        this.summarize = summarize;
        this.embed = embed;
        this.timeZone = timeZone ?? TimeZoneInfo.Local;
        Tools = workspace.Tools.Select(tool => tool.Name == "memory_search"
            ? tool with
            {
                Description = "Search memory and digest notes. Return ranked passages, line ranges and connected notes.",
                RequiresApproval = embed != null
            }
            : tool).ToArray();
    }

    public string Root => workspace.Root;
    public IReadOnlyList<ToolDefinition> Tools { get; }
    public bool EmbeddingsEnabled => embed != null;
    public bool SummarizationEnabled => summarize != null;

    public async Task<MemoryDocument> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        string relative = ValidatePath(path);
        string content = await workspace.ReadTextAsync(relative, cancellationToken).ConfigureAwait(false);
        if (Encoding.UTF8.GetByteCount(content) > MaxNoteBytes)
            throw new InvalidDataException("A memory note cannot exceed 512 KiB.");
        return Parse(relative, content);
    }

    public async Task<MemoryDocument> SaveAsync(string path, string content, string? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        string relative = ValidatePath(path);
        if (Encoding.UTF8.GetByteCount(content) > MaxNoteBytes)
            throw new InvalidDataException("A memory note cannot exceed 512 KiB.");

        var observed = await TryLoadAsync(relative, cancellationToken).ConfigureAwait(false);
        if (observed?.Revision != expectedRevision)
            throw new MemoryConflictException(relative);
        if (observed?.Content == content)
            return observed;
        if (!await workspace.WriteIfUnchangedAsync(relative, content, observed?.Content, cancellationToken).ConfigureAwait(false))
            throw new MemoryConflictException(relative);
        index.TryRemove(relative, out _);
        return Parse(relative, content);
    }

    private async Task<MemoryDocument?> TryLoadAsync(string path, CancellationToken token)
    {
        try
        {
            return await LoadAsync(path, token).ConfigureAwait(false);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<IndexedNote>> CorpusAsync(CancellationToken token, Func<string, bool>? scope = null)
    {
        var entries = await Task.Run(workspace.ListMemory, token).ConfigureAwait(false);
        var selected = new List<IndexedNote>();
        var visible = new HashSet<string>(StringComparer.Ordinal);
        long remaining = MaxCorpusBytes;
        int passages = 0;
        foreach (var item in entries)
        {
            token.ThrowIfCancellationRequested();
            if (passages >= 8192)
                break;
            // The core MEMORY.md goes into the host context directly, outside the knowledge index.
            if (!item.Path.Contains('/') || item.Size > MaxNoteBytes || item.Size > remaining)
                continue;
            if (scope != null && !scope(item.Path))
                continue;
            remaining -= item.Size;
            try
            {
                // Recheck the file guard and bytes even when timestamps have not
                // changed. A replaced link must never reveal cached content.
                string content = await workspace.ReadTextAsync(item.Path, token).ConfigureAwait(false);
                if (Encoding.UTF8.GetByteCount(content) > MaxNoteBytes)
                    continue;
                if (scope != null)
                {
                    if (WorkspaceService.ContainsCredentials(content)) continue;
                    var scoped = Parse(item.Path, ScopedContent(content, scope));
                    var chunks = Chunk(scoped);
                    selected.Add(new IndexedNote(scoped, chunks));
                    passages += chunks.Count;
                    continue;
                }
                string revision = Revision(content);
                if (!index.TryGetValue(item.Path, out var note) || note.Document.Revision != revision)
                {
                    var document = Parse(item.Path, content, revision);
                    note = new IndexedNote(document, Chunk(document));
                    index[item.Path] = note;
                }
                visible.Add(item.Path);
                selected.Add(note);
                passages += note.Passages.Count;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                          or DecoderFallbackException)
            {
                // Skip a note that became unavailable during the scan.
            }
        }
        if (scope != null) return selected;
        foreach (string key in index.Keys)
            if (!visible.Contains(key))
                index.TryRemove(key, out _);
        return selected;
    }

    public async Task<IReadOnlyList<MemoryTag>> TagsAsync(CancellationToken cancellationToken = default)
    {
        var notes = await CorpusAsync(cancellationToken).ConfigureAwait(false);
        return notes.SelectMany(n => n.Document.Tags).GroupBy(tag => tag, StringComparer.OrdinalIgnoreCase)
            .Select(g => new MemoryTag(g.Key, g.Count())).OrderByDescending(t => t.FileCount)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<IReadOnlyList<string>> BacklinksAsync(string path, CancellationToken cancellationToken = default)
    {
        string target = ValidatePath(path);
        var notes = await CorpusAsync(cancellationToken).ConfigureAwait(false);
        return Incoming(notes, target);
    }

    private static string[] Incoming(IReadOnlyList<IndexedNote> notes, string target) =>
        notes.Where(n => n.Document.Links.Contains(target)).Select(n => n.Document.Path).Order(StringComparer.Ordinal).ToArray();

    public void ClearSearchCache()
    {
        index.Clear();
        vectors.Clear();
    }

    /// <summary>Resolve a captured message through the host's immutable chat and message IDs.
    /// The caller must supply the authorized agent and enforce its own session access rules.</summary>
    public static ChatMessage? ResolveSource(IPawStore store, string agentId, string source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme != "qwenpaw" || uri.Host != "chat")
            return null;
        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length != 3 || segments[1] != "message")
            return null;
        var chat = store.GetChat(Uri.UnescapeDataString(segments[0]));
        if (chat == null || chat.AgentId != agentId)
            return null;
        string messageId = Uri.UnescapeDataString(segments[2]);
        return store.History(chat.Id).FirstOrDefault(m => m.Id == messageId && m.Role is Role.User or Role.Assistant);
    }
}
