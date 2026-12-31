# Auto Resource host guide

[Upstream Auto Resource](../../../website/public/docs/memory.en.md#3-auto-resource-beta-enriches-memory-from-external-sources) adds selected public material to an agent's Markdown memory. The two jobs run on demand. Constructing a service, searching memory or placing an arbitrary file under `resource/` never starts ingestion.

## Approvals and settings

Create a `MemoryService` for the authorized workspace. In the CLI or desktop, confirm the provider, any mirror, the topics, the generated files and the schedule or single run. Store the approval against that agent. Carry cancellation from the host into each call. Call `Validate()` before saving settings, including disabled schedules. Invalid numeric limits, topic lengths or recognizable credentials raise `ArgumentException` without any network requests.

```csharp
var memory = new MemoryService(new WorkspaceService(agentRoot));
var settings = new AutoResourceOptions(Topics: "battery, lithium, energy storage");
settings.Validate();

// Set Enabled only after approval for this workspace and provider.
var reading = await memory.DailyPaperAsync(day, settings with { Enabled = true }, token);
if (!reading.Skipped && reading.DigestPath is string path)
{
    var notes = reading.Changes;
    var sources = await memory.ResourceEvidenceAsync(path, token);
}

// Auto Fin has its own approval and uses the current day in Shanghai.
var news = await memory.AutoFinAsync(MemoryService.CurrentAutoFinDay,
    new AutoResourceOptions(Enabled: true, Topics: "gold, robotics", WindowHours: 12), token);
```

| Setting | Default | Scope |
| --- | --- | --- |
| `Enabled` | false | Grants this call permission to use the chosen sources and write the generated artifacts |
| `Topics` | empty | Up to 512 characters, 16 distinct terms and 96 characters per term. Separate terms with commas, semicolons or newlines. Chinese separators are supported |
| `Force` | false | Reprocesses a valid existing result while preserving user edits outside the generated section |
| `UseHfMirror` | false | Replaces the Hugging Face catalog host with `hf-mirror.com` for Daily Paper |
| `HistoryDays` | 30 | Between 0 and 365. Zero disables prior-paper exclusions and financial history lookup |
| `WeeklyWeight` | 0.7 | Weekly rank weight from 0 to 10 for Daily Paper |
| `WindowHours` | 24 | Rolling CLS window from 1 to 168 hours |
| `UseSummarizer` | false | Authorizes a separate transfer of selected public text to the configured summary callback |

The host controls schedules and Inbox notifications. Keep disabled or skipped jobs silent. A manually approved run can use independent options with scheduling disabled. Neither job registers a model-facing download tool. With `UseSummarizer` enabled, the service requires the host's `MemorySummarizer` and sends it at most 16,000 characters of cleaned public evidence per callback. The default uses excerpts. Neither job invokes the embedding callback. Subsequent search, consolidation or Auto-Dream uses the host's normal memory policy.

## Daily Paper

The job requests the chosen date's ISO week and calendar month from `huggingface.co` or the explicitly selected mirror. It combines API-backed ranking links with reciprocal rank fusion, using a constant of 60. A missing ranking page falls back to API order. The service can look up eight missing records per ranking and requires a matching numeric ID. It excludes the previous day's feed and recent `arxiv_id` front matter before applying local topic preferences to the top 20 candidates. At most three numeric arXiv IDs proceed to PDF download. Empty topics retain rank order.

Each selected PDF comes directly from `arxiv.org`. [The native document reader](../QwenPaw.Documents/README.md) validates and extracts text before writing it. A reading includes the title, available authors and publication date, a bounded abstract and PDF excerpt, an optional model summary and a canonical source link. The brief links to the readings. The generated paths are `resource/papers/{id}.pdf`, `memory/YYYY-MM-DD/paper-{id}.md` and `memory/YYYY-MM-DD/daily-paper-brief.md`.

A complete brief with matching notes and local PDF hashes skips all downloads on restart. Use `Force` to change preferences for that day. A partial retry can reuse a finished reading. A conflicting local PDF, including a different upstream revision of the same unversioned ID, raises a conflict and leaves the saved file intact. Earlier completed files can survive cancellation or a failed later download.

## Auto Fin

The job reads paginated CLS telegraph news from `www.cls.cn`, drops duplicates and out-of-window entries, and chooses up to 50 recent matches. Default topics are gold, robotics and semiconductors. English and Chinese aliases are supported for those topics and AI. Additional terms use case-insensitive substring matching. Historical references come from local keyword search over prior daily notes and digest topics. Up to three workspace links are included. No topic query or historical note is sent to the feed.

The single Chinese report is `memory/YYYY-MM-DD/auto_fin.md`. A rerun checks the feed for changes. Unchanged evidence skips model processing and avoids rewriting the report. An incomplete feed fails without replacing a prior report. A complete window with no relevant items succeeds as a skip. Downloaded pages remain in memory. The report contains public excerpts and source links. It has no market-price feed or return calculations and provides no investment advice.

## Provenance and recovery

`AutoResourceReport` returns the job kind, date, skip state and reason, optional digest path, changed reading or report documents and source evidence. `Changes` excludes PDFs and the rebuilt day index. A successful force refresh can have zero changed files. `ResourceEvidenceAsync(path, token)` inspects a generated note offline. Each entry supplies the source ID, safe title, canonical URL, catalog URL, note path, optional PDF path and publication time. The SHA-256 covers the PDF bytes or a normalized CLS item. `MemoryDocument.Sources` also recognizes the matching canonical arXiv and CLS citations.

Notes include an editable Markdown region outside the `resource:auto` markers. Inside the markers, a receipt binds generated content and source metadata with a checksum. The checksum detects accidental changes. A workspace writer can recompute it. Treat imported notes, model text and receipts as untrusted evidence. Every generated path and URL is checked independently. The application never follows links taken from a feed, note or model reply. Render evidence as text and require explicit user action before opening an external source.

Each note update uses the workspace revision check. The job rejects existing handwritten targets, duplicate markers, altered generated bodies, conflicting PDFs and concurrent note changes. Resolve `MemoryConflictException` by reviewing and preserving the edited material before retrying. `InvalidDataException` indicates an unsupported, incomplete or unsafe source or receipt. Workspace guards can raise `UnauthorizedAccessException`. Network failures propagate as `HttpRequestException` and cancellation or the run deadline as `OperationCanceledException`. Reruns rebuild missing daily index entries. Host processes should coordinate scheduled runs to avoid duplicated network or model calls across processes.

## Transport limits and verification

Jobs use the [public network guard](../QwenPaw.Web/README.md), fixed HTTPS origins, checked DNS addresses, direct sockets and identity encoding. Redirects, proxies, cookies and forwarded credentials are disabled. Each response has a 30-second deadline. One run has three minutes, 64 requests and 64 MiB total. JSON pages are limited to 2 MiB, HTML rankings to 4 MiB and PDFs to 16 MiB. Live CLS pages are spaced two seconds apart. A provider schema change or incomplete window can fail a run.

Run `dotnet test tests/QwenPaw.Memory.Tests -c Release` from `dotnet/`. Tests use synthetic responses, generated PDFs, temporary workspaces and local callbacks. They exercise consent, source boundaries, bounded streaming, cancellation, restarts, provenance checks, stale writes and downstream memory workflows without contacting live providers.
