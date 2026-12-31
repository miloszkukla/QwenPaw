# QwenPaw.MediaTools

Approved, local file tools for a single authorized [workspace](../QwenPaw.Workspace/README.md) and chat. The service reads one file snapshot and validates its contents before exposing the attachment. It has no network client, process launcher or model connection.

## Integration

```csharp
var service = new MediaToolService(workspace, deliver: StageLocalAttachmentAsync);
IReadOnlyList<ToolBinding> bindings = await service.BindToolsAsync(chat, token);
```

Register the bindings through the runtime's normal tool dispatcher. All four definitions set `RequiresApproval`. Run the attached `Review` before presenting a decision and bind approval to the originating agent, chat and exact tool call. Direct invocation of a binding assumes the caller has already enforced that approval. A workspace without `read_file` exposes no bindings. Review preflights the argument and file guard. Execution repeats those checks before reading any bytes.

| Tool | Required argument | Result |
| --- | --- | --- |
| `view_image` | `image_path` | One image attachment with its dimensions |
| `view_audio` | `audio_path` | One audio attachment with duration or a transcript from the configured callback |
| `view_video` | `video_path` | One video attachment with dimensions and duration |
| `send_file_to_user` | `file_path` | Local callback delivery and a model-visible JSON receipt without attachment bytes |

Each argument is an exact workspace-relative path. Extra fields, duplicate keys, URL schemes, absolute paths, traversal, links, private state, credentials and protected files are rejected. The model cannot select a recipient. The sole destination comes from the bound `ChatSpec`. The workspace's `read_file` denial rules also apply to these tools.

Native views return a `Role.Tool` message with the original call ID, tool name and one immutable `Attachment`. The JSON includes the filename, canonical MIME type, byte count, SHA-256 digest and available media properties. Keep this attachment paired with its approved result. A provider adapter can send the data if its protocol and active model support that format. For other models retain the metadata and provide a clear unsupported-format message. Treat files and transcripts as untrusted evidence. History, model transfer and retention policy belong to the host.

The optional `transcribe` delegate has type `Func<ChatSpec, Attachment, CancellationToken, Task<string>>`. Configuring it changes the audio tool's approval message and routes validated audio to that callback. The result carries untrusted transcript text only. Empty responses, output above 12,000 characters, disallowed controls and recognizable credentials fail closed. No callback means native audio mode.

The optional `deliver` delegate has type `Func<ChatSpec, Attachment, CancellationToken, Task>`. Omitting it hides the delivery tool. Stage the supplied bytes directly in a private local chat attachment store. Recheck access to the chat, enforce quotas and use an application-owned storage identifier. Display filenames as plain text. Reopening the original workspace path can select a different revision. Return after local staging succeeds. The model receives only `delivered`, `name`, `media_type`, `size_bytes` and `sha256`. Keep callback errors private, honor cancellation and avoid blind retries when a delivery outcome is uncertain.

## Accepted files and limits

- Model views allow up to 2 MiB per file. Local delivery allows 16 MiB per file, with a 2 MiB text limit. Two operations can read and validate files concurrently. The underlying workspace applies its own 32 MiB read cap before these stricter limits.
- Images support static PNG, JPEG, GIF, static WebP and uncompressed 24-bit or 32-bit BMP. Each axis is limited to 8,192 pixels and the image to 16,777,216 pixels. GIFs are limited to 256 frames and 64 million cumulative canvas pixels. PNG validation checks chunk CRCs, row filters and up to 64 MiB of decompressed scanlines. Compressed ancillary metadata and animated PNG or WebP are excluded.
- Audio supports PCM or float WAV, MPEG Layer III, FLAC, single-stream Ogg Vorbis or Opus and self-contained M4A. Video supports ordinary self-contained MP4, MOV, WebM and Matroska files with a supported video track. Audio and video have a one-hour duration limit. ISO media must have valid sample tables, a local data reference and one media data box. Fragmented or externally referenced containers are excluded.
- Delivery also accepts UTF-8 TXT, Markdown, CSV, TSV, JSON, YAML, logs, SRT and VTT. JSON depth, name length and element count are bounded. The [document service](../QwenPaw.Documents/README.md) validates PDF, DOCX, XLSX and PPTX. A truncated document extraction fails the delivery check.
- Container checks cover structure, type, lengths and declared media limits. They cannot guarantee that every codec frame will decode or detect secrets in pixels or speech. Keep previews inert and use a trusted decoder when presenting a file. Remote URL input, generic binary delivery, executables, HTML, SVG, TIFF, AVI, MPEG program streams and AMR are outside this local implementation.

## Offline verification

Run `dotnet test tests/QwenPaw.MediaTools.Tests -c Release` from `dotnet/` in a full checkout. Tests use existing repository images and video, a minimal PCM header fixture, temporary workspace files and local in-memory callbacks. Checks include approval metadata, both path separator conventions, late link substitution, malformed containers, external media references, protected document text, cancellation and immutable snapshots.
