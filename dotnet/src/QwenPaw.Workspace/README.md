# QwenPaw.Workspace

`WorkspaceService(root, allowShell: false)` owns one agent's workspace. Pass an absolute directory dedicated to the agent. Use `InitializeAgentFiles()` on creation to seed the upstream English templates and the memory and digest folders. Existing documents are preserved.

## Host contract

Use `Tools` to advertise functions. The host must authorize the precise call and arguments for every function with `RequiresApproval` before invoking `ExecuteAsync`. The latter is a post-approval executor. File mutations, saving a skill and the optional shell require approval. Noninteractive callers should deny these operations. The returned `ChatMessage` retains tool call identity and marks execution errors. Cancellation propagates to the host.

Shell execution requires explicit opt-in and runs a host process. It starts with a minimal environment, redirects input and output, defaults to 60 seconds and accepts at most 120 seconds. It can reach files and network resources outside the workspace. Leave it disabled for remote or untrusted sessions. These checks do not replace process isolation.

## Desktop API

- Use `ListFiles(path, recursive)`, `ReadTextAsync`, `WriteTextAsync`, `AppendTextAsync`, `EditTextAsync`, `MoveFile`, `DeleteFile` and `CreateDirectory` for direct user actions. Paths are workspace-relative. `WriteIfUnchangedAsync` compares the current text before replacing it and returns false after a conflicting edit. Pass null to require a new file. `WriteTextIfUnchangedAsync` supports byte-exact checks for HTTP If-Match, including the original preamble.
- Use `ReadBytesAsync` and `WriteBytesAsync` for trusted desktop uploads and downloads. Path guards and checks for common credential patterns also apply to downloads. These checks cannot identify all private content.
- `Glob` matches workspace paths. `SearchAsync` accepts pipe-separated terms, case options, a glob filter, up to five context lines and bounded, non-backtracking regular expressions.
- `ReadMemoryAsync` and `WriteMemoryAsync` edit MEMORY.md. `ListMemory` includes agent documents, daily notes and digests. `SearchMemoryAsync` ranks phrase and term matches with optional tags. `BuildContextAsync` includes bounded agent documents, relevant note excerpts and enabled skill descriptions. Use isolated roots for unrelated users.
- `ListSkills`, `ReadSkill`, `SetSkillEnabled`, `SaveSkill` and `DeleteSkill` operate on bundled instructions and local skills. A saved custom skill starts disabled. Review it before activation. Changing the reviewed text invalidates activation. The model can load only enabled skills via `read_skill`. The desktop can preview disabled ones. The built-in library embeds 16 upstream SKILL.md files in English and Chinese. Use `ReadSkill(name, "zh")` or the optional `language` argument to `read_skill` for Chinese. Bundled instructions may describe optional tools or scripts that are unavailable in the native host. No scripts run on installation.

## Bounds

The file layer rejects traversal, absolute paths, hidden entries, links, private state and common credential filenames. Linux additionally pins parent directories through procfs and rejects multiply linked or nonregular files with statx. Other platforms use managed path and reparse-point checks. Do not share roots with untrusted writers. The 32 MiB transfer limit, 8 MiB text limit, 2 MiB per file for directory grep and 50,000-character tool result cap keep resource use predictable.
