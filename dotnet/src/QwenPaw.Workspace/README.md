# QwenPaw.Workspace

`WorkspaceService(root, allowShell: false)` owns one agent's workspace. Pass an absolute directory dedicated to the agent. Use `InitializeAgentFiles()` on creation to seed the upstream English templates and the memory and digest folders. Existing documents are preserved.

## Host contract

Use `Tools` to advertise functions. The host must authorize the precise call and arguments for every function with `RequiresApproval` before invoking `ExecuteAsync`. The latter is a post-approval executor. File mutations, saving a skill and the optional shell require approval. Noninteractive callers should deny these operations. The returned `ChatMessage` retains tool call identity and marks execution errors. Cancellation propagates to the host.

Shell execution requires explicit opt-in. It starts with a minimal environment, redirects input and output, defaults to 60 seconds and accepts at most 120 seconds. The ordinary host shell can reach files and network resources outside the workspace. Leave it disabled for remote or untrusted sessions.

## Scroll capture

After applying the same approval checks, the host can opt into `ExecuteForScrollAsync(ToolCall call, CancellationToken cancellationToken = default)`. It returns a `Task<ChatMessage>` with the original tool identity. Only `read_file` and `execute_shell_command` receive the larger limit of 1,000,000 UTF-16 code units, including headers and truncation markers. Other tools use `ExecuteAsync`. Keep calls with private shell variables on `ExecuteWithVariablesAsync` for their existing redaction and smaller limits.

- File reads review the entire guarded text file before selecting the requested one-based inclusive line range. An oversized result includes a truncation notice, even for one long line. When the next complete line fits in a later call, the notice gives its original `start_line`.
- Standard output and standard error drain concurrently. Each retains at most 1,000,000 code units before the two share one final output budget. Each clipped stream has its own marker. A credential finding in either capture, in the overlapping checks on overflow, or in the combined response withholds the entire result. These pattern checks cannot identify every secret.
- Clipping preserves complete Unicode text elements. The host owns archival, preview and recall. This method creates no sidecar files and grants no additional access. Existing path, file size, isolation and timeout checks apply.

## Tool guard

Only the trusted host constructs the policy. Each service takes a copy of the supplied rules. Recreate the service to apply changes. All added rules restrict the built-in policy. They cannot enable a tool, remove an approval or make a private path public.

```csharp
var policy = new WorkspaceSecurityOptions(
    Isolation: WorkspaceIsolation.Required,
    ProtectedPaths: ["finance/", "**/*.restricted", "notes/board-?.md"],
    DeniedTools: ["save_skill"],
    DenyRules: [new WorkspaceToolRule("INTERNAL", "write_file", "content", "confidential")]);
var workspace = new WorkspaceService(agentRoot, allowShell: true, security: policy);
WorkspaceGuardResult inspection = workspace.InspectTool(call);
```

`InspectTool` returns `Allow`, `RequireApproval` or `Deny` with redacted findings. Use these to inform the approval UI. `ExecuteAsync` repeats the guard checks before dispatch. The caller still enforces approval for each precise tool call and its arguments. The ordinary file and shell approval requirements are unchanged.

- Protected paths are relative to the workspace or absolute within it. A match protects the entry and its descendants. Globs accept `*` and `?` within a segment and `**` across directories. Matching is case-insensitive and uses normalized Unicode. Direct file operations, search, agent templates, memory, custom skills and isolated shell input share these checks.
- Denied tools disappear from the advertised tool list. Additional denial rules reference a known tool and parameter and use bounded, case-insensitive, non-backtracking .NET regular expressions. Rules apply to individual elements of string arrays. Invalid rules fail during configuration. Tool-level rules apply to tool dispatch. Hosts using direct file APIs still have to enforce their surrounding application permissions.
- Shell inspection denies recognized destructive operations, elevation, credential access, encoded execution and other high-risk patterns. Additional findings flag operations such as file deletion, permissions changes and outbound commands. Credential-like output is withheld. Static inspection cannot determine what arbitrary programs do. A configured protected path policy blocks unconfined shell dispatch.

## Required process isolation

`await WorkspaceService.CheckIsolationAsync(token)` launches a constant probe against an empty disposable workspace. The Linux backend requires a trusted `/usr/bin/bwrap` installation supporting the requested namespaces, dropped capabilities and disabled nested user namespaces. It was exercised with Bubblewrap 0.11.1. On an unsupported host, including Windows and macOS, or on any setup failure, required mode returns an error without executing the command on the host. There is no automatic downgrade.

Each approved isolated command sees a read-only snapshot of permitted files under `/workspace`, read-only system binary and library directories, private process and network namespaces and a fresh 64 MiB `/tmp`. Changes in scratch storage are discarded. Use separately approved workspace tools for persistent writes. Hidden files, links, private state, protected paths and recognized credentials are excluded from the snapshot. Input is capped at 32 MiB per file, 128 MiB total and 10,000 entries. The timeout covers preparation and execution. This module does not assign CPU, memory or process-count quotas and does not isolate other host processes such as plugin workers.

## Desktop API

- Use `ListFiles(path, recursive)`, `ReadTextAsync`, `WriteTextAsync`, `AppendTextAsync`, `EditTextAsync`, `MoveFile`, `DeleteFile` and `CreateDirectory` for direct user actions. Paths are workspace-relative. `WriteIfUnchangedAsync` compares the current text before replacing it and returns false after a conflicting edit. Pass null to require a new file. `WriteTextIfUnchangedAsync` supports byte-exact checks for HTTP If-Match, including the original preamble.
- Use `ReadBytesAsync` and `WriteBytesAsync` for trusted desktop uploads and downloads. Use `CreateBytesAsync` to publish a new file without replacing an existing one. Path guards and checks for common credential patterns also apply to downloads. These checks cannot identify all private content.
- `Glob` matches workspace paths. `SearchAsync` accepts pipe-separated terms, case options, a glob filter, up to five context lines and bounded, non-backtracking regular expressions.
- `ReadMemoryAsync` and `WriteMemoryAsync` edit MEMORY.md. `ListMemory` includes agent documents, daily notes and digests. `SearchMemoryAsync` ranks phrase and term matches with optional tags. `BuildContextAsync` includes bounded agent documents, relevant note excerpts and enabled skill descriptions. Use isolated roots for unrelated users.
- `ListSkills`, `ReadSkill`, `SetSkillEnabled`, `SaveSkill` and `DeleteSkill` operate on bundled instructions and local skills. A saved custom skill starts disabled. Review it before activation. Changing the reviewed text invalidates activation. The model can load only enabled skills via `read_skill`. The desktop can preview disabled ones. The built-in library embeds 16 upstream SKILL.md files in English and Chinese. Use `ReadSkill(name, "zh")` or the optional `language` argument to `read_skill` for Chinese. Bundled instructions may describe optional tools or scripts that are unavailable in the native host. No scripts run on installation.

## Bounds

The file layer rejects traversal, absolute paths, hidden entries, links, private state and common credential filenames. Linux additionally pins parent directories through procfs and rejects multiply linked or nonregular files with statx. Other platforms use managed path and reparse-point checks. Do not share roots with untrusted writers. The 32 MiB transfer limit, 8 MiB text limit, 2 MiB per file for directory grep and default 50,000-character tool result cap keep resource use predictable.
