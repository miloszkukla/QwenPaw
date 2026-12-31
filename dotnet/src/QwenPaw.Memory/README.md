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

## Auto Resource

The [Auto Resource host guide](AUTO-RESOURCE.md) covers opt-in Daily Paper readings, rolling Auto Fin reports, source receipts and restart behavior. Both jobs use fixed public providers and enter the ordinary Markdown index. A host must authorize each job or schedule separately from model processing.

## Auto-Dream

Use [Auto-Dream](../../../website/public/docs/memory-evolving-and-proactive.en.md) to update durable digest topics from recently edited daily notes. The host chooses the schedule, workspace, time zone and notification policy.

```csharp
var report = await knowledge.AutoDreamAsync(today, hint: "release procedure",
    cancellationToken: cancellationToken);
foreach (var update in report.Changes)
{
    var sources = await knowledge.DreamEvidenceAsync(update.Path, cancellationToken);
    var verified = await knowledge.ResolveDreamEvidenceAsync(update.Path, update.SourcePath, cancellationToken);
}
var steps = await knowledge.SearchDigestAsync("rollback", "procedure", 5, cancellationToken);
```

A pass scans Markdown notes under `memory/YYYY-MM-DD/` and standalone `memory/YYYY-MM-DD.md` files modified on the requested date or the day before, in the service time zone. Generated day indexes are excluded. Each daily note is one unit. A pass attempts at most five new units, oldest changes first. `DreamReport` reports changes, per-input failures and skipped inputs. A failure leaves its input available for retry. Cancellation propagates and leaves earlier committed units in place.

Each accepted update writes one `digest/personal/`, `digest/procedure/` or `digest/wiki/` topic. The conclusion, contextual relations, linked sources and revision catalog share one atomic Markdown update. Text outside the `dream:auto` markers stays intact. Existing handwritten and legacy digest documents can receive a new managed section. Corrections replace only the managed conclusion. The daily evidence and `MEMORY.md` remain untouched. Reprocessing an accepted source revision produces no second entry, including after a restart. A changed daily note replaces its previous evidence revision for the same topic.

| Action | Effect |
| --- | --- |
| CREATE | Establish a new durable topic using a validated filename derived from the title |
| CORROBORATE | Keep the current conclusion and record additional evidence |
| REFINE | Append new steps, conditions or details |
| CORRECT | Replace the managed conclusion with the complete revised statement |

With no summarizer, the local planner matches a prior source or exact title, uses a category tag or simple topic cues, and retains source text. An explicit `Correction:` prefix requests replacement. This fallback cannot assess arbitrary semantic conflicts. A configured summarizer instead receives one bounded note, up to eight relevant digest candidates and the optional hint. It returns a structured JSON proposal or `null`. Treat that callback as a data transfer to the configured endpoint. Do not configure it for sensitive workspaces without authorization.

For an offline policy or an application-owned model, call `AutoDreamWithAsync(day, planner, hint, cancellationToken)`. The `DreamPlanner` callback accepts `DreamInput` and returns a nullable `DreamPlan`. An update must refer to an offered target with its existing name and category. Use `DreamLink` with `relates_to` or `depends_on` and a brief explanation to link another candidate. The service validates the proposal, checks revisions again before committing and supplies all Wikilinks. Failed validation and conflicting edits produce a failure entry.

`DreamEvidenceAsync` returns the accepted paths, revisions and actions. `ResolveDreamEvidenceAsync` checks membership and throws `MemoryConflictException` if a source changed. `SearchDigestAsync` limits ranking and embedding to durable topics, optionally within one category, and omits lines linking outside that scope. Ordinary `SearchAsync` retains its existing corpus and ranking. Keep workspaces separate across trust boundaries.

Run `dotnet test tests/QwenPaw.Memory.Tests -c Release` from `dotnet/`. The suite uses temporary files and scripted callbacks without live model requests.
