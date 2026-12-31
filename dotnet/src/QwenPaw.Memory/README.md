# QwenPaw.Memory

This native library implements the Markdown knowledge-base workflow described in [upstream memory documentation](../../../website/public/docs/memory.en.md). It uses the file guards from [QwenPaw.Workspace](../QwenPaw.Workspace/README.md). Local keyword search, file editing and extractive capture work offline.

## Host integration

Create one service per authorized agent workspace. Reuse it across turns to retain its parsing and vector caches. Its `IWorkspace` implementation delegates file and skill calls, provides ranked `memory_search` and `memory_list_tags` tools, and adds up to three relevant excerpts to the system context. Use an isolated workspace for each independent user or trust boundary.

```csharp
var files = new WorkspaceService(agentRoot);
var knowledge = new MemoryService(files, timeZone: TimeZoneInfo.Utc);
IWorkspace tools = knowledge;

// Invoke this after a completed, authorized turn if automatic memory is enabled.
var changed = await knowledge.CaptureIfDueAsync(chat, history, cancellationToken);

// Explicit capture can flush a short conversation before compaction.
await knowledge.CaptureAsync(chat, history, cancellationToken);

var today = DateOnly.FromDateTime(DateTime.UtcNow);
var digest = await knowledge.ConsolidateAsync(today, cancellationToken);
var matches = await knowledge.SearchAsync("release decision", limit: 3,
    cancellationToken: cancellationToken);
```

- `CaptureIfDueAsync` waits for five unrecorded user turns. `CaptureAsync` processes available new evidence immediately. Both return changed notes. Skipped inputs include tool and system messages, partial and failed replies, reasoning, attachments, trivial acknowledgements and text matching common credential patterns. These checks cannot identify all private information. Capture policy belongs to the host.
- `memory/YYYY-MM-DD/chat-{hash}.md` holds one note for each local day and conversation. Each batch includes source links and stable message fingerprints. A restart can repair a missed day-index update without repeating the summary callback. `ResolveSource(store, agentId, source)` resolves a message link against the original store. Check session access first. Deleting the original chat removes that evidence.
- `RebuildDayAsync(day)` updates the region delimited by `notes:auto` markers in `memory/YYYY-MM-DD.md`. Text outside this region is preserved. `ConsolidateAsync(day)` updates a source-linked digest under `digest/wiki/`. Unchanged inputs reuse the digest. `ConsolidateTopicAsync(name, sourcePaths, category)` merges evidence across days under `personal`, `procedure` or `wiki`. User text outside the managed digest region remains intact. A source change during model execution rejects the stale result.
- `LoadAsync(path)` returns a `MemoryDocument` with its exact text, revision, tags, Wikilinks and sources. `SaveAsync(path, content, expectedRevision)` throws `MemoryConflictException` if another writer changed the text. A null revision requires a new file. Edits are limited to MEMORY.md and Markdown files below memory/ and digest/.
- `TagsAsync()` counts files by inline hashtag or front matter tag. `BacklinksAsync(path)` resolves incoming workspace-rooted Wikilinks. Search results carry file paths, 1-based line ranges, keyword and semantic ranks, and incoming and outgoing links. MEMORY.md enters context directly and is outside the search index.

## Optional model callbacks

Pass a `MemorySummarizer(string prompt, CancellationToken token)` returning `Task<string>` for synthesis and a `MemoryEmbedder(string text, CancellationToken token)` returning `Task<float[]>` for semantic search. A blank synthesis declines capture. The default fallback uses bounded source excerpts. This implementation runs independently of the Python ReMe engine and its plugins.

Model callbacks can transmit the query, conversation excerpts or note content to the configured endpoint. Enable them only for a trusted endpoint and an explicitly authorized data scope. The model-facing search tool requests approval when an embedder is present. Automatic context retrieval uses the configured callback directly. The host can keep that path local by leaving the embedder unset.

The service ranks passages using BM25 and, when configured, normalized cosine similarity with reciprocal rank fusion. Each search can request one query embedding and at most 32 uncached passage embeddings. Changed passages are recomputed. The cache is process-local. Use `ClearSearchCache()` after changing models. Invalid or unavailable embedding responses fall back to keyword ranking and populate `LastEmbeddingWarning`.

Each note is limited to 512 KiB. Search considers recently modified notes up to 16 MiB and stops admitting documents after the passage count reaches 8,192. Generated context reserves up to 12,000 UTF-8 bytes for note excerpts. Automatic scheduling, remote model selection and retention decisions belong to the host.
