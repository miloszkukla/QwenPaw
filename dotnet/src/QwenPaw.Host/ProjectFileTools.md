# Coding Mode file tools

The local owner grants one trusted project through `PawHost.OpenProject`.
`StartProjectTurn` obtains fresh bindings for each turn. The host checks
the local chat, agent, project grant, enabled tools and corresponding
workspace file policy. Dispose the grant when leaving the project.

Each `ProjectFileTools(project, current)` instance belongs to a single turn.
Every binding requires interactive approval and has no offload timeout.
Declining a request or letting it expire ends tool access for this turn.
The model can still reply. A new message starts a new review cycle.
`Review` checks the current grant, arguments and any already disclosed
snapshot without opening a project file. The approval identifies the project
and exact request. It warns that arguments and results can reach the model
and remain in durable chat history. Read returned content as untrusted data.
Credential checks cannot detect every secret.

The runtime owns approval of the exact immutable call. The binding's
`Execute` delegate is a post-approval operation. It repeats validation and
uses only the [local editor](../QwenPaw.Coding/README.md#local-file-editor).
The tools never run a shell, invoke Git, create parent directories or
operate outside the selected project. The editor rechecks links, directory
identity, protected paths, nested repositories and file type. Use a trusted
project without competing writers. An independent process can race the
editor's final byte check and rename.

## Requests

Send a JSON object with the exact field names below. Unknown, duplicate,
missing or mistyped fields are denied. Call IDs must be nonblank and at
most 256 characters. The serialized arguments may contain at most 54,000
characters. All character limits count UTF-16 code units.

| Tool | Fields | Result |
| --- | --- | --- |
| `project_list` | `path` | One directory level with `path`, `entries` and `truncated`. Each entry includes `name`, `directory` and byte `size`. Directories report zero. |
| `project_read` | `path`, optional `start_line` and `end_line` | LF-normalized `text`, `path`, `snapshot`, actual `start_line` and `end_line`, `truncated` and `next_start_line`. |
| `project_replace` | `path`, `snapshot`, `old_text`, `new_text` | `path`, `action` equal to `replaced` and the saved byte `size`. |
| `project_create` | `path`, `text` | `path`, `action` equal to `created` and the new byte `size`. Creates a UTF-8 file in an existing directory and refuses overwrite. |

Use literal relative paths with forward slashes. The root for listing is
`""` or `"."`. The maximum path length is 512 characters with at most
64 components of up to 255 characters each. Hidden names, traversal,
absolute paths, links, device names, metadata and common credential paths
are excluded. Leading or trailing whitespace, trailing periods, control
or formatting characters, tildes, backslashes, colons, wildcards, double
quotes, angle brackets and pipes are disallowed.

The editor scans up to 2,048 directory entries and returns at most 512.
The tool filters the listing again and returns at most 128 entries with a
43,000-character budget for their JSON and separators. A limit sets
`truncated`. Select a subdirectory or use the local browser for more.

## Reading and editing

The editor accepts up to 1 MiB per file including the byte order mark.
Before sharing any range, the binding checks the entire decoded file with
`WorkspaceService.ContainsCredentials`. Reads use one-based inclusive
lines from 1 through 1,048,576. The default starts at line 1 and requests
up to 200 lines. A range may span at most 200 lines and the result includes
at most 6,000 characters, preserving complete lines and their final LF when
present. An oversized first line requires the local editor. An empty file
returns empty text on line 1. If any file text follows the returned range,
`truncated` is true and `next_start_line` gives the next line. At EOF it is null.

Each read returns a fresh opaque 32-character lowercase hex ID. Only the
four most recent snapshots survive in memory, oldest evicted first. Earlier
turns and other paths cannot use them. A replacement needs one exact,
case-sensitive match of nonempty `old_text` wholly within the disclosed
text. Overlapping matches count separately. The owner sees the affected
line numbers and both strings. A duplicate outside the range is untouched.

Each edit or creation text field accepts up to 4,096 characters with LF
and tabs. Other control characters and bidirectional overrides are denied.
The replacement must change the text and can be empty. Credential checks
cover the supplied strings and the assembled file. Saves preserve original
encoding and line endings. Near the byte limit, a mixed-ending file can be
refused conservatively if extra CRLFs would exceed the limit.

Saving uses the original snapshot, including bytes outside the selected
range. A conflict or successful write invalidates retained snapshots for
that path. Request a fresh approved read before further editing. The
binding never refreshes or retries a stale edit. Denials return a short
reason without file contents or system exception details. Caller
cancellation propagates through the editor.
