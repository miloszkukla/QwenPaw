# QwenPaw.Coding

Use this library for explicit actions in a trusted local desktop. Git operations need a modern Git executable on the host's PATH. File browsing and editing also work in ordinary directories without Git. The library never contacts a remote, clones a project, pushes changes or runs a shell command string. The implementation uses the local Git CLI and does not embed a compiler or script worker.

## Project selection

Construct `ProjectSelection(workspaceRoot)` for the agent's existing, private workspace. Store no agent credentials or session data in a selected source repository. Binding a project does not move the agent workspace.

- `SetEnabled(bool)` persists the coding-mode preference for this agent. The host decides whether to present the coding UI.
- `Select(path, label, chatId)` promotes a directory to primary. `SetProjects(IEnumerable<ProjectRoot> projects, string? chatId = null)` replaces the ordered list. Omit the chat ID for agent defaults. A chat may override the entire list with its own selection. Each list accepts up to ten distinct existing local paths and optional labels of up to 50 characters.
- `Get(chatId)` returns a snapshot with `Enabled`, `Source`, `Primary` and `Projects`. Its source distinguishes the workspace fallback, agent defaults, inherited defaults, a session override and a fork. A missing primary remains visible with `Exists == false`. Opening it fails until the user resolves the missing directory. Each nested root identifies its nearest selected parent in `NestedWith`.
- `Clear(chatId)` restores inheritance. `Clear()` removes only the agent defaults. Settings are written atomically to the workspace's hidden `.qwenpaw/projects.json`. Use a single writable desktop host per agent.
- `Open(chatId, fork)` returns a `GitProject` for the effective primary. Capture a project once when starting a task so changes to the UI selection only affect subsequent tasks. A fork temporarily replaces the primary and preserves the remaining directories. Leaving the fork restores the original selection.

## One-turn text editor

After an owner explicitly selects a trusted local project, call the instance method `ProjectSelection.OpenForTurn(string directory, string profileRoot, Func<string, bool> isWorkspacePathProtected, Func<bool> stillSelected)`. Pass the absolute source directory and the entire native profile root. Keep the returned `GitProject` for that turn. Only `BrowseAsync`, `OpenTextAsync`, `CreateTextAsync` and `SaveTextAsync` are available on this handle. It rejects Git operations and leaves the saved coding preference and project selections untouched.

- Provide synchronous, thread-safe callbacks. The protection check receives project-relative paths with forward slashes, including each parent directory. Return true to block a path. The selection check must verify the live turn, agent, project and owner grant. Return false when any of them changes or the turn ends.
- The editor checks the grant and directory identities before operations and again before returning file data or publishing writes. A revoked or replaced root invalidates the handle. Treat `ProjectFileConflictException` as a request to review the current project and file again. A snapshot belongs to exactly one turn handle. The host still owns user approvals and checks for sensitive content before sharing text.
- Require separate, existing local roots. The project and any external worktree owner must stay outside the profile and workspace and cannot contain either. The editor rejects filesystem and home roots, private application directories, ambiguous paths, links and internal `.qwenpaw` worktrees. On Windows, projects beneath the current user's known `AppData\Local\Temp` folder are eligible independently of `TMP` and `TEMP`.
- A checkout directly at `~/.codex/worktrees/<id>/<repo>` is eligible only with reciprocal pointers to a permitted outside repository. Select the checkout root and access source subdirectories through the editor. Other Codex state remains private. Worktree pointers must be regular, single-link UTF-8 files of at most 8 KiB. Use absolute `gitdir` paths. The usual `../..` common directory is supported.

Use `using var editor = selection.OpenForTurn(...)` and dispose the editor when its authorization ends. On Windows the grant holds open directory handles for the approved roots and Git metadata. Each operation checks the original handles and the current paths against the original volume and full 128-bit file IDs. A filesystem that cannot supply these IDs cannot open a grant. Changes to a directory's creation time alone leave its identity intact. Linux and macOS retain their device, inode and birth-time checks.

Use trusted local filesystems. The checks cannot isolate hostile concurrent path swaps, arbitrary mount aliases or a filesystem that reuses identities.

## Local file editor

Open the effective project with `selection.Open(chatId, fork, workspace.IsProtected)`. The optional last argument is a synchronous predicate on forward-slash paths relative to the agent workspace. Return `true` for protected paths. The editor applies it to workspace projects, nested selections and their worktrees. It checks private names and project boundaries independently. Reopen with the current selection and protection rules after changing chats, forks or projects. Keep drafts and snapshots local to the current editor.

| Method | Behavior |
| --- | --- |
| `BrowseAsync(directory)` | Lists one level. The root is `""`. A `ProjectListing` has `Directory`, `Parent` (null at the root), `Entries` and `Truncated`. Each entry has `Name`, relative `Path`, `IsDirectory` and byte `Size`. The editor checks at most 2,048 entries, sorts directories first and returns at most 512. Display a warning when truncated. |
| `OpenTextAsync(path)` | Returns an immutable `ProjectTextFile` with `Path`, LF-normalized `Text`, `ByteCount`, `EncodingName` and `LineEnding`. Retain the snapshot as the base for the next save. |
| `SaveTextAsync(snapshot, text)` | Checks the project, chat, repository metadata and original bytes. Saves to the snapshot's path and returns the new base snapshot. If a `ProjectFileConflictException` occurs, retain the draft and let the user review a newly opened copy before retrying. |
| `CreateTextAsync(path, text)` | Creates an individual UTF-8 file in an existing folder and returns its snapshot. Existing entries are never overwritten. |

