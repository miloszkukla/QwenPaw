# QwenPaw Creator

This .NET 11 library implements the local project, asset library, editing, review and export workflows from [Creator](../../../website/public/docs/creator.en.md). It works offline. A host may connect its existing model and approval runtime for project-aware drafting. Provider-driven media generation, transcription, paid production calls, motion effects and remote asset acquisition are outside this module.

## Host setup

Give each account and agent its own private Creator directory, separate from the agent workspace. Keep the directory out of untrusted writers' reach. Reopen the same directory to continue a project after restarting. The sample uses a workspace file already selected by the user.

```csharp
var creator = new CreatorService(privateCreatorPath, workspace);
var project = await creator.CreateAsync("Field notes", "An opening shot",
    CreatorMode.Editing, width: 1280, height: 720, cancellationToken: token);
project = await creator.ImportAssetAsync(project.Id, "uploads/still.png", token);
var shot = new CreatorClip(project.Assets[0].Id, DurationMs: 3000, Caption: "Early morning");
var draft = await creator.ProposeAsync(project.Id, "Add the opening shot",
    new CreatorEdit(Timeline: [shot]), project.Version, token);
var review = await creator.GetReviewAsync(project.Id, draft.Proposals[^1].Id, token);
// Display review.Before and review.After and collect the user's decision.
project = await creator.ReviewAsync(project.Id, review.Proposal.Id, userChoseKeep, token);
CreatorExport bundle = await creator.ExportAsync(project.Id, CreatorExportFormat.Bundle, token);
```

- `ListAsync` returns summaries sorted by last change. `GetAsync` returns a fresh snapshot including review status, shot durations and history. Project modes are editing, general and short drama.
- `ImportAssetAsync` copies a guarded workspace-relative file. `AddAssetAsync` accepts a plain filename and bytes from a trusted host file picker. Identical bytes of the same type share one asset. Import automatically selects the source. `SelectAsync` changes the selection. `ReadAssetAsync` verifies the copy's digest before previewing it.
- `ApplyAsync` publishes a direct user edit. A null field preserves its previous value. An empty script or timeline clears that field. A supplied timeline replaces all shots. Offsets and durations are integer milliseconds. An optional audio asset replaces a video's original sound. Use `Mute` for silence.
- `ProposeAsync` saves a draft against a specific version. Only `ReviewAsync` publishes or rejects it. A published version supersedes competing drafts. `GetReviewAsync` reproduces the original before and after even for a rejected or superseded draft. Pass the displayed version to edits to detect stale user interfaces.
- `GetRevisionAsync` reads a content-addressed snapshot. `RollbackAsync` appends a new version with the previous selection, script and shots. It retains all source assets and historical revisions. Concurrent writers use the workspace compare-and-write guard.

## Approval and model context

Register `await creator.BindToolsAsync(chat, project.Id, token)` only after a trusted user selects that project for that chat. Rebind on selection changes. Use `PawRuntime` to enforce one approval per tool call. Direct binding delegates are privileged post-approval entry points.

| Tool | Purpose |
| --- | --- |
| `creator_project` | Read the published plan, selected asset metadata, script and timeline pages. Use `script_start` and `shot_start` for later pages. |
| `creator_asset` | Read a selected image up to 4 MiB or a selected text asset up to 32 KiB at an exact version. |
| `creator_propose` | Submit a draft with a summary and complete replacement fields at an exact version. New sources must be selected by the user. |

All tools require the exact bound `project_id`. Treat source text, filenames and images as untrusted. Only the host can import or select assets, publish changes, restore revisions and export files. No tool accepts executable paths, shell commands or media filter expressions.

## Export and limits

`ExportAsync` returns `Name`, `MediaType`, `Data` and `Version` to a trusted save dialog. The ZIP bundle contains `manifest.json`, `script.md`, `captions.srt` and copies of selected or timeline-referenced assets with ID-based filenames. The standalone timeline uses the same manifest. SubRip export derives timestamps from the approved timeline. Pending proposals, earlier versions and private source paths stay in the project store.

Source types include PNG, JPEG, WebP, MP4, MOV, WebM, WAV, MP3, Markdown, SRT and WebVTT. Import checks signatures and size. Decoding still requires trusted local media tools. The store supports 256 assets up to 32 MiB each and 512 MiB total per project. Text assets are capped at 1 MiB. A timeline may contain 120 shots and one hour of material. Bundles may include up to 128 MiB of sources. The JSON project index shares the workspace's 8 MiB document limit. Keep at most 24 pending drafts.

For optional MP4 export, pass the trusted absolute FFmpeg path as the third constructor argument. Install FFprobe in the same trusted directory. Check `CanRenderVideo` before offering the action. The encoder needs libx264, AAC and mov_text support. Rendering uses literal arguments, fixed local demuxers, file-only protocols, private temporary filenames and a three-minute deadline. Only approved sources are copied to the rendering directory. The host should isolate media processing at the OS level when handling untrusted uploads.

The renderer scales and pads shots to the project dimensions, trims video and sound, fills silence, and concatenates at 30 fps. Captions become a selectable subtitle track. It verifies output tracks and duration with FFprobe. Render at most 24 shots and ten minutes at 720p, or a shorter timeline at higher resolutions. MP4 output is limited to 64 MiB. Caller cancellation terminates the child process and cleans its working directory.

## Tests

Run `dotnet test dotnet/tests/QwenPaw.Creator.Tests -c Release` from the repository root. Tests use disposable stores, synthetic image and silent audio fixtures, and no network. The optional encoder tests use local `/usr/bin/ffmpeg` and `/usr/bin/ffprobe` and skip when unavailable.
