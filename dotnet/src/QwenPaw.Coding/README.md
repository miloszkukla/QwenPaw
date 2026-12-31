# QwenPaw.Coding

Use this library for explicit actions in a trusted local desktop. The host needs a modern Git executable on its PATH. The library never contacts a remote, clones a project, pushes changes or runs a shell command string. The implementation uses the local Git CLI and does not embed a compiler or script worker.

## Project selection

Construct `ProjectSelection(workspaceRoot)` for the agent's existing, private workspace. Store no agent credentials or session data in a selected source repository. Binding a project does not move the agent workspace.

- `SetEnabled(bool)` persists the coding-mode preference for this agent. The host decides whether to present the coding UI.
- `Select(path, label, chatId)` promotes a directory to primary. `SetProjects(IEnumerable<ProjectRoot> projects, string? chatId = null)` replaces the ordered list. Omit the chat ID for agent defaults. A chat may override the entire list with its own selection. Each list accepts up to ten distinct existing local paths and optional labels of up to 50 characters.
- `Get(chatId)` returns a snapshot with `Enabled`, `Source`, `Primary` and `Projects`. Its source distinguishes the workspace fallback, agent defaults, inherited defaults, a session override and a fork. A missing primary remains visible with `Exists == false`. Opening it fails until the user resolves the missing directory. Each nested root identifies its nearest selected parent in `NestedWith`.
- `Clear(chatId)` restores inheritance. `Clear()` removes only the agent defaults. Settings are written atomically to the workspace's hidden `.qwenpaw/projects.json`. Use a single writable desktop host per agent.
- `Open(chatId, fork)` returns a `GitProject` for the effective primary. Capture a project once when starting a task so changes to the UI selection only affect subsequent tasks. A fork temporarily replaces the primary and preserves the remaining directories. Leaving the fork restores the original selection.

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