Use explicit user actions for opening, creating and saving. Each method accepts a cancellation token. None of these methods runs Git, stages changes or initializes a repository. A worktree's reciprocal Git pointers must still validate. Paths are literal, relative and forward-slash separated. The limits are 64 components, 255 UTF-16 units per name and 4,096 for the whole path. Select nested repositories separately. The listing omits links, protected metadata and inaccessible entries.

The editor accepts up to 1 MiB per file including any byte order mark. It reads strict UTF-8 and BOM-marked UTF-16 or UTF-32 in either byte order. It rejects malformed text, NUL and most control characters. Saves preserve the encoding and byte order mark. Existing LF, CRLF or CR endings are restored. With mixed endings, the editor preserves matching leading and trailing sections, reuses available line endings in the changed section and uses the predominant style for additional lines. Unchanged drafts leave the original bytes intact.

Cooperating editors use a per-file mutex and compare the original bytes before writing and again before publishing a flushed sibling file. A different program can still change a file between the final check and rename. New Unix files start with owner-only permissions. Replacement copies ordinary Unix mode bits, including executable bits. Extended attributes, ACLs and other filesystem-specific metadata may change. Use a dedicated editor for files that depend on those attributes.

Linux additionally pins parent directories through `/proc/self/fd` and uses `statx`. Linux and macOS open files without following links and check for single-link regular files. Windows checks reparse points and handle link counts. Use trusted local directories on these platforms. These safeguards cannot isolate a hostile process that repeatedly swaps paths beneath the editor.

## Git operations

For an explicit selection independent of the agent, construct `GitProject(root)` with the path from a local folder picker. Repository operations require a root with its own .git directory or a validated linked worktree. A nested directory never inherits its parent's repository. All async methods support cancellation.

| Method | Behavior |
| --- | --- |
| `StatusAsync()` | Reports `IsRepository`, current `Branch`, `Head`, optional `Upstream`, local `Ahead` and `Behind` counts and changed files. A file with both staged and unstaged changes appears twice. `OriginalPath` identifies a rename source. |
| `BranchesAsync()`, `HistoryAsync(limit)` | Read local and cached remote branch refs and up to 200 recent commits. History defaults to 20 entries. |
| `DiffAsync(path, staged, untracked)` | Returns a unified diff. Omit the path for the full selected change set. Pass `untracked: true` only for an individual new file. |
| `CommitDiffAsync(hash)` | Shows a commit using a full or abbreviated hexadecimal object ID. |
| `InitializeAsync()` | Explicitly creates an empty repository with branch main. Local defaults go into .git/info/exclude. Existing .gitignore files stay unchanged. No files are staged or committed. |
| `CheckoutAsync(branch, create)` | Switches to an existing local branch or explicitly creates a branch. No force or remote checkout. |
| `StageAsync(paths)`, `UnstageAsync(paths)` | Require an explicit selection of files from current status. `StageAllAsync()` and `UnstageAllAsync()` are separate actions. |
| `CommitAsync(message)` | Commits the current index and returns the new `CommitInfo`. The default identity matches upstream QwenPaw with `qwenpaw@localhost`. Supply `authorName` and `authorEmail` in the constructor for another identity. |
| `ForkAsync(id)`, `ListForksAsync()` | Creates or rediscovers local worktrees under `.qwenpaw/worktrees/<id>` on branches named `fork/<id>`. The new worktree starts at committed HEAD. Uncommitted edits and files listed by .worktreeinclude stay in the parent. |

## Host boundaries

Ask the user to select a trusted local project and confirm changes in the desktop. Do not bind these APIs directly to a model, remote client or arbitrary web-supplied path. The file names, diffs, history and error messages may contain private content. Display them as local text. The library has no independent credentials or network transport.

Project paths and fork parents reject symbolic links and reparse points. Operations use literal Git pathspecs. Staging uses NUL-delimited input so spaces, Unicode and leading dashes are preserved. Private .qwenpaw state is excluded from untracked changes. `ProjectSelection.Open()` also protects agent settings, sessions, memory and other internal files when the workspace itself is the project. Set `agentWorkspace: true` when constructing a `GitProject` directly for that case. These defaults cannot identify every private file. Review the index before committing.

Standard output is limited to 4 MiB and diagnostics to 64 KiB. Commands have a 30-second limit, extended to 60 seconds for worktrees. After a canceled mutation refresh status before retrying.

Git runs with a reduced environment, disabled protocols, no automatic lazy fetching and no global or system configuration. Local content filters block operations. Custom hooks block mutations and a local signing requirement blocks commits. Use the project's normal Git CLI for repositories that depend on hooks, signing, LFS, global configuration or other external programs. This library assumes a trusted project with no competing writers. It cannot isolate hostile repository contents or prevent an external editor from changing files during an operation.

## Verification

Run `dotnet test dotnet/tests/QwenPaw.Coding.Tests -c Release` from the repository root. Tests create temporary local repositories, commits, tracking refs and worktrees. They do not operate on the source checkout or use network services.
